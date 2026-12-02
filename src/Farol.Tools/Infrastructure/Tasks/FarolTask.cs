using System.Globalization;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>
/// One MCP task: a <c>tools/call</c> the client asked to run as a task (spec 003). The call runs under a request id of
/// its own, <see cref="RunId"/>, whose response the outgoing filter keeps here instead of sending.
/// </summary>
internal sealed class FarolTask
{
    public const string Working = "working";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    private readonly object _gate = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _lastNotified = DateTimeOffset.MinValue;
    private JsonNode? _result;
    private JsonRpcErrorDetail? _error;

    public FarolTask(string id, string session, string tool, TimeSpan ttl, TimeSpan pollInterval, DateTimeOffset now, McpServer server, JsonNode? clientProgressToken)
    {
        Id = id;
        Session = session;
        Tool = tool;
        Ttl = ttl;
        PollInterval = pollInterval;
        CreatedAt = LastUpdatedAt = now;
        Server = server;
        ClientProgressToken = clientProgressToken;
        RunId = new RequestId(RunPrefix + id);
    }

    public const string RunPrefix = "farol-task-";

    private static long s_created;

    /// <summary>Creation order: timestamps of tasks created together can be equal.</summary>
    public long Sequence { get; } = Interlocked.Increment(ref s_created);

    public string Id { get; }

    /// <summary>The session that created the task; no other session can see it.</summary>
    public string Session { get; }

    public string Tool { get; }

    /// <summary>The request id the call runs under, and the progress token it reports with.</summary>
    public RequestId RunId { get; }

    public TimeSpan Ttl { get; }

    public TimeSpan PollInterval { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset LastUpdatedAt { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    public string Status { get; private set; } = Working;

    public string? StatusMessage { get; private set; }

    /// <summary>The session the task was created on, for its status notifications.</summary>
    public McpServer Server { get; }

    /// <summary>The progress token of the client's own call, if it sent one: progress goes on to it.</summary>
    public JsonNode? ClientProgressToken { get; }

    /// <summary>Whether the call passed its checks and the client was told about the task.</summary>
    public bool Visible { get; set; }

    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Completes when the call has returned, after a cancel too.</summary>
    public Task Finished => _finished.Task;

    public bool IsTerminal
    {
        get
        {
            lock (_gate)
            {
                return Status != Working;
            }
        }
    }

    /// <summary>Records a progress message; true when a status notification is due (at most one per second).</summary>
    public bool Progress(string? message, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (Status != Working || message is null)
            {
                return false;
            }

            StatusMessage = message;
            LastUpdatedAt = now;
            if (now - _lastNotified < TimeSpan.FromSeconds(1))
            {
                return false;
            }

            _lastNotified = now;
            return true;
        }
    }

    /// <summary>The call's response: the task completes, or fails when the result is an error.</summary>
    public void Respond(JsonNode? result, DateTimeOffset now)
    {
        lock (_gate)
        {
            _result = result;
            if (Status == Working)
            {
                var isError = result is JsonObject o && o["isError"] is JsonValue v && v.TryGetValue<bool>(out var e) && e;
                End(isError ? Failed : Completed, null, now);
            }
        }
    }

    /// <summary>
    /// The result a tool made after the task was cancelled. The task stays <c>cancelled</c>, as a terminal status must
    /// (MCP 2025-11-25); when the tool could not undo its work, the status message and the result say so (spec 003 log).
    /// </summary>
    public void RespondAfterCancel(JsonNode? result, bool failed, DateTimeOffset now)
    {
        lock (_gate)
        {
            _result = result;
            if (failed)
            {
                StatusMessage = "Cancelled, but the cancel could not undo everything; tasks/result says what is left.";
                LastUpdatedAt = now;
            }
        }
    }

    /// <summary>The call ended with a JSON-RPC error, or without an answer.</summary>
    public void Fail(JsonRpcErrorDetail error, DateTimeOffset now)
    {
        lock (_gate)
        {
            _error ??= error;
            if (Status == Working)
            {
                End(Failed, error.Message, now);
            }
        }
    }

    /// <summary>Cancels a working task: it is <c>cancelled</c> at once and its call is told to stop.</summary>
    public bool Cancel(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (Status != Working)
            {
                return false;
            }

            End(Cancelled, "Cancelled by the client.", now);
        }

        Cancellation.Cancel();
        return true;
    }

    /// <summary>The call returned: <see cref="Finished"/> completes. A call that never answered fails the task.</summary>
    public void MarkFinished(DateTimeOffset now)
    {
        Fail(new JsonRpcErrorDetail { Code = (int)ModelContextProtocol.McpErrorCode.InternalError, Message = "The call ended without a result." }, now);
        _finished.TrySetResult();
    }

    /// <summary>What <c>tasks/result</c> returns: the call's result, or its error.</summary>
    public (JsonNode? Result, JsonRpcErrorDetail? Error) Outcome()
    {
        lock (_gate)
        {
            if (_result is not null)
            {
                return (_result.DeepClone(), null);
            }

            if (Status == Cancelled)
            {
                return (new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"The {Tool} task was cancelled." }),
                    ["isError"] = true,
                }, null);
            }

            return (null, _error);
        }
    }

    /// <summary>The task as <c>tasks/get</c>, <c>tasks/list</c> and status notifications write it.</summary>
    public JsonObject ToJson()
    {
        lock (_gate)
        {
            var json = new JsonObject
            {
                ["taskId"] = Id,
                ["status"] = Status,
            };
            if (StatusMessage is not null)
            {
                json["statusMessage"] = StatusMessage;
            }

            json["createdAt"] = Timestamp(CreatedAt);
            json["lastUpdatedAt"] = Timestamp(LastUpdatedAt);
            json["ttl"] = (long)Ttl.TotalMilliseconds;
            json["pollInterval"] = (long)PollInterval.TotalMilliseconds;
            return json;
        }
    }

    private void End(string status, string? message, DateTimeOffset now)
    {
        Status = status;
        StatusMessage = message ?? StatusMessage;
        LastUpdatedAt = now;
        EndedAt = now;
    }

    private static string Timestamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
