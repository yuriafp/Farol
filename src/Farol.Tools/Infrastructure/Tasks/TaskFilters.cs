using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>
/// MCP tasks (specification 2025-11-25, Tasks; spec 003) over the SDK's message filters, which have no task support
/// up to 2.4.0. Everything task-related is here, so an SDK with tasks can replace it in one place.
/// <list type="bullet">
/// <item>A <c>tools/call</c> with <c>task</c> for one of <see cref="Supported"/> runs under a request id of its own;
/// once the call passes its checks (<see cref="TaskCall"/>) the client gets the task, and the call's response is
/// kept for <c>tasks/result</c>. A call refused by its checks answers as without a task.</item>
/// <item><c>tasks/get</c>, <c>tasks/result</c>, <c>tasks/list</c> and <c>tasks/cancel</c> are answered here.</item>
/// <item>The outgoing side adds the capability and each supported tool's <c>execution.taskSupport</c>, keeps the
/// task calls' responses, and turns their progress into status messages and notifications.</item>
/// </list>
/// </summary>
internal static class TaskFilters
{
    public const string StatusNotification = "notifications/tasks/status";
    public const string RelatedTaskMeta = "io.modelcontextprotocol/related-task";
    private const string MethodKey = "farol.task.method";
    private const int PageSize = 50;

    /// <summary>The tools that run as tasks when asked; every other tool declares no task support.</summary>
    public static IReadOnlySet<string> Supported { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dotnet_build", "dotnet_test", "dotnet_workspace", "dotnet_convert_project",
    };

    public static IMcpServerBuilder WithFarolTasks(this IMcpServerBuilder builder)
    {
        builder.Services.AddSingleton<TaskRegistry>();
        return builder.WithMessageFilters(filters =>
        {
            filters.AddIncomingFilter(Incoming);
            filters.AddOutgoingFilter(Outgoing);
        });
    }

    private static TaskRegistry? Registry(MessageContext context) =>
        context.Server.Services?.GetService<TaskRegistry>() is { Enabled: true } registry ? registry : null;

