using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Http;

/// <summary>The Farol host as a user starts it with <c>--http --http-port 0</c>, keeping its files in a directory of the test's own.</summary>
internal sealed class FarolHttpServer : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _log;

    private FarolHttpServer(Process process, StringBuilder log, string directory, Uri url)
    {
        _process = process;
        _log = log;
        Directory = directory;
        Url = url;
    }

    public string Directory { get; }

    public Uri Url { get; }

    public int ProcessId => _process.Id;

    public string Token => File.ReadAllText(Path.Combine(Directory, "token"));

    public string UrlFile => Path.Combine(Directory, $"{Url.Port}.url");

    /// <summary>Everything it wrote to stdout and stderr so far.</summary>
    public string Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToString();
            }
        }
    }

    public static async Task<FarolHttpServer> StartAsync(string root, string directory, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? environment = null, params string[] arguments)
    {
        var (process, log) = Start(["--http", "--http-port", "0", "--Farol:HttpDirectory", directory, "--root", root, "--autoload", "false", .. arguments], environment);
        try
        {
            var file = await Eventually.MatchesAsync(
                () => Task.FromResult(process.HasExited || !System.IO.Directory.Exists(directory) ? null : UrlFileOf(directory, process.Id)),
                found => found is not null || process.HasExited,
                cancellationToken,
                60_000);
            Assert.True(file is not null, $"Farol did not serve over HTTP: {log}");
            return new FarolHttpServer(process, log, directory, new Uri(File.ReadAllLines(file!)[0]));
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    /// <summary>Starts Farol where it must refuse to: its exit code and what it said.</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken, params string[] arguments)
    {
        var (process, log) = Start(arguments, environment);
        using (process)
        {
            try
            {
                await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }
            catch
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            lock (log)
            {
                return (process.ExitCode, log.ToString());
            }
        }
    }

    public HttpClient Client(string? token = null)
    {
        // Without draining, a stream the test drops closes its connection at once.
        var client = new HttpClient(new SocketsHttpHandler { ResponseDrainTimeout = TimeSpan.Zero }) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", token ?? Token);
        return client;
    }

    /// <summary>Asks it to stop as a terminal does (Ctrl+Break, SIGTERM); false where the test has no console to do it from.</summary>
    public async Task<bool> StopAsync(CancellationToken cancellationToken)
    {
        if (!Signals.Stop(_process.Id))
        {
            return false;
        }

        await _process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        return true;
    }

    public void Kill()
    {
        _process.Kill(entireProcessTree: true);
        _process.WaitForExit();
    }

    public ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            Kill();
        }

        _process.Dispose();
        return default;
    }

    private static string? UrlFileOf(string directory, int processId)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.url"))
        {
            try
            {
                if (File.ReadAllLines(file) is [_, var id] && id == processId.ToString(CultureInfo.InvariantCulture))
                {
                    return file;
                }
            }
            catch (IOException)
            {
                // Being written.
            }
        }

        return null;
    }

    private static (Process Process, StringBuilder Log) Start(IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (OperatingSystem.IsWindows())
        {
            start.CreateNewProcessGroup = true; // So that its Ctrl+Break does not reach the tests.
        }

        start.ArgumentList.Add(StdioEndToEndTests.HostAssemblyPath());
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, _) in ServerEnvironment.WithoutUsageLog())
        {
            start.Environment.Remove(name);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        var log = new StringBuilder();
        var process = new Process { StartInfo = start };
        void Keep(object _, DataReceivedEventArgs e)
        {
            lock (log)
            {
                log.AppendLine(e.Data);
            }
        }

        process.OutputDataReceived += Keep;
        process.ErrorDataReceived += Keep;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return (process, log);
    }
}

internal static partial class Signals
{
    private const uint CtrlBreak = 1;
    private const int Sigterm = 15;

    public static bool Stop(int processId) => OperatingSystem.IsWindows() ? GenerateConsoleCtrlEvent(CtrlBreak, (uint)processId) : Kill(processId, Sigterm) == 0;

    [System.Runtime.InteropServices.LibraryImport("kernel32", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroup);

    [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "kill")]
    private static partial int Kill(int processId, int signal);
}

/// <summary>
/// A bare MCP client over Streamable HTTP, in either protocol: one POST per request, whose stream it reads message by
/// message. The SDK's client has no task types.
/// </summary>
internal sealed class RawHttpMcpClient(FarolHttpServer server, bool modern, string? token = null) : IDisposable
{
    private readonly HttpClient _http = server.Client(token);
    private string? _session;
    private int _nextId;

