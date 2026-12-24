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
public sealed partial class InlineMethodTool(WorkspaceManager workspaces, ServerPermissions permissions, CallerContext caller, ILogger<InlineMethodTool> logger)
{
    [McpServerTool(Name = "dotnet_inline_method", Title = "Inline a C#/VB method into its calls", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ChangeOutput))]
    [Description(
        "Replaces a method's calls with its body and removes it, or one call with callSite. Takes a body of one expression or statement, " +
        "called within its own type, in C# and VB; refuses a call whose meaning would change. Returns a unified diff and changes no file; " +
        "with apply=true it writes the files and returns a fresh dotnet_check.")]
    public Task<CallToolResult> Run(
        [Description(SymbolArgument.Description)] string symbol,
        [Description("One call to inline, keeping the method: path/File.cs:42, or path/File.cs:code with the call as the file writes it. Without it, every call is inlined and the method removed.")] string? callSite = null,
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

            callSite = string.IsNullOrWhiteSpace(callSite) ? null : callSite.Trim();
            var session = workspaces.GetSession(workspace, SymbolLocator.LocationPath(symbol) ?? SymbolLocator.LocationPath(callSite));
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            var (candidate, ambiguity, candidates) = await SymbolArgument.ResolveAsync(snapshot, workspaces.Paths, symbol, cancellationToken);
            if (candidate is null)
            {
                return ToolOutput.Of(ambiguity!, new ChangeOutput($"inline {symbol}", "nothing", [], [], [$"'{symbol}' names {candidates?.Count ?? 0} symbols: pass one of the candidates"], [], null, null));
            }

            var result = await InlineMethodRefactoring.ComputeAsync(snapshot, candidate, callSite, path => workspaces.Paths.Resolve(path, session.Target.Directory), workspaces.RootDirectory, cancellationToken);
            var key = $"dotnet_inline_method|{candidate.Id}|{callSite}";
            var text = new ResponseBuilder(maxTokens);
            var output = await ChangeResponse.RespondAsync(ChangeRequest.For("dotnet_inline_method", key, result, apply, offset), session, workspaces, text, cancellationToken);
            if (apply && output.Data.Mode == "applied")
            {
                LogApplied(logger, result.Title, result.Changes.Files.Count, caller.User, caller.Origin);
            }

            return output;
        });

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}