    private static McpMessageHandler Incoming(McpMessageHandler next) => async (context, cancellationToken) =>
    {
        if (context.JsonRpcMessage is not JsonRpcRequest request || Registry(context) is not { } registry)
        {
            await next(context, cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (request.Method)
        {
            case RequestMethods.Initialize or RequestMethods.ServerDiscover or RequestMethods.ToolsList:
                context.Items[MethodKey] = request.Method;
                await next(context, cancellationToken).ConfigureAwait(false);
                return;
            case RequestMethods.ToolsCall when request.Params is JsonObject p && p["task"] is not null:
                await StartAsync(next, context, request, p, registry, cancellationToken).ConfigureAwait(false);
                return;
            case "tasks/get":
                await AnswerAsync(context, request, Get(context, request, registry), cancellationToken).ConfigureAwait(false);
                return;
            case "tasks/result":
                await AnswerAsync(context, request, await ResultAsync(context, request, registry, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return;
            case "tasks/list":
                await AnswerAsync(context, request, List(context, request, registry), cancellationToken).ConfigureAwait(false);
                return;
            case "tasks/cancel":
                await AnswerAsync(context, request, await CancelAsync(context, request, registry).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return;
            default:
                await next(context, cancellationToken).ConfigureAwait(false);
                return;
        }
    };

    private static McpMessageHandler Outgoing(McpMessageHandler next) => async (context, cancellationToken) =>
    {
        if (Registry(context) is { } registry)
        {
            switch (context.JsonRpcMessage)
            {
                case JsonRpcResponse response when registry.FindRun(response.Id) is { } task:
                    task.Respond(response.Result, registry.Time.GetUtcNow());
                    return;
                case JsonRpcError error when registry.FindRun(error.Id) is { } task:
                    task.Fail(error.Error, registry.Time.GetUtcNow());
                    return;
                case JsonRpcResponse { Result: JsonObject result } when context.Items.TryGetValue(MethodKey, out var method):
                    Declare(method as string, result);
                    break;
                case JsonRpcNotification { Method: NotificationMethods.ProgressNotification, Params: JsonObject progress }
                    when progress["progressToken"] is JsonValue token && token.TryGetValue<string>(out var id) && id.StartsWith(FarolTask.RunPrefix, StringComparison.Ordinal):
                    if (registry.FindRun(new RequestId(id)) is not { } running)
                    {
                        return;
                    }

                    if (running.Progress(progress["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : null, registry.Time.GetUtcNow()) && running.Visible)
                    {
                        await NotifyAsync(running).ConfigureAwait(false);
                    }

                    if (running.ClientProgressToken is null)
                    {
                        return;
                    }

                    progress["progressToken"] = running.ClientProgressToken.DeepClone();
                    break;
            }
        }

        await next(context, cancellationToken).ConfigureAwait(false);
    };

    /// <summary>The task capability on <c>initialize</c> (and <c>server/discover</c>); task support on the four tools.</summary>
    private static void Declare(string? method, JsonObject result)
    {
        if (method is RequestMethods.ToolsList)
        {
            foreach (var tool in (result["tools"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (tool["name"] is JsonValue name && name.TryGetValue<string>(out var n) && Supported.Contains(n))
                {
                    tool["execution"] = new JsonObject { ["taskSupport"] = "optional" };
                }
            }
        }
        else if (result["capabilities"] is JsonObject capabilities)
        {
            capabilities["tasks"] = new JsonObject
            {
                ["list"] = new JsonObject(),
                ["cancel"] = new JsonObject(),
                ["requests"] = new JsonObject { ["tools"] = new JsonObject { ["call"] = new JsonObject() } },
            };
        }
    }

    private static async Task StartAsync(McpMessageHandler next, MessageContext context, JsonRpcRequest request, JsonObject parameters, TaskRegistry registry, CancellationToken cancellationToken)
    {
        var tool = parameters["name"] is JsonValue name && name.TryGetValue<string>(out var n) ? n : null;
        if (tool is null || !Supported.Contains(tool))
        {
            await AnswerAsync(context, request, Error(McpErrorCode.MethodNotFound,
                $"{tool ?? "This tool"} does not run as a task; call it without 'task'. Tools that do: {string.Join(", ", Supported.Order(StringComparer.Ordinal))}."), cancellationToken).ConfigureAwait(false);
            return;
        }

        long? ttl = parameters["task"] is JsonObject t && t["ttl"] is JsonValue v && v.TryGetValue<double>(out var ms) ? (long)ms : null;
        var call = (JsonObject)parameters.DeepClone();
        call.Remove("task");
        var meta = call["_meta"] as JsonObject ?? [];
        var clientToken = meta["progressToken"]?.DeepClone();
        var task = new FarolTask(TaskRegistry.NewId(), TaskRegistry.SessionOf(context.Server), tool, registry.Ttl(ttl), TaskRegistry.PollInterval,
            registry.Time.GetUtcNow(), context.Server, clientToken);
        meta["progressToken"] = FarolTask.RunPrefix + task.Id;
        call["_meta"] = meta;

        request.Context ??= new JsonRpcMessageContext();
        var taskCall = new TaskCall(task.Id, tool);
        taskCall.Attach(request.Context);
        var admitted = taskCall.Admitted;
        context.JsonRpcMessage = new JsonRpcRequest { Id = task.RunId, Method = request.Method, Params = call, Context = request.Context };
        registry.Track(task);
        var run = RunAsync(next, context, task, taskCall, registry);

        // Admission completes its waiters asynchronously, so a call that ends at once can finish first: what counts is
        // whether it was admitted, not which one completed first.
        await Task.WhenAny(admitted, run).ConfigureAwait(false);
        if (!admitted.IsCompleted)
        {
            // Refused by its checks, or done before it said it started: the answer a call without a task gets.
            registry.Untrack(task);
            var (result, error) = task.Outcome();
            await AnswerAsync(context, request, error is null ? result : Error(error), cancellationToken).ConfigureAwait(false);
            return;
        }

        registry.Publish(task);
        // The task as it was when created; a call that already ended shows its status at the client's first tasks/get.
        var created = task.ToJson();
        created["status"] = FarolTask.Working;
        created.Remove("statusMessage");
        created["lastUpdatedAt"] = created["createdAt"]!.DeepClone();
        // The task runs from here on: the client gets it even if its request was cancelled meanwhile.
        await AnswerAsync(context, request, new JsonObject { ["task"] = created }, CancellationToken.None).ConfigureAwait(false);
        _ = NotifyWhenEndedAsync(task);
    }

    /// <summary>Runs the call to its end in the background; its response is kept by <see cref="Outgoing"/>.</summary>
    private static async Task RunAsync(McpMessageHandler next, MessageContext context, FarolTask task, TaskCall call, TaskRegistry registry)
    {
        await Task.Yield();
        try
        {
            await next(context, task.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (task.Cancellation.IsCancellationRequested)
        {
            // tasks/cancel already set the status.
        }
        catch (McpProtocolException ex)
        {
            task.Fail(new JsonRpcErrorDetail { Code = (int)ex.ErrorCode, Message = ex.Message }, registry.Time.GetUtcNow());
        }
        catch (McpException ex)
        {
            task.Fail(new JsonRpcErrorDetail { Code = (int)McpErrorCode.InternalError, Message = ex.Message }, registry.Time.GetUtcNow());
        }
        catch (Exception)
        {
            task.Fail(new JsonRpcErrorDetail { Code = (int)McpErrorCode.InternalError, Message = "An error occurred." }, registry.Time.GetUtcNow());
        }
        finally
        {
            if (call.ResultAfterCancel is { } late)
            {
                task.RespondAfterCancel(JsonSerializer.SerializeToNode(late, McpJsonUtilities.DefaultOptions), call.FailedAfterCancel, registry.Time.GetUtcNow());
            }

            task.MarkFinished(registry.Time.GetUtcNow());
            registry.Finished(task);
        }
    }

    private static async Task NotifyWhenEndedAsync(FarolTask task)
    {
        await task.Finished.ConfigureAwait(false);
        await NotifyAsync(task).ConfigureAwait(false);
    }

    private static async Task NotifyAsync(FarolTask task)
    {
        try
        {
            await task.Server.SendMessageAsync(new JsonRpcNotification { Method = StatusNotification, Params = task.ToJson() }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // Status notifications are optional; a client gone meanwhile still has tasks/get.
        }
    }

    private static object Get(MessageContext context, JsonRpcRequest request, TaskRegistry registry) =>
        Find(context, request, registry, out var problem) is { } task ? task.ToJson() : problem!;

    private static async Task<object> ResultAsync(MessageContext context, JsonRpcRequest request, TaskRegistry registry, CancellationToken cancellationToken)
    {
        if (Find(context, request, registry, out var problem) is not { } task)
        {
            return problem!;
        }

        await task.Finished.WaitAsync(cancellationToken).ConfigureAwait(false);
        var (result, error) = task.Outcome();
        if (error is not null)
        {
            return Error(error);
        }

        var json = result as JsonObject ?? [];
        var meta = json["_meta"] as JsonObject ?? [];
        meta[RelatedTaskMeta] = new JsonObject { ["taskId"] = task.Id };
        json["_meta"] = meta;
        return json;
    }

    private static object List(MessageContext context, JsonRpcRequest request, TaskRegistry registry)
    {
        var offset = 0;
        if (request.Params is JsonObject p && p["cursor"] is JsonValue c && c.TryGetValue<string>(out var cursor)
            && !(int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) && offset >= 0))
        {
            return Error(McpErrorCode.InvalidParams, $"Unknown cursor '{cursor}'; pass the nextCursor of the previous page.");
        }

        var tasks = registry.List(TaskRegistry.SessionOf(context.Server));
        var page = new JsonObject { ["tasks"] = new JsonArray([.. tasks.Skip(offset).Take(PageSize).Select(t => (JsonNode)t.ToJson())]) };
        if (offset + PageSize < tasks.Count)
        {
            page["nextCursor"] = (offset + PageSize).ToString(CultureInfo.InvariantCulture);
        }

        return page;
    }

    private static async Task<object> CancelAsync(MessageContext context, JsonRpcRequest request, TaskRegistry registry)
    {
        if (Find(context, request, registry, out var problem) is not { } task)
        {
            return problem!;
        }

        if (!task.Cancel(registry.Time.GetUtcNow()))
        {
            return Error(McpErrorCode.InvalidParams, $"Task '{task.Id}' has already ended ({task.Status}); only a working task can be cancelled.");
        }

        await NotifyAsync(task).ConfigureAwait(false);
        return task.ToJson();
    }

    private static FarolTask? Find(MessageContext context, JsonRpcRequest request, TaskRegistry registry, out JsonRpcErrorDetail? problem)
    {
        var id = request.Params is JsonObject p && p["taskId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (id is null)
        {
            problem = Error(McpErrorCode.InvalidParams, $"{request.Method} needs 'taskId'.");
            return null;
        }

        var task = registry.Find(TaskRegistry.SessionOf(context.Server), id, out var expired);
        problem = task is not null ? null : Error(McpErrorCode.InvalidParams, expired
            ? $"Task '{id}' expired: an ended task is kept for its ttl. Run the call again."
            : $"Unknown task '{id}'. tasks/list gives this session's tasks.");
        return task;
    }

    private static JsonRpcErrorDetail Error(McpErrorCode code, string message) => new() { Code = (int)code, Message = message };

    private static JsonRpcErrorDetail Error(JsonRpcErrorDetail error) => new() { Code = error.Code, Message = error.Message, Data = error.Data };

    /// <summary>
    /// Answers the client's request with a result (a JSON node) or an error. The SDK takes no message context from a
    /// filter; over stdio the answer has one way to go.
    /// </summary>
    private static Task AnswerAsync(MessageContext context, JsonRpcRequest request, object? answer, CancellationToken cancellationToken) =>
        context.Server.SendMessageAsync(
            answer is JsonRpcErrorDetail error
                ? new JsonRpcError { Id = request.Id, Error = error }
                : new JsonRpcResponse { Id = request.Id, Result = answer as JsonNode },
            cancellationToken);
}
