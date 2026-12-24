using System.Net;
using Farol.Tools.Infrastructure.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using ModelContextProtocol.AspNetCore;

namespace Farol.Host.Http;

/// <summary>
/// Farol over Streamable HTTP, on the loopback addresses, for the one user who can read its token (spec 006, 0.8.0).
/// Nothing here runs, or is loaded, when Farol serves stdio.
/// </summary>
internal static class HttpHost
{
    public static async Task RunAsync(string[] args, Func<IHostApplicationBuilder, IMcpServerBuilder> configure)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });
        var server = configure(builder);
        var options = HttpOptions.Read(builder.Configuration);

        HttpToken.ForgetEnvironment();
        var sockets = LoopbackSockets.Bind(options.Port);
        var token = options.Token ?? HttpToken.ReadOrCreate(options.Directory);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            foreach (var address in sockets.Addresses)
            {
                kestrel.Listen(new IPEndPoint(address, sockets.Port), listen => listen.Protocols = HttpProtocols.Http1);
            }
        });
        builder.Services.Configure<SocketTransportOptions>(transport => transport.CreateBoundListenSocket = endpoint => sockets[endpoint]);

        builder.Services.PostConfigure<LoggerFilterOptions>(QuietRequests);

        // An open request does not keep a stopping server longer than this.
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(10));

        server.WithHttpTransport(transport =>
        {
            transport.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
#pragma warning disable MCPEXP002 // Experimental: the only place that sees a session end.
            transport.RunSessionHandler = async (context, session, cancellationToken) =>
            {
                var tasks = context.RequestServices.GetRequiredService<IServerTasks>();
                var id = session.SessionId;
                try
                {
                    await session.RunAsync(cancellationToken);
                }
                finally
                {
                    if (id is not null)
                    {
                        tasks.EndSession(id);
                    }
                }
            };
#pragma warning restore MCPEXP002
        });

        await using var app = builder.Build();
        app.Use(next =>
        {
            var gate = new HttpGate(token, sockets.Port);
            return context => gate.InvokeAsync(context, next);
        });
        app.MapMcp(HttpOptions.Path);
        app.Lifetime.ApplicationStopping.Register(app.Services.GetRequiredService<IServerTasks>().EndAll);

        var url = $"http://127.0.0.1:{sockets.Port}{HttpOptions.Path}";
        await app.StartAsync();
        using var file = UrlFile.Write(options.Directory, sockets.Port, url);
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Farol.Http");
        HttpLog.Serving(log, url, options.Token is null ? $"its token is in {HttpToken.PathIn(options.Directory)}" : "with the configured token");
        if (sockets.Addresses.Count == 1)
        {
            HttpLog.NoIPv6(log);
        }

        await app.WaitForShutdownAsync();
    }

    /// <summary>
    /// ASP.NET Core's request lines would show a token that a client wrongly put in the URL. No setting turns them on:
    /// a rule for one provider, as Logging:Console:LogLevel gives, would otherwise win over these.
    /// </summary>
    private static void QuietRequests(LoggerFilterOptions filters)
    {
        const string AspNetCore = "Microsoft.AspNetCore";
        foreach (var rule in filters.Rules.Where(r => r.CategoryName?.StartsWith(AspNetCore, StringComparison.OrdinalIgnoreCase) == true).ToList())
        {
            filters.Rules.Remove(rule);
        }

        foreach (var provider in new[] { null, typeof(ConsoleLoggerProvider).FullName })
        {
            filters.Rules.Add(new LoggerFilterRule(provider, AspNetCore, LogLevel.Warning, null));
            filters.Rules.Add(new LoggerFilterRule(provider, $"{AspNetCore}.Hosting.Diagnostics", LogLevel.None, null));
        }
    }
}

internal static partial class HttpLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Farol serves MCP at {Url}, {Token}.")]
    public static partial void Serving(ILogger logger, string url, string token);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This machine has no IPv6 loopback: Farol answers on 127.0.0.1 only.")]
    public static partial void NoIPv6(ILogger logger);
}