    public string? Session => _session;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        using var opened = await OpenAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "raw-http-client", ["version"] = "1.0" },
        }, cancellationToken);
        await opened.AnswerAsync(cancellationToken);
        _session = opened.Response.Headers.GetValues("Mcp-Session-Id").Single();
        using var notified = await _http.SendAsync(Request(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, "notifications/initialized", null), cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, notified.StatusCode);
    }

    /// <summary>Sends a request and leaves its stream open for the caller to read.</summary>
    public async Task<RawStream> OpenAsync(string method, JsonObject? parameters, CancellationToken cancellationToken, bool declaresTasks = true, string? id = null)
    {
        parameters = parameters?.DeepClone().AsObject() ?? [];
        if (modern)
        {
            var capabilities = new JsonObject();
            if (declaresTasks)
            {
                capabilities["extensions"] = new JsonObject { [Tasks.RawMcpClient.TasksExtension] = new JsonObject() };
            }

            parameters["_meta"] = new JsonObject
            {
                [Tasks.RawMcpClient.ProtocolVersionKey] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "raw-http-client", ["version"] = "1.0" },
                ["io.modelcontextprotocol/clientCapabilities"] = capabilities,
            };
        }

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id ?? $"r{Interlocked.Increment(ref _nextId)}",
            ["method"] = method,
            ["params"] = parameters,
        };
        var response = await _http.SendAsync(Request(message, method, (string?)parameters["name"] ?? (string?)parameters["taskId"]), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return new RawStream(response, await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    public async Task<JsonObject> RequestAsync(string method, JsonObject? parameters, CancellationToken cancellationToken, bool declaresTasks = true)
    {
        using var opened = await OpenAsync(method, parameters, cancellationToken, declaresTasks);
        return await opened.AnswerAsync(cancellationToken);
    }

    public async Task<JsonObject> ResultAsync(string method, JsonObject? parameters, CancellationToken cancellationToken, bool declaresTasks = true)
    {
        var answer = await RequestAsync(method, parameters, cancellationToken, declaresTasks);
        return answer["result"] as JsonObject ?? throw new InvalidOperationException($"{method} answered {answer.ToJsonString()}");
    }

    /// <summary>The session's own stream, where a 2025-11-25 server sends what belongs to no request.</summary>
    public async Task<RawStream> ListenAsync(CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, server.Url);
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("Mcp-Session-Id", _session);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new RawStream(response, await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    public async Task EndSessionAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, server.Url);
        request.Headers.Add("Mcp-Session-Id", _session);
        using var response = await _http.SendAsync(request, cancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}");
    }

    public void Dispose() => _http.Dispose();

    private HttpRequestMessage Request(JsonObject message, string method, string? name)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, server.Url) { Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (_session is not null)
        {
            request.Headers.Add("Mcp-Session-Id", _session);
        }

        if (modern)
        {
            request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
            request.Headers.Add("Mcp-Method", method);
            if (name is not null)
            {
                request.Headers.Add("Mcp-Name", name);
            }
        }

        return request;
    }
}

/// <summary>A response's messages, as they arrive.</summary>
internal sealed class RawStream(HttpResponseMessage response, Stream body) : IDisposable
{
    private readonly StreamReader _reader = new(body, Encoding.UTF8);

    public HttpResponseMessage Response => response;

    /// <summary>Every message read so far.</summary>
    public List<JsonObject> Messages { get; } = [];

    /// <summary>The next message, or null when the server closed the stream.</summary>
    public async Task<JsonObject?> NextAsync(CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            var text = await _reader.ReadToEndAsync(cancellationToken);
            return text.Length == 0 ? null : Keep(text);
        }

        while (await _reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith("data: {", StringComparison.Ordinal))
            {
                return Keep(line["data: ".Length..]);
            }
        }

        return null;
    }

    /// <summary>Reads up to the answer: the first message that is not a notification.</summary>
    public async Task<JsonObject> AnswerAsync(CancellationToken cancellationToken)
    {
        while (await NextAsync(cancellationToken) is { } message)
        {
            if (message["method"] is null)
            {
                return message;
            }
        }

        throw new InvalidOperationException($"The stream closed without an answer ({(int)response.StatusCode}).");
    }

    public void Dispose()
    {
        _reader.Dispose();
        response.Dispose();
    }

    private JsonObject Keep(string json)
    {
        var message = (JsonObject)JsonNode.Parse(json)!;
        Messages.Add(message);
        return message;
    }
}
