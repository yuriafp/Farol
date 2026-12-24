using System.Collections.Concurrent;
using System.IO.Pipelines;
using Farol.Core;
using Farol.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Farol.Tools.Tests;

/// <summary>
/// The real Farol tool set behind an in-memory MCP transport: tests go through the protocol
/// (schemas, argument binding, error mapping) exactly as a client would.
/// </summary>
public sealed class McpHarness : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly ServerErrors _errors;

    private McpHarness(IHost host, McpClient client)
    {
        _host = host;
        _errors = host.Services.GetServices<ILoggerProvider>().OfType<ServerErrors>().Single();
        Client = client;
    }

    public McpClient Client { get; }

    public static async Task<McpHarness> StartAsync(string rootDirectory, CancellationToken cancellationToken, Action<FarolEngineOptions>? configure = null)
    {
        Pipe clientToServer = new(), serverToClient = new();
        var host = await StartServerAsync(rootDirectory, clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), cancellationToken, configure);

        var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
            cancellationToken: cancellationToken);

        return new McpHarness(host, client);
    }

    /// <summary>The Farol server, as the host builds it, reading <paramref name="input"/> and writing <paramref name="output"/>.</summary>
    internal static async Task<IHost> StartServerAsync(string rootDirectory, Stream input, Stream output, CancellationToken cancellationToken, Action<FarolEngineOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.Services.AddSingleton<ILoggerProvider, ServerErrors>();
        builder.Services.AddSingleton(CallerContext.LocalProcess);
        builder.Services.AddFarolEngine(o =>
        {
            o.RootDirectory = rootDirectory;
            o.AutoLoad = false;
            o.Index = false; // tests that need an index turn it on, in a folder of their own
            configure?.Invoke(o);
        });
        builder.Services
            .AddMcpServer()
            .WithStreamServerTransport(input, output)
            .WithFarolTools()
            .WithPromptsFromAssembly(ToolsAssembly.Assembly)
            .WithResourcesFromAssembly(ToolsAssembly.Assembly);

        var host = builder.Build();
        await host.StartAsync(cancellationToken);
        return host;
    }

    public async Task<(bool IsError, string Text)> CallAsync(string tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var result = await Client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken);
        var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        if (result.IsError is true && text.Contains("An error occurred invoking", StringComparison.Ordinal))
        {
            // The client never sees the exception of an unexpected failure; whoever reads the test's output needs it.
            text = string.Join('\n', [text, .. _errors.Exceptions.Select(e => e.ToString())]);
        }

        return (result.IsError is true, text);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
    }

    /// <summary>Keeps the exceptions the server logs.</summary>
    private sealed class ServerErrors : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<Exception> Exceptions { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not (null or McpException)) // An McpException is a refusal the client reads in full.
            {
                Exceptions.Enqueue(exception);
            }
        }

        public void Dispose()
        {
        }
    }
}
