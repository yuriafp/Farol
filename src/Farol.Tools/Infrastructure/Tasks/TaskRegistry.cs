using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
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
    private readonly ConcurrentDictionary<string, FarolTask> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Subscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly object _expiredGate = new();
    private readonly Queue<string> _expiredOrder = new();
    private readonly HashSet<string> _expired = new(StringComparer.Ordinal);

    public TimeProvider Time { get; } = time ?? TimeProvider.System;

    public bool Enabled => options.Value.Tasks;

    public static TimeSpan PollInterval { get; } = TimeSpan.FromSeconds(1);

    /// <summary>How long an extension task that ran past its ttl is still kept after it ended.</summary>
    public static TimeSpan MinimumAfterEnd { get; } = TimeSpan.FromMinutes(1);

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

    /// <summary>Makes a tracked task visible to <c>tasks/*</c>; false when the client cancelled its request first.</summary>
    public bool Publish(FarolTask task)
    {
        if (!task.TryBecomeVisible())
        {
            return false;
        }

        _tasks[task.Id] = task;
        Purge();
        return true;
    }

    /// <summary>The threshold of extension calls (spec 004), within 0 to 3600 s.</summary>
    public TimeSpan TaskAfter => TimeSpan.FromSeconds(Math.Clamp(options.Value.TaskAfterSeconds, 0, FarolEngineOptions.MaxTaskAfterSeconds));

    /// <summary>
    /// Remembers an extension call by its original request id until it becomes a task or ends, so that cancelling the
    /// request stops it until then (spec 004).
    /// </summary>
    public void TrackRequest(string session, string requestId, FarolTask task) => _requests[Key(session, requestId, TaskForm.Extension)] = task;

    public void UntrackRequest(string session, string requestId) => _requests.TryRemove(Key(session, requestId, TaskForm.Extension), out _);

    public FarolTask? FindRequest(string session, string requestId) =>
        _requests.TryGetValue(Key(session, requestId, TaskForm.Extension), out var task) ? task : null;

    /// <summary>
    /// A <c>subscriptions/listen</c> asking for task notifications (spec 004, AC-98), by its request id, which the SDK
    /// writes as the <c>subscriptionId</c> of its acknowledgement. It keeps the ids of this session's extension tasks
    /// it named, known when it was acknowledged.
    /// </summary>
    public sealed record Subscription(string Session, string Key, JsonNode Id, IReadOnlyList<string> Requested)
    {
        public HashSet<string> TaskIds { get; } = new(StringComparer.Ordinal);
    }

    public void Subscribe(Subscription subscription) => _subscriptions[Key(subscription.Session, subscription.Key, TaskForm.Extension)] = subscription;

    public Subscription? FindSubscription(string session, string key) =>
        _subscriptions.TryGetValue(Key(session, key, TaskForm.Extension), out var subscription) ? subscription : null;

    public bool Unsubscribe(string session, string key) => _subscriptions.TryRemove(Key(session, key, TaskForm.Extension), out _);

    /// <summary>The subscriptions that follow a task.</summary>
    public IReadOnlyList<Subscription> SubscriptionsOf(FarolTask task)
    {
        var found = new List<Subscription>();
        foreach (var subscription in _subscriptions.Values)
        {
            lock (subscription.TaskIds)
            {
                if (subscription.Session == task.Session && subscription.TaskIds.Contains(task.Id))
                {
                    found.Add(subscription);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Called when a task's call has returned: from then on its response, if any, has been caught, so the run is
    /// forgotten. A call that never became a task is let go of here; a task is when it is dropped.
    /// </summary>
    public void Finished(FarolTask task)
    {
        _runs.TryRemove(task.RunId, out _);
        if (!task.Visible)
        {
            task.Release();
        }
    }

    public FarolTask? FindRun(RequestId id) => _runs.TryGetValue(id, out var task) ? task : null;

    /// <summary>
    /// The session's task with this id, in this form; <paramref name="expired"/> when it was dropped. A task of the
    /// other form is unknown here (spec 004).
    /// </summary>
    public FarolTask? Find(string session, string id, out bool expired, TaskForm form = TaskForm.Classic)
    {
        Purge();
        if (_tasks.TryGetValue(id, out var task) && task.Session == session && task.Form == form)
        {
            expired = false;
            return task;
        }

        lock (_expiredGate)
        {
            expired = _expired.Contains(Key(session, id, form));
        }

        return null;
    }

    /// <summary>The session's 2025-11-25 tasks, newest first: the extension has no <c>tasks/list</c>.</summary>
    public IReadOnlyList<FarolTask> List(string session)
    {
        Purge();
        return [.. _tasks.Values.Where(t => t.Session == session && t.Form == TaskForm.Classic).OrderByDescending(t => t.Sequence)];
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
            if (task.EndedAt is { } ended && ExpiresAt(task, ended) <= now && task.Finished.IsCompleted)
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

        task.Release();

        lock (_expiredGate)
        {
            var key = Key(task.Session, task.Id, task.Form);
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

    /// <summary>
    /// A 2025-11-25 task is kept its ttl after it ended. The extension counts <c>ttlMs</c> from creation, so a task
    /// that ran past it is still kept <see cref="MinimumAfterEnd"/> after it ended, for the client's next poll (spec
    /// 004 log).
    /// </summary>
    private static DateTimeOffset ExpiresAt(FarolTask task, DateTimeOffset ended) => task.Form == TaskForm.Classic
        ? ended + task.Ttl
        : Later(task.CreatedAt + task.Ttl, ended + MinimumAfterEnd);

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static string Key(string session, string id, TaskForm form) => $"{session}\n{id}\n{form}";
}
