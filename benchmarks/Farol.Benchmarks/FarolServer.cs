using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Farol.Benchmarks;

/// <summary>
/// The Farol host as its own process, driven over stdio exactly as an MCP client drives it. Starting the process here,
/// rather than through the SDK's stdio transport, keeps a handle on it for memory readings.
/// </summary>
internal sealed class FarolServer : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task _stderr;

    private readonly Stopwatch _clock;

    private FarolServer(Process process, Task stderr, McpClient client, TimeSpan toolsListed, int toolCount, Stopwatch clock)
    {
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
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root,
        };
        // TaskAfterSeconds 0: every call of the task tools that declares the extension becomes a task, so a status task,
        // which ends at once, is still a task to measure (spec 004, AC-96).
        foreach (var argument in new[] { hostAssembly, "--root", root, "--workspace", workspace, "--Farol:TaskAfterSeconds", "0" })
        {
            start.ArgumentList.Add(argument);
        }

        var clock = Stopwatch.StartNew();
        var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
        var stderr = CopyToFileAsync(process.StandardError, logPath);
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(process.StandardInput.BaseStream, process.StandardOutput.BaseStream),
            cancellationToken: cancellationToken);
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        return new FarolServer(process, stderr, client, clock.Elapsed, tools.Count, clock);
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
    /// A tools/call under the tasks extension of protocol 2026-07-28 (spec 004), sent by the SDK's own tasks client
    /// (ModelContextProtocol.Extensions.Tasks): the request declares the extension and the server decides; with
    /// TaskAfterSeconds 0 it answers a <c>CreateTaskResult</c>. The task's id, or the text of the answer that is not one.
    /// </summary>
    public async Task<TaskAnswer> CallTaskAsync(string tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var call = new CallToolRequestParams
        {
            Name = tool,
            Arguments = arguments.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)),
        };
        var clock = Stopwatch.StartNew();
        var answer = await Client.CallToolAsTaskAsync(call, cancellationToken);
        clock.Stop();
        if (answer.TaskCreated is { } created)
        {
            return new TaskAnswer(clock.Elapsed, created.TaskId, "");
        }

        var text = string.Join('\n', (answer.Result?.Content ?? []).OfType<TextContentBlock>().Select(t => t.Text));
        return new TaskAnswer(clock.Elapsed, null, text);
    }

    /// <summary>tasks/get through the SDK's tasks client, which declares the extension on the request.</summary>
    public async Task<(McpTaskStatus Status, TimeSpan Elapsed)> GetTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var task = await Client.GetTaskAsync(taskId, cancellationToken);
        return (task.Status, clock.Elapsed);
    }

    /// <summary>tasks/cancel through the SDK's tasks client.</summary>
    public async Task CancelTaskAsync(string taskId, CancellationToken cancellationToken) =>
        await Client.CancelTaskAsync(taskId, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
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
