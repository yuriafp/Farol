using System.ComponentModel;
using Farol.Core;
using Farol.Core.Text;
using Farol.Engine.Legacy;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Refactoring;

[McpServerToolType]
public sealed partial class ReplaceApiTool(WorkspaceManager workspaces, ServerPermissions permissions, CallerContext caller, ILogger<ReplaceApiTool> logger)
{
    private const string Tool = "dotnet_replace_api";

    [McpServerTool(Name = Tool, Title = "Replace obsolete .NET types mechanically", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ChangeOutput))]
    [Description(
        "Replaces obsolete cryptography types (SYSLIB0021, SYSLIB0023) by factories that .NET Framework and .NET both have: new SHA256Managed() " +
        "becomes SHA256.Create(), new RNGCryptoServiceProvider() RandomNumberGenerator.Create(). Changes only uses that keep their meaning; lists " +
        "the others with the reason. Returns a unified diff and changes no file; with apply=true it writes the files and returns a fresh dotnet_check.")]
    public Task<CallToolResult> Run(
        [Description("A project name or a source file path. Default: the whole workspace.")] string? scope = null,
        [Description("The types to replace, comma-separated, e.g. SHA256Managed,AesManaged: the entry ids dotnet_portability gives. Default: all of them.")] string? entries = null,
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

            var wanted = Entries(entries);
            var where = scope?.Trim() ?? string.Empty;
            var isFile = where.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || where.EndsWith(".vb", StringComparison.OrdinalIgnoreCase);
            var session = workspaces.GetSession(workspace, isFile ? where : null);
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            Func<Document, bool> inScope = _ => true;
            if (isFile)
            {
                var file = workspaces.Paths.Resolve(where, session.Target.Directory);
                inScope = d => string.Equals(d.FilePath, file, StringComparison.OrdinalIgnoreCase);
                if (!snapshot.Solution.Projects.SelectMany(p => p.Documents).Any(inScope))
                {
                    throw new FarolException(ErrorCodes.InvalidArgument, $"'{where}' is not a source file of the workspace.", "Pass a path relative to the root, as responses write them.");
                }
            }
            else if (where.Length > 0)
            {
                var projects = snapshot.Projects.FindByName(where).Select(p => p.Id).ToHashSet();
                if (projects.Count == 0)
                {
                    throw new FarolException(ErrorCodes.InvalidArgument, $"No project named '{where}'.", $"Projects: {string.Join(", ", snapshot.Projects.Names.Take(40))}.");
                }

                inScope = d => projects.Contains(d.Project.Id);
            }

            var result = await ApiReplacer.ComputeAsync(snapshot, wanted, inScope, workspaces.RootDirectory, cancellationToken);
            var text = new ResponseBuilder(maxTokens);
            var key = $"{Tool}|{where.ToUpperInvariant()}|{string.Join(',', wanted.Select(e => e.Id))}";
            var output = await ChangeResponse.RespondAsync(ChangeRequest.For(Tool, key, result, apply, offset), session, workspaces, text, cancellationToken);
            if (apply && output.Data.Mode == "applied")
            {
                LogApplied(logger, result.Title, result.Changes.Files.Count, caller.User, caller.Origin);
            }

            return output;
        });

    private static List<ApiReplacement> Entries(string? entries)
    {
        var ids = (entries ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length == 0)
        {
            return [.. ApiReplacements.All];
        }

        return ids.FirstOrDefault(id => !ApiReplacements.All.Any(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) is { } unknown
            ? throw new FarolException(ErrorCodes.InvalidArgument, $"No entry '{unknown}'.", $"Entries: {string.Join(", ", ApiReplacements.All.Select(e => e.Id))}.")
            : [.. ApiReplacements.All.Where(e => ids.Contains(e.Id, StringComparer.OrdinalIgnoreCase))];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}
