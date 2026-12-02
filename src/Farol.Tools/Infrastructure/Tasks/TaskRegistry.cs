using System.Collections.Concurrent;
using System.Security.Cryptography;
using Farol.Engine;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>
/// The server's tasks, in memory (spec 003). Each belongs to the session that created it. An ended task is dropped its
/// <c>ttl</c> after it ended, and each session keeps at most <see cref="MaxEndedPerSession"/> ended tasks; running
/// tasks are never dropped. Disposed with the host, it cancels the tasks still running.
/// </summary>
internal sealed class TaskRegistry(IOptions<FarolEngineOptions> options, TimeProvider? time = null) : IDisposable
{
    public const int MaxEndedPerSession = 100;
    private const int MaxRememberedExpired = 1000;

    private readonly ConcurrentDictionary<string, FarolTask> _tasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<RequestId, FarolTask> _runs = new();
    private readonly object _expiredGate = new();
    private readonly Queue<string> _expiredOrder = new();
    private readonly HashSet<string> _expired = new(StringComparer.Ordinal);

    public TimeProvider Time { get; } = time ?? TimeProvider.System;

    public bool Enabled => options.Value.Tasks;

    public static TimeSpan PollInterval { get; } = TimeSpan.FromSeconds(1);

    /// <summary>The retention setting, within 1 to 1440 minutes.</summary>
    public TimeSpan Retention => TimeSpan.FromMinutes(Math.Clamp(options.Value.TaskRetentionMinutes, 1, FarolEngineOptions.MaxTaskRetentionMinutes));

    /// <summary>A client's <c>ttl</c> (milliseconds) when shorter than the setting, else the setting.</summary>
    public TimeSpan Ttl(long? requested) =>
        requested is > 0 && TimeSpan.FromMilliseconds(requested.Value) < Retention ? TimeSpan.FromMilliseconds(requested.Value) : Retention;

    /// <summary>
    /// The key of a session's tasks: its id, or one key for the single session of a stdio server. A transport without
    /// session ids serving several clients (stateless HTTP) would share that key; Farol serves stdio only.
    /// </summary>
    public static string SessionOf(McpServer server) => server.SessionId ?? "";

    /// <summary>A new task id: 128 random bits, hex.</summary>
    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Tracks a task's call from before it starts, so its response is caught even when it comes back at once.</summary>
    public void Track(FarolTask task) => _runs[task.RunId] = task;

    /// <summary>Makes a tracked task visible to <c>tasks/*</c>.</summary>
    public void Publish(FarolTask task)
    {
        task.Visible = true;
        _tasks[task.Id] = task;
        Purge();
    }

    /// <summary>Forgets a call that ended before it became a task (refused by its checks).</summary>
    public void Untrack(FarolTask task) => _runs.TryRemove(task.RunId, out _);

    /// <summary>Called when a task's call has returned.</summary>
    public void Finished(FarolTask task) => _runs.TryRemove(task.RunId, out _);

    public FarolTask? FindRun(RequestId id) => _runs.TryGetValue(id, out var task) ? task : null;

    /// <summary>The session's task with this id; <paramref name="expired"/> when it was dropped.</summary>
    public FarolTask? Find(string session, string id, out bool expired)
    {
        Purge();
        if (_tasks.TryGetValue(id, out var task) && task.Session == session)
        {
            expired = false;
            return task;
        }

        lock (_expiredGate)
        {
            expired = _expired.Contains(Key(session, id));
        }

        return null;
    }

    /// <summary>The session's tasks, newest first.</summary>
    public IReadOnlyList<FarolTask> List(string session)
    {
        Purge();
        return [.. _tasks.Values.Where(t => t.Session == session).OrderByDescending(t => t.Sequence)];
    }

    /// <summary>
    /// Cancels the tasks still running and gives their calls up to 10 s to end, so a cancelled convert can put its files
    /// back before the process exits.
    /// </summary>
    public void Dispose()
    {
        var running = _runs.Values.Concat(_tasks.Values).Distinct().ToList();
        foreach (var task in running)
        {
            task.Cancel(Time.GetUtcNow());
        }

        Task.WaitAll([.. running.Select(t => t.Finished)], TimeSpan.FromSeconds(10));
    }

    private void Purge()
    {
        var now = Time.GetUtcNow();
        foreach (var task in _tasks.Values)
        {
            // A cancelled task whose call still runs (a convert undoing its writes) is kept until the call returns.
            if (task.EndedAt is { } ended && ended + task.Ttl <= now && task.Finished.IsCompleted)
            {
                Drop(task);
            }
        }

        foreach (var session in _tasks.Values.Where(t => t.EndedAt is not null && t.Finished.IsCompleted).GroupBy(t => t.Session))
        {
            foreach (var task in session.OrderByDescending(t => t.EndedAt).ThenByDescending(t => t.Sequence).Skip(MaxEndedPerSession))
            {
                Drop(task);
            }
        }
    }

    private void Drop(FarolTask task)
    {
        if (!_tasks.TryRemove(task.Id, out _))
        {
            return;
        }

        lock (_expiredGate)
        {
            var key = Key(task.Session, task.Id);
            if (_expired.Add(key))
            {
                _expiredOrder.Enqueue(key);
            }

            while (_expiredOrder.Count > MaxRememberedExpired)
            {
                _expired.Remove(_expiredOrder.Dequeue());
            }
        }
    }

    private static string Key(string session, string id) => $"{session}\n{id}";
}
