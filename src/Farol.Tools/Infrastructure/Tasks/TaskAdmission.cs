using ModelContextProtocol.Protocol;

namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>
/// The moment a task-augmented call becomes a task: once it has passed the checks a synchronous call makes first. A
/// call refused before that answers as it would without a task, and no task is created (spec 003).
/// </summary>
internal static class TaskAdmission
{
    private const string Key = "farol.task.admission";

    /// <summary>Marks the call's context so <see cref="Admit"/> can signal it; returns what completes then.</summary>
    public static Task Prepare(JsonRpcMessageContext context)
    {
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Items ??= new Dictionary<string, object?>();
        context.Items[Key] = admitted;
        return admitted.Task;
    }

    /// <summary>The call passed its checks; does nothing for a call that is not a task.</summary>
    public static void Admit(JsonRpcRequest? request)
    {
        if (request?.Context?.Items is { } items && items.TryGetValue(Key, out var value) && value is TaskCompletionSource admitted)
        {
            admitted.TrySetResult();
        }
    }
}
