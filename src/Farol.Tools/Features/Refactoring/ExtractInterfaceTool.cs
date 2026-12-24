using System.ComponentModel;
using Farol.Core;
using Farol.Core.Text;
using Farol.Engine.Navigation;
using Farol.Engine.Refactoring;
using Farol.Engine.Workspaces;
using Farol.Tools.Features.Navigation;
using Farol.Tools.Infrastructure;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Refactoring;

[McpServerToolType]
public sealed partial class ExtractInterfaceTool(WorkspaceManager workspaces, ServerPermissions permissions, CallerContext caller, ILogger<ExtractInterfaceTool> logger)
{
    [McpServerTool(Name = "dotnet_extract_interface", Title = "Extract an interface from a C#/VB type", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ChangeOutput))]
    [Description(
        "Writes an interface with a type's public members, or those named, to a new file next to it, and makes the type implement it, in C# " +
        "and VB; a classic project gets the file listed. The type's uses keep naming the type. Returns a unified diff and changes no file; " +
        "with apply=true it writes the files and returns a fresh dotnet_check.")]
    public Task<CallToolResult> Run(
        [Description(SymbolArgument.Description)] string type,
        [Description("The interface's name, e.g. IOrderCalculator. It goes in the type's namespace.")] string name,
        [Description("The members to take, comma-separated, e.g. GetTotal,Currency; a name takes every overload, GetTotal(int) that one. Default: every public instance member.")] string? members = null,
        [Description("Write the change and return a fresh check. Refused when Farol runs with --read-only, or when a file changed since the diff was shown.")] bool apply = false,
        [McpHeader(ToolParameters.WorkspaceHeader), Description(ToolParameters.WorkspaceDescription)] string? workspace = null,
        [Description(ToolParameters.MaxTokensDescription)] int maxTokens = TokenBudget.DefaultTokens,
        [Description(ToolParameters.PreviewOffsetDescription)] int offset = 0,
        CancellationToken cancellationToken = default) =>
        ToolGuard.RunAsync(async () =>
        {
            if (apply)
            {
                permissions.Demand("write files", "Call again without apply=true to get the change as a diff.");
            }

            var session = workspaces.GetSession(workspace, SymbolLocator.LocationPath(type));
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            var (candidate, ambiguity, candidates) = await SymbolArgument.ResolveAsync(snapshot, workspaces.Paths, type, cancellationToken);
            if (candidate is null)
            {
                return ToolOutput.Of(ambiguity!, new ChangeOutput($"extract {name}", "nothing", [], [], [$"'{type}' names {candidates?.Count ?? 0} symbols: pass one of the candidates"], [], null, null));
            }

            var result = await HierarchyRefactoring.ExtractInterfaceAsync(snapshot, candidate.Symbol, name.Trim(), HierarchyRefactoring.Split(members), workspaces.RootDirectory, cancellationToken);
            var key = $"dotnet_extract_interface|{candidate.Id}|{name.Trim()}|{members?.Trim()}";
            var text = new ResponseBuilder(maxTokens);
            var output = await ChangeResponse.RespondAsync(ChangeRequest.For("dotnet_extract_interface", key, result, apply, offset), session, workspaces, text, cancellationToken);
            if (apply && output.Data.Mode == "applied")
            {
                LogApplied(logger, result.Title, result.Changes.Files.Count, caller.User, caller.Origin);
            }

            return output;
        });

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}
