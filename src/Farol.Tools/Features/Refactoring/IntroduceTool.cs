using System.ComponentModel;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.Refactoring;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Refactoring;

[McpServerToolType]
public sealed partial class IntroduceTool(WorkspaceManager workspaces, ServerPermissions permissions, CallerContext caller, ILogger<IntroduceTool> logger)
{
    [McpServerTool(Name = "dotnet_introduce", Title = "Turn a C#/VB expression into a variable or parameter", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ChangeOutput))]
    [Description(
        "Puts an expression, given by its text, in a new local variable, or makes it a parameter that every caller passes (overload=true keeps " +
        "the old signature), in C# and VB; refuses a change that would alter what the code does. Returns a unified diff and changes no " +
        "file; with apply=true it writes the files and returns a fresh dotnet_check.")]
    public Task<CallToolResult> Run(
        [Description("variable or parameter.")] string kind,
        [Description("Source file, relative to the root as responses write paths (e.g. src/App/Orders/OrderService.cs).")] string path,
        [Description("The whole expression as the file writes it, e.g. order.Lines.Count. Whitespace and line breaks may differ.")] string text,
        [Description("The new variable's or parameter's name, e.g. lineCount.")] string name,
        [Description("The line where the expression starts, when the text occurs more than once.")] int? startLine = null,
        [Description("Replace every occurrence of the expression in the method, not only this one.")] bool allOccurrences = false,
        [Description("kind=parameter: keep the old signature as an overload that passes the expression, so no caller changes.")] bool overload = false,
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

            var parameter = kind?.Trim().ToLowerInvariant() switch
            {
                "variable" => false,
                "parameter" => true,
                _ => throw new FarolException(ErrorCodes.InvalidArgument, $"kind '{kind}' is unknown.", "Pass variable or parameter."),
            };
            if (overload && !parameter)
            {
                throw new FarolException(ErrorCodes.InvalidArgument, "overload goes with kind=parameter.", "Drop overload, or pass kind=parameter.");
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, "'path' is empty.", "Pass the source file, relative to the root as responses write paths.");
            }

            var session = workspaces.GetSession(workspace, path);
            var fullPath = workspaces.Paths.Resolve(path, session.Target.Directory);
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            var document = snapshot.Solution.GetDocument(SourceDocuments.Find(snapshot, fullPath, path.Trim())[0])!;
            var request = new IntroduceRequest(text, startLine, name, parameter, allOccurrences, overload);
            var result = await IntroduceRefactoring.ComputeAsync(snapshot, document, request, DisplayPath.From(workspaces.RootDirectory, fullPath), cancellationToken);
            var key = $"dotnet_introduce|{fullPath}|{parameter}|{text}|{startLine}|{name?.Trim()}|{allOccurrences}|{overload}";
            var response = new ResponseBuilder(maxTokens);
            var output = await ChangeResponse.RespondAsync(ChangeRequest.For("dotnet_introduce", key, result, apply, offset), session, workspaces, response, cancellationToken);
            if (apply && output.Data.Mode == "applied")
            {
                LogApplied(logger, result.Title, result.Changes.Files.Count, caller.User, caller.Origin);
            }

            return output;
        });

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}
