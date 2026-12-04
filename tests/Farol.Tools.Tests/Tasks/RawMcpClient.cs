using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using Farol.Engine;
using Farol.Testing;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>
/// A bare JSON-RPC client for the Farol server, over in-memory pipes or the real host's stdio. The SDK's client has no task types and drops the
/// fields it does not know (<c>capabilities.tasks</c>, <c>execution</c>), so task tests speak the protocol directly.
/// </summary>
public sealed class RawMcpClient : IAsyncDisposable
{
    private readonly Func<Task> _stopServer;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reading;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private int _nextId;
    private bool _modern;

    /// <summary>Whether the next requests speak protocol 2026-07-28; switching it mixes both forms in one session.</summary>
    public bool Modern { get => _modern; set => _modern = value; }

    private RawMcpClient(Func<Task> stopServer, Stream toServer, Stream fromServer)
    {
        _stopServer = stopServer;
        _writer = new StreamWriter(toServer, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _reader = new StreamReader(fromServer, Encoding.UTF8);
        _reading = Task.Run(ReadAsync);
    }

    /// <summary>Every notification the server sent, in order.</summary>
    public ConcurrentQueue<JsonObject> Notifications { get; } = new();

    /// <summary>
    /// In protocol 2026-07-28 mode, whether requests declare the tasks extension (<c>io.modelcontextprotocol/tasks</c>)
    /// in their client capabilities.
    /// </summary>
    public bool DeclaresTasks { get; set; } = true;

    /// <summary>In protocol 2026-07-28 mode, whether <c>tools/call</c> declares the extension too (Claude Code 2.1.312 does not).</summary>
    public bool DeclaresTasksOnCalls { get; set; } = true;

    /// <summary>The <c>initialize</c> result, or in protocol 2026-07-28 mode the <c>server/discover</c> result.</summary>
    public JsonObject Initialized { get; private set; } = [];

    /// <summary>
    /// A client over in-memory pipes. With <paramref name="modern"/>, it speaks protocol 2026-07-28: no
    /// <c>initialize</c>, a <c>server/discover</c> instead, and the protocol version, client info and capabilities in
    /// every request's <c>_meta</c>.
    /// </summary>
    public static async Task<RawMcpClient> StartAsync(string rootDirectory, CancellationToken cancellationToken, Action<FarolEngineOptions>? configure = null, bool modern = false)
    {
        Pipe clientToServer = new(), serverToClient = new();
        var host = await McpHarness.StartServerAsync(rootDirectory, clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), cancellationToken, configure);
        var client = new RawMcpClient(
            async () =>
            {
                await host.StopAsync();
                host.Dispose();
            },
            clientToServer.Writer.AsStream(),
            serverToClient.Reader.AsStream());
        client._modern = modern;
        await client.InitializeAsync(cancellationToken);
        return client;
    }

    /// <summary>The Farol host as a client launches it: <c>dotnet Farol.Host.dll</c> with <paramref name="arguments"/>, over stdio.</summary>
    public static async Task<RawMcpClient> StartProcessAsync(IEnumerable<string> arguments, CancellationToken cancellationToken, bool modern = false)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(StdioEndToEndTests.HostAssemblyPath());
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, _) in ServerEnvironment.WithoutUsageLog())
        {
            start.Environment.Remove(name);
        }

        var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var client = new RawMcpClient(
            async () =>
            {
                // Disposing the writer closed stdin: the host ends.
                if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync();
                process.Dispose();
            },
            process.StandardInput.BaseStream,
            process.StandardOutput.BaseStream);
        client._modern = modern;
        await client.InitializeAsync(cancellationToken);
        return client;
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_modern)
        {
            Initialized = await ResultAsync("server/discover", null, cancellationToken);
            return;
        }

        var client = this;
        var initialize = await client.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "raw-test-client", ["version"] = "1.0" },
        }, cancellationToken);
        client.Initialized = (JsonObject)initialize["result"]!;
        await client.NotifyAsync("notifications/initialized", null, cancellationToken);
    }

    /// <summary>Sends a request and returns the whole response message (<c>result</c> or <c>error</c>).</summary>
    public Task<JsonObject> RequestAsync(string method, JsonObject? parameters, CancellationToken cancellationToken) =>
        Send(method, parameters, cancellationToken).Response;

    /// <summary>Sends a request and gives its id at once, for a <c>notifications/cancelled</c> naming it.</summary>
    public (string Id, Task<JsonObject> Response) Send(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var id = $"r{Interlocked.Increment(ref _nextId)}";
        return (id, SendAsync(id, method, parameters, cancellationToken));
    }

    private async Task<JsonObject> SendAsync(string id, string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = response;
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (_modern)
        {
            parameters = parameters?.DeepClone().AsObject() ?? [];
            var meta = parameters["_meta"] as JsonObject ?? [];
            meta[ProtocolVersionKey] = "2026-07-28";
            meta["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "raw-test-client", ["version"] = "1.0" };
            var capabilities = new JsonObject();
            if (DeclaresTasks && (method != "tools/call" || DeclaresTasksOnCalls))
            {
                capabilities["extensions"] = new JsonObject { [TasksExtension] = new JsonObject() };
            }

            meta["io.modelcontextprotocol/clientCapabilities"] = capabilities;
            parameters["_meta"] = meta;
        }

        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        await WriteAsync(message, cancellationToken);
        return await response.Task.WaitAsync(cancellationToken);
    }

    public const string ProtocolVersionKey = "io.modelcontextprotocol/protocolVersion";

    public const string TasksExtension = "io.modelcontextprotocol/tasks";

    /// <summary>Sends a request and returns its result, failing on an error.</summary>
    public async Task<JsonObject> ResultAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var response = await RequestAsync(method, parameters, cancellationToken);
        Assert.True(response["result"] is JsonObject, $"{method} answered {response.ToJsonString()}");
        return (JsonObject)response["result"]!;
    }

    public Task NotifyAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        return WriteAsync(message, cancellationToken);
    }

    /// <summary>A <c>tools/call</c>'s params, with <c>task</c> when <paramref name="task"/> is given.</summary>
    public static JsonObject Call(string tool, JsonObject? arguments = null, JsonObject? task = null)
    {
        var call = new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? [] };
        if (task is not null)
        {
            call["task"] = task;
        }

        return call;
    }

    /// <summary>Polls <c>tasks/get</c> until the task leaves <c>working</c>.</summary>
    public async Task<JsonObject> WaitForEndAsync(string taskId, CancellationToken cancellationToken)
    {
        while (true)
        {
            var task = await ResultAsync("tasks/get", new JsonObject { ["taskId"] = taskId }, cancellationToken);
            if ((string?)task["status"] != "working")
            {
                return task;
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _writer.Dispose();
        await _stopServer();
        try
        {
            await _reading;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task WriteAsync(JsonObject message, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken);
        try
        {
            await _writer.WriteLineAsync(message.ToJsonString().AsMemory(), cancellationToken);
        }
        finally
        {
            _writing.Release();
        }
    }

    private async Task ReadAsync()
    {
        while (await _reader.ReadLineAsync(_stop.Token) is { } line)
        {
            if (JsonNode.Parse(line) is not JsonObject message)
            {
                continue;
            }

            if (message["id"] is JsonValue id && message["method"] is null && _pending.TryRemove(id.ToString(), out var response))
            {
                response.TrySetResult(message);
            }
            else if (message["id"] is null)
            {
                Notifications.Enqueue(message);
            }
        }
    }
}
