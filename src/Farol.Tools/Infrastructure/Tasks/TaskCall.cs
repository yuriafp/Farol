using ModelContextProtocol.Protocol;

namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>
/// A <c>tools/call</c> that the client asked to run as a task, as the tool sees it while it runs (spec 003). The call
/// becomes a task when the tool calls <see cref="Admit"/>, once it has passed the checks a synchronous call makes first
/// (arguments, <c>--read-only</c>, <c>conflict</c>): a call refused before that answers as it would without a task, and
/// no task is created.
/// </summary>
internal sealed class TaskCall(string id, string tool, TaskForm form = TaskForm.Classic)
{
    private const string Key = "farol.task.call";
    private static readonly AsyncLocal<TaskCall?> s_current = new();
    private readonly TaskCompletionSource _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<SwitchClaim> _claims = [];
    private bool _isTask;

    /// <summary>The task call the current tool runs for, or null for a synchronous call.</summary>
    public static TaskCall? Current => s_current.Value;

    public string Id { get; } = id;

    public string Tool { get; } = tool;

    /// <summary>
    /// The protocol of the call. An extension call (spec 004) runs as a synchronous call until the server makes it a
    /// task (<see cref="BecomeTask"/>), after its threshold.
    /// </summary>
    public TaskForm Form { get; } = form;

    public Task Admitted => _admitted.Task;

    /// <summary>
    /// The call passed its checks: a 2025-11-25 client gets its task now; an extension call starts counting its
    /// threshold.
    /// </summary>
    public void Admit() => _admitted.TrySetResult();

    /// <summary>
    /// Claims the workspace as a task does: at once for a 2025-11-25 task (<paramref name="now"/>), and when an
    /// extension call becomes a task (<paramref name="atSwitch"/>), so that until then it waits like a synchronous call.
    /// An extension call first runs <paramref name="check"/>, which refuses it when another task holds the workspace.
    /// </summary>
    public IDisposable? ClaimWorkspace(Func<IDisposable> now, Func<IDisposable?> atSwitch, Action check)
    {
        if (Form == TaskForm.Classic)
        {
            return now();
        }

        check();
        var claim = new SwitchClaim(atSwitch);
        lock (_claims)
        {
            if (!_isTask)
            {
                _claims.Add(claim);
                return claim;
            }
        }

        claim.Take();
        return claim;
    }

    /// <summary>The server made this extension call a task: the claims it registered are taken now.</summary>
    public void BecomeTask()
    {
        SwitchClaim[] claims;
        lock (_claims)
        {
            _isTask = true;
            claims = [.. _claims];
        }

        foreach (var claim in claims)
        {
            claim.Take();
        }
    }

    /// <summary>A claim taken when the call becomes a task; disposed with the tool's call, taken or not.</summary>
    private sealed class SwitchClaim(Func<IDisposable?> take) : IDisposable
    {
        private readonly object _gate = new();
        private IDisposable? _claim;
        private bool _disposed;

        public void Take()
        {
            lock (_gate)
            {
                if (!_disposed && _claim is null)
                {
                    _claim = take();
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _claim?.Dispose();
                _claim = null;
            }
        }
    }

    /// <summary>The result the tool still made after a cancel (see <see cref="EndAfterCancel"/>).</summary>
    public CallToolResult? ResultAfterCancel { get; private set; }

    /// <summary>Whether the tool could not undo its work after the cancel: the task then ends <c>failed</c>.</summary>
    public bool FailedAfterCancel { get; private set; }

    /// <summary>
    /// A tool that undoes its work when cancelled (a convert restoring its files) says how that went. The SDK answers a
    /// cancelled call with nothing, so the result reaches <c>tasks/result</c> this way.
    /// </summary>
    public void EndAfterCancel(CallToolResult result, bool failed)
    {
        ResultAfterCancel = result;
        FailedAfterCancel = failed;
    }

    /// <summary>How refusals name the task.</summary>
    public override string ToString() => $"Task {Id} ({Tool})";

    /// <summary>Puts the call in the request's context, where <see cref="RunAsync"/> finds it.</summary>
    public void Attach(JsonRpcMessageContext context)
    {
        context.Items ??= new Dictionary<string, object?>();
        context.Items[Key] = this;
    }

    /// <summary>Runs a tool with <see cref="Current"/> set to the request's task call, if it has one.</summary>
    public static async ValueTask<T> RunAsync<T>(JsonRpcRequest? request, Func<ValueTask<T>> tool)
    {
        s_current.Value = request?.Context?.Items is { } items && items.TryGetValue(Key, out var value) ? value as TaskCall : null;
        return await tool().ConfigureAwait(false);
    }
}
