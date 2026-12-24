using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
internal sealed class TaskRegistry(IOptions<FarolEngineOptions> options, TimeProvider? time = null) : IServerTasks, IDisposable
{
    public const int MaxEndedPerSession = 100;
    private const int MaxRememberedExpired = 1000;

    /// <summary>How many listens without a session are open at once (spec 006).</summary>
    public const int MaxHeldListens = 16;

    private readonly ConcurrentDictionary<string, FarolTask> _tasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<RequestId, FarolTask> _runs = new();
    private readonly ConcurrentDictionary<string, FarolTask> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Subscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly List<Subscription> _held = [];
    private bool _stopping;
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
    /// The key of a session's tasks: its id, or one key for the single session of a stdio server. The clients that have no
    /// session over HTTP (protocol 2026-07-28) share that key by design: all of them hold the one user's token (spec 006).
    /// </summary>
    public static string SessionOf(McpServer server) => server.SessionId ?? "";

    /// <summary>Whether a request came over HTTP without a session: its connection is its own, and closes with it.</summary>
    public static bool HasNoSession(MessageContext context) =>
        context.Server.SessionId is null && context.JsonRpcMessage.Context?.RelatedTransport is not null;

    /// <summary>
    /// The key within which request ids are unique: the session's, or the request's own over HTTP without a session, where
    /// two clients may use the same ids at once.
    /// </summary>
    public static string ConnectionOf(MessageContext context) => HasNoSession(context)
        ? Connections.GetValue(context.JsonRpcMessage.Context!.RelatedTransport!, static _ => $"request {NewId()}")
        : SessionOf(context.Server);

    private static readonly ConditionalWeakTable<ITransport, string> Connections = [];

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
    public void TrackRequest(string connection, string requestId, FarolTask task) => _requests[Key(connection, requestId, TaskForm.Extension)] = task;

    public void UntrackRequest(string connection, string requestId) => _requests.TryRemove(Key(connection, requestId, TaskForm.Extension), out _);

    public FarolTask? FindRequest(string connection, string requestId) =>
        _requests.TryGetValue(Key(connection, requestId, TaskForm.Extension), out var task) ? task : null;

    /// <summary>
    /// A <c>subscriptions/listen</c> asking for task notifications (spec 004, AC-98), by its request id, which the SDK
    /// writes as the <c>subscriptionId</c> of its acknowledgement. It keeps the ids of this session's extension tasks
    /// it named, known when it was acknowledged.
    /// </summary>
    public sealed class Subscription(string session, string connection, string key, JsonNode id, McpServer server, IReadOnlyList<string> requested)
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _taskIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _notified = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Session => session;

        public string Connection => connection;

        public string Key => key;

        public JsonNode Id => id;

        /// <summary>The server bound to the listen's own request, whose stream carries its notifications.</summary>
        public McpServer Server => server;

        public IReadOnlyList<string> Requested => requested;

        public IReadOnlyList<string> TaskIds
        {
            get
            {
                lock (_gate)
                {
                    return [.. _taskIds];
                }
            }
        }

        public bool FollowsNothing => TaskIds.Count == 0;

        /// <summary>Completes when the end of every task it follows has been notified, or at <see cref="End"/>.</summary>
        public Task Ended => _ended.Task;

        public void Follow(IEnumerable<string> taskIds)
        {
            lock (_gate)
            {
                _taskIds.UnionWith(taskIds);
            }
        }

        public bool Follows(string taskId)
        {
            lock (_gate)
            {
                return _taskIds.Contains(taskId);
            }
        }

        /// <summary>The end of a task was notified.</summary>
        public void Notified(string taskId)
        {
            lock (_gate)
            {
                _notified.Add(taskId);
                if (!_taskIds.IsSubsetOf(_notified))
                {
                    return;
                }
            }

            End();
        }

        public void End() => _ended.TrySetResult();
    }

    public void Subscribe(Subscription subscription) => _subscriptions[Key(subscription.Connection, subscription.Key, TaskForm.Extension)] = subscription;

    /// <summary>
    /// Subscribes a listen whose request Farol keeps open itself (spec 006). At most <see cref="MaxHeldListens"/> are open
    /// at once: the oldest ends for a new one, so clients that leave without closing cannot pile up requests.
    /// </summary>
    public void Hold(Subscription subscription)
    {
        lock (_held)
        {
            if (_stopping)
            {
                subscription.End();
                return;
            }

            while (_held.Count >= MaxHeldListens)
            {
                _held[0].End();
                _held.RemoveAt(0);
            }

            _held.Add(subscription);
        }

        Subscribe(subscription);
    }

    public Subscription? FindSubscription(string connection, string key) =>
        _subscriptions.TryGetValue(Key(connection, key, TaskForm.Extension), out var subscription) ? subscription : null;

    public void Unsubscribe(string connection, string key) => _subscriptions.TryRemove(Key(connection, key, TaskForm.Extension), out _);

    public void Unsubscribe(Subscription subscription)
    {
        lock (_held)
        {
            _held.Remove(subscription);
        }

        Unsubscribe(subscription.Connection, subscription.Key);
    }

    /// <summary>The subscriptions that follow a task.</summary>
    public IReadOnlyList<Subscription> SubscriptionsOf(FarolTask task) =>
        [.. _subscriptions.Values.Where(s => s.Session == task.Session && s.Follows(task.Id))];

    /// <inheritdoc/>
    public void EndSession(string session)
    {
        foreach (var task in _runs.Values.Concat(_tasks.Values).Distinct().Where(t => t.Session == session).ToList())
        {
            task.Cancel(Time.GetUtcNow());
        }
    }

    /// <inheritdoc/>
    public void EndAll()
    {
        lock (_held)
        {
            _stopping = true;
            _held.ForEach(s => s.End());
            _held.Clear();
        }

        foreach (var task in _runs.Values.Concat(_tasks.Values).Distinct().ToList())
        {
            task.Cancel(Time.GetUtcNow());
        }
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
