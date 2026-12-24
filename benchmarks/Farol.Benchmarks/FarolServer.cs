using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Farol.Benchmarks;

/// <summary>
/// The Farol host as its own process, driven over stdio, or HTTP, exactly as an MCP client drives it. Starting the process here,
/// rather than through the SDK's stdio transport, keeps a handle on it for memory readings.
/// </summary>
internal sealed class FarolServer : IAsyncDisposable
{
    /// <summary>The tasks extension of protocol 2026-07-28 (spec 004), which the SDK's client speaks with Farol.</summary>
    private const string TasksExtension = "io.modelcontextprotocol/tasks";

    /// <summary>The threshold the benchmark server runs with: Farol's default.</summary>
    public const double TaskAfterSeconds = 2;

    private const string ClientCapabilitiesMeta = "io.modelcontextprotocol/clientCapabilities";

    private readonly Process _process;
    private readonly Task _stderr;

    private readonly Stopwatch _clock;

    private readonly bool _overHttp;

    private FarolServer(Process process, Task stderr, McpClient client, TimeSpan toolsListed, int toolCount, Stopwatch clock, bool overHttp = false)
    {
        _overHttp = overHttp;
        _clock = clock;
        _process = process;
        _stderr = stderr;
        Client = client;
        ToolsListed = toolsListed;
        ToolCount = toolCount;
    }

    public McpClient Client { get; }

    /// <summary>Process start to the tools/list answer: what a client waits before it can show Farol's tools.</summary>
    public TimeSpan ToolsListed { get; }

    public int ToolCount { get; }

    /// <summary>Since the process was started.</summary>
    public TimeSpan SinceStart => _clock.Elapsed;

    /// <summary>The largest working set the server process has had so far, in bytes.</summary>
    public long PeakWorkingSet
    {
        get
        {
            _process.Refresh();
            return _process.PeakWorkingSet64;
        }
    }

    public static async Task<FarolServer> StartAsync(string hostAssembly, string root, string workspace, string logPath, CancellationToken cancellationToken)
    {
        var start = Command(hostAssembly, root, workspace);
        var clock = Stopwatch.StartNew();
        var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
        var stderr = CopyToFileAsync(process.StandardError, logPath);
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(process.StandardInput.BaseStream, process.StandardOutput.BaseStream),
            cancellationToken: cancellationToken);
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        return new FarolServer(process, stderr, client, clock.Elapsed, tools.Count, clock);
    }

    /// <summary>The same server over HTTP (spec 006), on a free port and with its token and URL files next to the log.</summary>
    public static async Task<FarolServer> StartHttpAsync(string hostAssembly, string root, string workspace, string logPath, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(Path.GetDirectoryName(logPath)!, "http");
        var start = Command(hostAssembly, root, workspace, "--http", "--http-port", "0", "--Farol:HttpDirectory", directory);
        var clock = Stopwatch.StartNew();
        var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
        var stderr = CopyToFileAsync(process.StandardError, logPath);
        _ = process.StandardOutput.ReadToEndAsync(cancellationToken);
        try
        {
            string? url = null;
            while (url is null)
            {
                if (process.HasExited || clock.Elapsed > TimeSpan.FromMinutes(1))
                {
                    throw new InvalidOperationException($"Farol does not serve over HTTP: see {logPath}.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
                url = Directory.Exists(directory)
                    ? Directory.EnumerateFiles(directory, "*.url").Select(File.ReadAllLines).FirstOrDefault(l => l.Length == 2 && l[1] == $"{process.Id}")?[0]
                    : null;
            }

            var client = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(url),
                    AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {await File.ReadAllTextAsync(Path.Combine(directory, "token"), cancellationToken)}" },
                }),
                new McpClientOptions { ProtocolVersion = Environment.GetEnvironmentVariable("SPIKE_CLASSIC") is null ? null : "2025-11-25" },
                cancellationToken: cancellationToken);
            var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
            return new FarolServer(process, stderr, client, clock.Elapsed, tools.Count, clock, overHttp: true);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static ProcessStartInfo Command(string hostAssembly, string root, string workspace, params string[] more)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root,
        };
        // The default threshold, stated: a build outlasts it and becomes a task; a status call ends before it and
        // answers as without the extension (spec 004).
        foreach (var argument in (string[])[hostAssembly, "--root", root, "--workspace", workspace, "--Farol:TaskAfterSeconds", TaskAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), .. more])
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    public async Task<ToolAnswer> CallAsync(string tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var result = await Client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken);
        clock.Stop();
        var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        return new ToolAnswer(clock.Elapsed, text, result.IsError is true);
    }

    /// <summary>
    /// A tools/call under the tasks extension of protocol 2026-07-28 (spec 004): the request declares the extension and
    /// the server decides, answering a <c>CreateTaskResult</c> for a call that outlasts <see cref="TaskAfterSeconds"/>.
    /// The task's id, or the text of the answer that is not one. Without <paramref name="declareExtension"/>, the same
    /// call as a client without the extension sends it.
    /// </summary>
    public async Task<TaskAnswer> CallTaskAsync(string tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken, bool declareExtension = true)
    {
        var parameters = new JsonObject
        {
            ["name"] = tool,
            ["arguments"] = JsonSerializer.SerializeToNode(arguments),
        };
        var (result, elapsed) = await RequestAsync("tools/call", parameters, cancellationToken, declareExtension);
        var text = result?["content"] is JsonArray content
            ? string.Join('\n', content.OfType<JsonObject>().Select(c => (string?)c["text"]))
            : result?.ToJsonString() ?? "";
        var taskId = (string?)result?["resultType"] == "task" ? (string?)result?["taskId"] : null;
        return new TaskAnswer(elapsed, taskId, text);
    }

    /// <summary>
    /// A raw request that declares the tasks extension, for the task methods the client library does not call itself:
    /// under 2026-07-28 a request counts only if it declares the extension itself. The SDK adds the protocol version and
    /// client info to <c>_meta</c> and merges these capabilities into its own.
    /// </summary>
    public async Task<(JsonNode? Result, TimeSpan Elapsed)> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken, bool declareExtension = true)
    {
        if (declareExtension)
        {
            if (parameters["_meta"] is not JsonObject meta)
            {
                meta = [];
                parameters["_meta"] = meta;
            }

            meta[ClientCapabilitiesMeta] = new JsonObject
            {
                ["extensions"] = new JsonObject { [TasksExtension] = new JsonObject() },
            };
        }

        var clock = Stopwatch.StartNew();
        var response = await Client.SendRequestAsync(new JsonRpcRequest { Method = method, Params = parameters }, cancellationToken);
        return (response.Result, clock.Elapsed);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        if (_overHttp)
        {
            // It stays up when its clients leave.
            _process.Kill(entireProcessTree: true);
        }

        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try
            {
                await _process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _process.Kill(entireProcessTree: true);
            }
        }

        await _stderr;
        _process.Dispose();
    }

    private static async Task CopyToFileAsync(StreamReader reader, string path)
    {
        await using var log = new StreamWriter(path);
        while (await reader.ReadLineAsync() is { } line)
        {
            await log.WriteLineAsync(line);
        }
    }
}

internal sealed record ToolAnswer(TimeSpan Elapsed, string Text, bool IsError);

internal sealed record TaskAnswer(TimeSpan Elapsed, string? TaskId, string Text);
