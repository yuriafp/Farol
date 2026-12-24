using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Farol.Engine.Building;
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
/// <item>Requests of protocol 2026-07-28 get the tasks extension instead (spec 004): a <c>tools/call</c> that declares
/// it becomes a task the server decides on, and <c>tasks/get</c>, <c>tasks/cancel</c> and <c>tasks/update</c> answer
/// in the extension's form. Each task answers only in the form it was created in.</item>
/// </list>
/// </summary>
internal static class TaskFilters
{
    public const string StatusNotification = "notifications/tasks/status";
    public const string RelatedTaskMeta = "io.modelcontextprotocol/related-task";
    private const string MethodKey = "farol.task.method";
    private const int PageSize = 50;

    /// <summary>The tasks extension of protocol 2026-07-28 (spec 004).</summary>
    public const string Extension = "io.modelcontextprotocol/tasks";
    public const string ExtensionProtocol = "2026-07-28";
    private const string ProtocolVersionMeta = "io.modelcontextprotocol/protocolVersion";
    private const string ClientCapabilitiesMeta = "io.modelcontextprotocol/clientCapabilities";

    /// <summary>The error for a request that lacks a capability it needs (protocol 2026-07-28).</summary>
    private const int MissingCapability = -32021;

    private const string ListenMethod = "subscriptions/listen";
    private const string AcknowledgedNotification = "notifications/subscriptions/acknowledged";
    private const string SubscriptionIdMeta = "io.modelcontextprotocol/subscriptionId";

    /// <summary>The extension's task notification (spec 004, AC-98).</summary>
    public const string TasksNotification = "notifications/tasks";

    /// <summary>The tools that run as tasks when asked; every other tool declares no task support.</summary>
    public static IReadOnlySet<string> Supported { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dotnet_build", "dotnet_test", "dotnet_workspace", "dotnet_convert_project", "dotnet_upgrade_package",
    };

    public static IMcpServerBuilder WithFarolTasks(this IMcpServerBuilder builder)
    {
        builder.Services.AddSingleton<TaskRegistry>();
        builder.Services.AddSingleton<IServerTasks>(services => services.GetRequiredService<TaskRegistry>());

        // The registry comes from the root services: over HTTP, a request without a session has services of its own, which
        // are gone while the task it started still runs (spec 006, slice 0).
        builder.Services.AddOptions<McpServerOptions>().Configure<TaskRegistry>((options, registry) =>
        {
            if (registry.Enabled)
            {
                options.Filters.Message.IncomingFilters.Add(next => Incoming(next, registry));
                options.Filters.Message.OutgoingFilters.Add(next => Outgoing(next, registry));
            }
        });
        return builder;
    }

