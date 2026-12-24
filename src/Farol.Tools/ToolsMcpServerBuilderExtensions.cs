using System.Text.Json;
using System.Text.Json.Nodes;
using Farol.Tools.Infrastructure;
using Farol.Tools.Infrastructure.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Farol.Tools;

/// <summary>Registers every Farol tool, for the host and the tests alike.</summary>
public static class ToolsMcpServerBuilderExtensions
{
    /// <summary>
    /// Leaves the progress reporter, which the SDK binds from the request, out of every tool's schema by its type. The SDK
    /// marks it to be left out already, but AIFunctionFactory looks that mark up by <c>ParameterInfo</c> instance, and
    /// <c>MethodInfo.GetParameters()</c> hands different instances to threads that call it for the first time together:
    /// servers built in parallel in one process, as the tests build them, now and then listed <c>progress</c> as an
    /// argument. Tools take services through their constructor, so no other parameter is bound.
    /// </summary>
    private static readonly AIJsonSchemaCreateOptions SchemaOptions = new()
    {
        IncludeParameter = parameter => parameter.ParameterType != typeof(IProgress<ProgressNotificationValue>),
    };

    /// <summary>
    /// Adds the <see cref="McpServerToolAttribute"/> methods of this assembly's <see cref="McpServerToolTypeAttribute"/>
    /// types, as the SDK's <c>WithToolsFromAssembly</c> does but with <see cref="SchemaOptions"/>, each behind an
    /// <see cref="ArgumentCheck"/>. Each call creates the tool's type with the services its constructor takes.
    /// </summary>
    public static IMcpServerBuilder WithFarolTools(this IMcpServerBuilder builder)
    {
        foreach (var type in ToolsAssembly.Assembly.GetTypes().Where(t => t.IsDefined(typeof(McpServerToolTypeAttribute), inherit: false)))
        {
            foreach (var method in type.GetMethods().Where(m => m.IsDefined(typeof(McpServerToolAttribute), inherit: false)))
            {
                builder.Services.AddSingleton<McpServerTool>(services => new ArgumentCheck(WithPlainHeaderTypes(McpServerTool.Create(
                    method,
                    request => ActivatorUtilities.CreateInstance(request.Services!, type),
                    new McpServerToolCreateOptions { Services = services, SchemaCreateOptions = SchemaOptions }))));
            }
        }

        // Build, test, load and convert also run as MCP tasks when a client asks (spec 003).
        return builder.WithFarolTasks();
    }

    /// <summary>
    /// Gives an argument mirrored into an HTTP header one primitive type: string, not string or null. Protocol 2026-07-28
    /// allows the header on nothing else, and has clients drop a tool that breaks this: over HTTP, Claude Code listed none
    /// of Farol's (spec 006, slice 11). The argument stays optional, and a null is still taken as its absence.
    /// </summary>
    private static McpServerTool WithPlainHeaderTypes(McpServerTool tool)
    {
        var schema = JsonNode.Parse(tool.ProtocolTool.InputSchema.GetRawText())!.AsObject();
        foreach (var property in (schema["properties"] as JsonObject ?? []).Select(p => p.Value).OfType<JsonObject>().Where(p => p.ContainsKey("x-mcp-header")))
        {
            if (property["type"] is JsonArray types)
            {
                property["type"] = types.Select(t => (string?)t).Single(t => t != "null");
            }

            if (property.TryGetPropertyValue("default", out var value) && value is null)
            {
                property.Remove("default");
            }
        }

        tool.ProtocolTool.InputSchema = JsonSerializer.SerializeToElement(schema);
        return tool;
    }
}
