using ModelContextProtocol.Protocol;

namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>
/// A <c>tools/call</c> that the client asked to run as a task, as the tool sees it while it runs (spec 003). The call
/// becomes a task when the tool calls <see cref="Admit"/>, once it has passed the checks a synchronous call makes first
/// (arguments, <c>--read-only</c>, <c>conflict</c>): a call refused before that answers as it would without a task, and
/// no task is created.
/// </summary>
internal sealed class TaskCall(string id, string tool)
{
    private const string Key = "farol.task.call";
    private static readonly AsyncLocal<TaskCall?> s_current = new();
    private readonly TaskCompletionSource _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The task call the current tool runs for, or null for a synchronous call.</summary>
    public static TaskCall? Current => s_current.Value;

    public string Id { get; } = id;

    public string Tool { get; } = tool;

    public Task Admitted => _admitted.Task;

    /// <summary>The call passed its checks: the client gets its task now.</summary>
    public void Admit() => _admitted.TrySetResult();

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