    private static McpMessageHandler Incoming(McpMessageHandler next, TaskRegistry registry) => async (context, cancellationToken) =>
    {
        // An extension call runs under a request id of its own: cancelling the client's request stops it only until it
        // becomes a task; after that, only tasks/cancel does (spec 004).
        if (context.JsonRpcMessage is JsonRpcNotification { Method: NotificationMethods.CancelledNotification, Params: JsonObject cancelled }
            && cancelled["requestId"] is { } cancelledId
            && registry.FindRequest(TaskRegistry.ConnectionOf(context), cancelledId.ToJsonString()) is { } pending)
        {
            pending.CancelRequest();
            return;
        }

        // A listen the client ends stops its task notifications; the SDK still closes the listen itself.
        if (context.JsonRpcMessage is JsonRpcNotification { Method: NotificationMethods.CancelledNotification, Params: JsonObject ended }
            && ended["requestId"] is { } endedId)
        {
            registry.Unsubscribe(TaskRegistry.ConnectionOf(context), endedId.ToJsonString());
        }

        if (context.JsonRpcMessage is JsonRpcRequest { Method: ListenMethod } listen
            && listen.Params is JsonObject lp && lp["notifications"] is JsonObject wanted && wanted["taskIds"] is JsonArray taskIds)
        {
            if (!DeclaresExtension(listen))
            {
                await AnswerAsync(context, listen, MissingExtension(listen.Method), cancellationToken).ConfigureAwait(false);
                return;
            }

            var subscription = new TaskRegistry.Subscription(
                TaskRegistry.SessionOf(context.Server), TaskRegistry.ConnectionOf(context), RequestKey(listen.Id),
                JsonSerializer.SerializeToNode(listen.Id, McpJsonUtilities.DefaultOptions)!, context.Server,
                [.. taskIds.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()]);
            if (TaskRegistry.HasNoSession(context))
            {
                await HoldListenAsync(context, listen, subscription, registry, cancellationToken).ConfigureAwait(false);
                return;
            }

            // The SDK keeps the listen open and acknowledges it; the outgoing side adds the task ids it knows.
            registry.Subscribe(subscription);
            try
            {
                await next(context, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // A listen that never opened follows nothing.
                registry.Unsubscribe(subscription);
                throw;
            }

            return;
        }

        if (context.JsonRpcMessage is not JsonRpcRequest request)
        {
            await next(context, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsExtensionProtocol(request) && request.Method is RequestMethods.ToolsCall or "tasks/get" or "tasks/cancel" or "tasks/update" or "tasks/result" or "tasks/list")
        {
            await ExtensionAsync(next, context, request, registry, cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (request.Method)
        {
            case RequestMethods.Initialize or RequestMethods.ServerDiscover or RequestMethods.ToolsList:
                context.Items[MethodKey] = request.Method;
                await next(context, cancellationToken).ConfigureAwait(false);
                return;
            case RequestMethods.ToolsCall when request.Params is JsonObject p && p["task"] is not null:
                await StartAsync(next, context, request, p, registry, TaskForm.Classic, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// A listen over HTTP without a session, which the SDK would acknowledge and answer at once, as nothing of its own
    /// could come later. Farol acknowledges it and keeps its request open while there is something to follow (spec 006).
    /// </summary>
    private static async Task HoldListenAsync(MessageContext context, JsonRpcRequest request, TaskRegistry.Subscription subscription, TaskRegistry registry, CancellationToken cancellationToken)
    {
        registry.Hold(subscription);
        try
        {
            var acknowledged = new JsonObject
            {
                ["notifications"] = new JsonObject(),
                ["_meta"] = new JsonObject { [SubscriptionIdMeta] = subscription.Id.DeepClone() },
            };
            // The outgoing side adds the task ids it knows, and tells the state of the tasks that already ended.
            await context.Server.SendMessageAsync(new JsonRpcNotification { Method = AcknowledgedNotification, Params = acknowledged }, cancellationToken).ConfigureAwait(false);
            try
            {
                await subscription.Ended.WaitAsync(subscription.FollowsNothing ? registry.Retention : Timeout.InfiniteTimeSpan, registry.Time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Nothing to follow for as long as an ended task is kept.
            }

            await AnswerAsync(context, request, Complete([]), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            registry.Unsubscribe(subscription);
        }
    }

    private static McpMessageHandler Outgoing(McpMessageHandler next, TaskRegistry registry) => async (context, cancellationToken) =>
    {
        var answeredId = context.JsonRpcMessage switch
        {
            JsonRpcResponse r => r.Id,
            JsonRpcError e => e.Id,
            _ => (RequestId?)null,
        };
        if (answeredId is { Id: not null } answered && registry.FindRun(answered) is null)
        {
            // A listen that was refused, or that the SDK closed, follows nothing more.
            registry.Unsubscribe(TaskRegistry.ConnectionOf(context), RequestKey(answered));
        }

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
            case JsonRpcNotification { Method: AcknowledgedNotification, Params: JsonObject acknowledged }:
                if (Acknowledge(context, registry, acknowledged) is not var (subscription, followed))
                {
                    break;
                }

                // It follows them from after its acknowledgement, which must come first on its stream.
                await next(context, cancellationToken).ConfigureAwait(false);
                subscription.Follow(followed);
                // A task that ended before the listen would otherwise never be notified.
                foreach (var ended in TerminalTasks(registry, subscription))
                {
                    await NotifyExtensionAsync(registry, ended, subscription).ConfigureAwait(false);
                }

                return;
            case JsonRpcNotification { Method: NotificationMethods.ProgressNotification, Params: JsonObject progress }
                when progress["progressToken"] is JsonValue token && token.TryGetValue<string>(out var id) && id.StartsWith(FarolTask.RunPrefix, StringComparison.Ordinal):
                if (registry.FindRun(new RequestId(id)) is not { } running)
                {
                    return;
                }

                if (running.Progress(progress["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : null, registry.Time.GetUtcNow())
                    && running.Visible)
                {
                    await (running.Form == TaskForm.Classic ? NotifyAsync(running) : NotifyExtensionAsync(registry, running)).ConfigureAwait(false);
                }

                // An extension task never sends notifications/progress: its progress is the status message.
                if (running.ClientProgressToken is null || (running.Form == TaskForm.Extension && running.Visible))
                {
                    return;
                }

                progress["progressToken"] = running.ClientProgressToken.DeepClone();
                break;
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
            if (method is RequestMethods.ServerDiscover)
            {
                var extensions = capabilities["extensions"] as JsonObject ?? [];
                extensions[Extension] = new JsonObject();
                capabilities["extensions"] = extensions;
            }

            capabilities["tasks"] = new JsonObject
            {
                ["list"] = new JsonObject(),
                ["cancel"] = new JsonObject(),
                ["requests"] = new JsonObject { ["tools"] = new JsonObject { ["call"] = new JsonObject() } },
            };
        }
    }

    private static async Task StartAsync(McpMessageHandler next, MessageContext context, JsonRpcRequest request, JsonObject parameters, TaskRegistry registry, TaskForm form, CancellationToken cancellationToken)
    {
        var tool = parameters["name"] is JsonValue name && name.TryGetValue<string>(out var n) ? n : null;
        if (tool is null || !Supported.Contains(tool))
        {
            await AnswerAsync(context, request, Error(McpErrorCode.MethodNotFound,
                $"{tool ?? "This tool"} does not run as a task; call it without 'task'. Tools that do: {string.Join(", ", Supported.Order(StringComparer.Ordinal))}."), cancellationToken).ConfigureAwait(false);
            return;
        }

        // The extension has no ttl from the client: the server sets ttlMs.
        long? ttl = form == TaskForm.Classic && parameters["task"] is JsonObject t && t["ttl"] is JsonValue v && v.TryGetValue<double>(out var ms) ? (long)ms : null;
        var call = (JsonObject)parameters.DeepClone();
        call.Remove("task");
        var meta = call["_meta"] as JsonObject ?? [];
        var clientToken = meta["progressToken"]?.DeepClone();
        var task = new FarolTask(TaskRegistry.NewId(), TaskRegistry.SessionOf(context.Server), tool, registry.Ttl(ttl), TaskRegistry.PollInterval,
            registry.Time.GetUtcNow(), context.Server, clientToken, form);
        meta["progressToken"] = task.RunToken;
        call["_meta"] = meta;

        request.Context ??= new JsonRpcMessageContext();
        var taskCall = new TaskCall(task.Id, tool, form);
        taskCall.Attach(request.Context);
        if (context.Server.Services?.GetService<BuildRunner>() is { } builds)
        {
            // Cancelled, the call may hold the workspace a while longer: a build refused meanwhile says it is stopping.
            _ = task.Cancellation.Token.Register(() => builds.MarkStopping(taskCall.ToString()));
        }

        var admitted = taskCall.Admitted;
        var connection = TaskRegistry.ConnectionOf(context);
        var requestKey = RequestKey(request.Id);
        context.JsonRpcMessage = new JsonRpcRequest { Id = task.RunId, Method = request.Method, Params = call, Context = request.Context };
        registry.Track(task);
        if (form == TaskForm.Extension)
        {
            registry.TrackRequest(connection, requestKey, task);
        }

        // Over HTTP, a client cancels a call by closing its request. Once the call is a task, only tasks/cancel stops it.
        await using var closed = form == TaskForm.Extension ? cancellationToken.UnsafeRegister(static t => ((FarolTask)t!).CancelRequest(), task) : default;
        try
        {
            var run = RunAsync(next, context, task, taskCall, registry);

            // Admission completes its waiters asynchronously, so a call that ends at once can finish first: what counts is
            // whether it was admitted, not which one completed first.
            await Task.WhenAny(admitted, run).ConfigureAwait(false);
            if (admitted.IsCompleted && form == TaskForm.Extension && !await BecomesTaskAsync(run, registry).ConfigureAwait(false))
            {
                // Ended within the threshold: the answer is the call's own.
                await AnswerSynchronouslyAsync(context, request, task, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!admitted.IsCompleted || !registry.Publish(task))
            {
                // Refused by its checks, done before it said it started, or its request cancelled: answered as a call
                // without a task.
                await AnswerSynchronouslyAsync(context, request, task, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            if (form == TaskForm.Extension)
            {
                registry.UntrackRequest(connection, requestKey);
            }
        }

        // From here on, it holds the workspace as a task: other builds and tests of it are refused naming it.
        taskCall.BecomeTask();

        // The task as it was when created; a call that already ended shows its status at the client's first tasks/get.
        var created = form == TaskForm.Classic ? task.ToJson() : task.ToExtensionJson(withOutcome: false);
        created["status"] = FarolTask.Working;
        if (form == TaskForm.Classic)
        {
            created.Remove("statusMessage");
            created["lastUpdatedAt"] = created["createdAt"]!.DeepClone();
        }
        // The task runs from here on: the client gets it even if its request was cancelled meanwhile.
        if (form == TaskForm.Classic)
        {
            await AnswerAsync(context, request, new JsonObject { ["task"] = created }, CancellationToken.None).ConfigureAwait(false);
            _ = NotifyWhenEndedAsync(task);
        }
        else
        {
            // CreateTaskResult: the task's fields at the top level.
            var answer = new JsonObject { ["resultType"] = "task" };
            foreach (var (key, value) in created)
            {
                answer[key] = value?.DeepClone();
            }

            await AnswerAsync(context, request, answer, CancellationToken.None).ConfigureAwait(false);
            _ = NotifyExtensionWhenEndedAsync(registry, task);
        }
    }

    private static IEnumerable<FarolTask> TerminalTasks(TaskRegistry registry, TaskRegistry.Subscription subscription) =>
        subscription.TaskIds.Select(id => registry.Find(subscription.Session, id, out _, TaskForm.Extension)).OfType<FarolTask>().Where(t => t.IsTerminal);

    /// <summary>
    /// Waits for an admitted extension call to end within the threshold (spec 004). True when it still runs then, or the
    /// threshold is 0: the server makes it a task, and from that decision on the answer is the task.
    /// </summary>
    private static async Task<bool> BecomesTaskAsync(Task run, TaskRegistry registry)
    {
        var threshold = registry.TaskAfter;
        if (threshold <= TimeSpan.Zero)
        {
            return true;
        }

        using var stop = new CancellationTokenSource();
        var elapsed = Task.Delay(threshold, registry.Time, stop.Token);
        var first = await Task.WhenAny(run, elapsed).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        return first != run;
    }

    /// <summary>
    /// Answers a call that did not become a task as a call without one: its result or error. A request the client
    /// cancelled gets no answer.
    /// </summary>
    private static async Task AnswerSynchronouslyAsync(MessageContext context, JsonRpcRequest request, FarolTask task, CancellationToken cancellationToken)
    {
        // The run stays tracked until its call returns (RunAsync forgets it then): a call whose request was cancelled may
        // still answer later, and that answer, under the run's own id, must be caught rather than reach the client.
        if (task.CancelledByRequest)
        {
            return;
        }

        await task.Finished.ConfigureAwait(false);
        var (result, error) = task.Outcome();
        await AnswerAsync(context, request, error is null ? result : Error(error), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A request id as its JSON text, the same for a request and a <c>notifications/cancelled</c> naming it.</summary>
    private static string RequestKey(RequestId id) => JsonSerializer.Serialize(id, McpJsonUtilities.DefaultOptions);

    /// <summary>
    /// A request of protocol 2026-07-28 or later, which carries its version in <c>_meta</c>: its tasks are the
    /// extension's (spec 004).
    /// </summary>
    private static bool IsExtensionProtocol(JsonRpcRequest request) =>
        Meta(request)?[ProtocolVersionMeta] is JsonValue v && v.TryGetValue<string>(out var version)
        && string.CompareOrdinal(version, ExtensionProtocol) >= 0;

    /// <summary>Whether the request itself declares the extension; earlier declarations do not count.</summary>
    private static bool DeclaresExtension(JsonRpcRequest request) =>
        Meta(request)?[ClientCapabilitiesMeta] is JsonObject capabilities
        && capabilities["extensions"] is JsonObject extensions
        && extensions[Extension] is JsonObject;

    private static JsonObject? Meta(JsonRpcRequest request) => request.Params is JsonObject p ? p["_meta"] as JsonObject : null;

    /// <summary>
    /// <c>tools/call</c> and <c>tasks/*</c> under 2026-07-28. A call that declares the extension, of a tool that runs
    /// as a task, becomes an extension task once admitted; any other call runs as without tasks. <c>tasks/result</c>
    /// and <c>tasks/list</c> do not exist there.
    /// </summary>
    private static async Task ExtensionAsync(McpMessageHandler next, MessageContext context, JsonRpcRequest request, TaskRegistry registry, CancellationToken cancellationToken)
    {
        if (request.Method is RequestMethods.ToolsCall)
        {
            if (DeclaresExtension(request) && request.Params is JsonObject call
                && call["name"] is JsonValue name && name.TryGetValue<string>(out var tool) && Supported.Contains(tool))
            {
                await StartAsync(next, context, request, call, registry, TaskForm.Extension, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await next(context, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        object answer;
        if (request.Method is "tasks/result" or "tasks/list")
        {
            answer = Error(McpErrorCode.MethodNotFound,
                $"{request.Method} is not part of the tasks extension of protocol 2026-07-28: tasks/get returns a task's result.");
        }
        else if (!DeclaresExtension(request))
        {
            answer = MissingExtension(request.Method);
        }
        else if (Find(context, request, registry, out var problem, TaskForm.Extension) is not { } task)
        {
            answer = problem!;
        }
        else
        {
            switch (request.Method)
            {
                case "tasks/get":
                    answer = Complete(task.ToExtensionJson(withOutcome: true));
                    break;
                case "tasks/cancel":
                    // Cooperative and never an error for a known task: an ended task keeps its status.
                    if (task.Cancel(registry.Time.GetUtcNow()))
                    {
                        await NotifyExtensionAsync(registry, task).ConfigureAwait(false);
                    }

                    answer = Complete([]);
                    break;
                default:
                    // tasks/update: no tool asks for input, so its answers are acknowledged and ignored.
                    answer = Complete([]);
                    break;
            }
        }

        await AnswerAsync(context, request, answer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>-32021: the request needs the tasks extension and does not declare it.</summary>
    private static JsonRpcErrorDetail MissingExtension(string method) => new()
    {
        Code = MissingCapability,
        Message = $"{method} needs the {Extension} extension, declared in this request's _meta.",
        Data = new JsonObject { ["requiredCapabilities"] = new JsonObject { ["extensions"] = new JsonObject { [Extension] = new JsonObject() } } },
    };

    /// <summary>
    /// Completes the SDK's acknowledgement of a listen that asked for tasks with the ids of this session's extension
    /// tasks it named (spec 004, AC-98). Returns the subscription and those ids.
    /// </summary>
    private static (TaskRegistry.Subscription Subscription, List<string> Followed)? Acknowledge(MessageContext context, TaskRegistry registry, JsonObject acknowledged)
    {
        if (acknowledged["_meta"] is not JsonObject meta || meta[SubscriptionIdMeta] is not { } id
            || registry.FindSubscription(TaskRegistry.ConnectionOf(context), id.ToJsonString()) is not { } subscription)
        {
            return null;
        }

        List<string> known = [.. subscription.Requested.Distinct(StringComparer.Ordinal).Where(taskId => registry.Find(subscription.Session, taskId, out _, TaskForm.Extension) is not null)];
        var notifications = acknowledged["notifications"] as JsonObject ?? [];
        notifications["taskIds"] = new JsonArray([.. known.Select(taskId => (JsonNode)taskId)]);
        acknowledged["notifications"] = notifications;
        return (subscription, known);
    }

    /// <summary>
    /// <c>notifications/tasks</c> to every listen that follows the task: the task as <c>tasks/get</c> returns it, with
    /// the listen's <c>subscriptionId</c>.
    /// </summary>
    private static async Task NotifyExtensionAsync(TaskRegistry registry, FarolTask task, TaskRegistry.Subscription? only = null)
    {
        foreach (var subscription in only is null ? registry.SubscriptionsOf(task) : [only])
        {
            // A cancelled task may still be undoing its writes: its last state comes when its call has returned. Read
            // before the state is, so that the listen never ends on a state older than the last.
            var ended = task.IsTerminal && task.Finished.IsCompleted;
            var notification = task.ToExtensionJson(withOutcome: true);
            notification["_meta"] = new JsonObject { [SubscriptionIdMeta] = subscription.Id.DeepClone() };
            try
            {
                // Through the listen's request, not the task's: over HTTP, the request that made the task has been answered.
                await subscription.Server.SendMessageAsync(new JsonRpcNotification { Method = TasksNotification, Params = notification }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                // Notifications are optional; a client gone meanwhile still has tasks/get.
            }

            if (ended)
            {
                subscription.Notified(task.Id);
            }
        }
    }

    private static async Task NotifyExtensionWhenEndedAsync(TaskRegistry registry, FarolTask task)
    {
        await task.Finished.ConfigureAwait(false);
        await NotifyExtensionAsync(registry, task).ConfigureAwait(false);
    }

    /// <summary>A result the filter sends itself: the SDK adds <c>resultType</c> only to its own (spec 004 log).</summary>
    private static JsonObject Complete(JsonObject result)
    {
        result["resultType"] = "complete";
        return result;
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
        // The cursor is the creation order of the last task listed: a task created between pages, which goes first,
        // does not push one already listed onto the next page.
        var after = long.MaxValue;
        if (request.Params is JsonObject p && p["cursor"] is JsonValue c && c.TryGetValue<string>(out var cursor)
            && !(long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after) && after > 0))
        {
            return Error(McpErrorCode.InvalidParams, $"Unknown cursor '{cursor}'; pass the nextCursor of the previous page.");
        }

        var remaining = registry.List(TaskRegistry.SessionOf(context.Server)).Where(t => t.Sequence < after).ToList();
        var listed = remaining.Take(PageSize).ToList();
        var page = new JsonObject { ["tasks"] = new JsonArray([.. listed.Select(t => (JsonNode)t.ToJson())]) };
        if (remaining.Count > PageSize)
        {
            page["nextCursor"] = listed[^1].Sequence.ToString(CultureInfo.InvariantCulture);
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

    private static FarolTask? Find(MessageContext context, JsonRpcRequest request, TaskRegistry registry, out JsonRpcErrorDetail? problem, TaskForm form = TaskForm.Classic)
    {
        var id = request.Params is JsonObject p && p["taskId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (id is null)
        {
            problem = Error(McpErrorCode.InvalidParams, $"{request.Method} needs 'taskId'.");
            return null;
        }

        var task = registry.Find(TaskRegistry.SessionOf(context.Server), id, out var expired, form);
        problem = task is not null ? null : Error(McpErrorCode.InvalidParams, expired
            ? $"Task '{id}' expired: an ended task is kept for its ttl. Run the call again."
            : form == TaskForm.Classic
                ? $"Unknown task '{id}'. tasks/list gives this session's tasks."
                : $"Unknown task '{id}': not a task this session created under the tasks extension.");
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
