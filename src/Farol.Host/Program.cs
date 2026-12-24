using Farol.Core;
using Farol.Core.Usage;
using Farol.Engine;
using Farol.Host;
using Farol.Host.Http;
using Farol.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

// MCP clients never ask for help: a person or an agent checking the install does, so the server does not start.
if (Help.IsRequested(args))
{
    Console.Out.WriteLine(Help.Text);
    return 0;
}

// Nor does it for the report on the usage log this machine kept.
if (UsageReportCommand.IsRequested(args))
{
    Console.Out.WriteLine(UsageReportCommand.Run(args));
    return 0;
}

args = HostConfiguration.ExpandFlags(args);
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    // appsettings.json lives next to the executable, never in the repository being analyzed.
    ContentRootPath = AppContext.BaseDirectory,
});
AddSwitches(builder);

try
{
    if (HttpOptions.IsRequested(builder.Configuration))
    {
        await HttpHost.RunAsync(args, Configure);
        return 0;
    }
}
catch (StartupException ex)
{
    await Console.Error.WriteLineAsync($"Farol did not start: {ex.Message}");
    return 1;
}

HttpToken.ForgetEnvironment();
Configure(builder).WithStdioServerTransport();
await builder.Build().RunAsync();
return 0;

// --workspace / --root / --autoload / --read-only / --offline / --usage-log / --http, on top of Farol__* environment
// variables and appsettings.json.
void AddSwitches(IHostApplicationBuilder host) => host.Configuration.AddCommandLine(args, HostConfiguration.SwitchMappings);

// What both transports serve.
IMcpServerBuilder Configure(IHostApplicationBuilder host)
{
    if (host != builder)
    {
        AddSwitches(host);
    }

    // Under stdio, stdout is the MCP channel: every log line must go to stderr.
    host.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

    var readOnly = host.Configuration.GetValue<bool>($"{HostConfiguration.Section}:ReadOnly");
    var offline = host.Configuration.GetValue<bool>($"{HostConfiguration.Section}:Offline");
    var usage = UsageRecorder.Open(host.Configuration);
    host.Services.AddSingleton(CallerContext.LocalProcess);
    host.Services.AddSingleton<IUsageLog>(usage);
    host.Services.AddFarolEngine(options => host.Configuration.GetSection(HostConfiguration.Section).Bind(options));

    var server = host.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation { Name = "farol", Version = HostConfiguration.Version };
            options.ServerInstructions = ServerInstructions.For(readOnly, offline);
        })
        .WithFarolTools()
        .WithPromptsFromAssembly(ToolsAssembly.Assembly)
        .WithResourcesFromAssembly(ToolsAssembly.Assembly);

    if (usage.Enabled)
    {
        server.WithRequestFilters(filters => filters.AddCallToolFilter(UsageRecorder.CallFilter(usage)));
        UsageRecorder.Start(usage, readOnly, offline);
    }

    return server;
}
