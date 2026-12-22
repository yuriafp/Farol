using System.ComponentModel;
using Farol.Core;
using Farol.Core.Text;
using Farol.Engine.Navigation;
using Farol.Engine.Refactoring;
using Farol.Engine.Workspaces;
using Farol.Tools.Features.Navigation;
using Farol.Tools.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Refactoring;

[McpServerToolType]
public sealed partial class PullMembersUpTool(WorkspaceManager workspaces, ServerPermissions permissions, CallerContext caller, ILogger<PullMembersUpTool> logger)
{
    [McpServerTool(Name = "dotnet_pull_members_up", Title = "Move C# members to a base class or interface", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ChangeOutput))]
    [Description(
        "Moves a C# type's members to a base class it has, to a new one, or declares them in an interface it implements. Refuses a change " +
        "that would not compile, in any type below the base, or whose calls would bind to other members. Returns a unified diff and changes " +
        "no file; with apply=true it writes the files and returns a fresh dotnet_check.")]
    public Task<CallToolResult> Run(
        [Description("The members, comma-separated, all of one type: the first as Type.Member, the others by name, e.g. SqlStore.Save,Load,_path. A name takes every overload, Save(int) that one.")] string members,
        [Description("The base class or interface to move them to. Default: the type's only one in the solution.")] string? to = null,
        [Description("The name of a base class to create in a new file, for a type that has none.")] string? newBaseClass = null,
        [Description("Declare them abstract in the base class and keep their code in the type.")] bool @abstract = false,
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

            var names = HierarchyRefactoring.Split(members);
            if (names.Count == 0)
            {
                throw new FarolException(ErrorCodes.InvalidArgument, "'members' is empty.", "Pass the members to move, e.g. SqlStore.Save,Load.");
            }

            var session = workspaces.GetSession(workspace, SymbolLocator.LocationPath(names[0]));
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            const string indexer = ".this[]";
            if (names[0].EndsWith(indexer, StringComparison.Ordinal)
                && await SymbolLocator.ResolveAsync(snapshot, path => workspaces.Paths.Resolve(path, snapshot.Target.Directory), names[0][..^indexer.Length], cancellationToken) is [{ Symbol: INamedTypeSymbol owner }])
            {
                names = [.. HierarchyRefactoring.MembersOf(owner, ["this[]"]).Select(SymbolFormatter.Id), .. names.Skip(1)];
            }

            var found = await SymbolLocator.ResolveAsync(snapshot, path => workspaces.Paths.Resolve(path, snapshot.Target.Directory), names[0], cancellationToken);
            var owners = found.Select(f => f.Symbol.ContainingType).OfType<INamedTypeSymbol>().Select(SymbolFormatter.Id).Distinct().Count();
            if (found.Count == 0 || (found.Count > 1 && owners != 1))
            {
                // Overloads of one type are taken together; anything else is one symbol or a question.
                var (_, ambiguity, candidates) = await SymbolArgument.ResolveAsync(snapshot, workspaces.Paths, names[0], cancellationToken);
                return ToolOutput.Of(ambiguity!, new ChangeOutput($"pull up {members}", "nothing", [], [], [$"'{names[0]}' names {candidates?.Count ?? 0} symbols: pass one of the candidates"], [], null, null));
            }

            if (found[0].Symbol is INamedTypeSymbol || found[0].Symbol.ContainingType is not { } type)
            {
                throw new FarolException(ErrorCodes.InvalidArgument, $"{SymbolFormatter.Display(found[0].Symbol)} is not a member of a type.", "Pass the members to move, the first as Type.Member, e.g. SqlStore.Save.");
            }

            // A name takes every overload; one written with its parameters is that one only.
            var first = found.Count > 1 && names[0].Contains('(', StringComparison.Ordinal) ? HierarchyRefactoring.MembersOf(type, names.Take(1)) : found.Select(f => f.Symbol);
            var chosen = first.Where(s => SymbolEqualityComparer.Default.Equals(s.ContainingType, type))
                .Concat(HierarchyRefactoring.MembersOf(type, names.Skip(1))).Distinct(SymbolEqualityComparer.Default).OfType<ISymbol>().ToList();
            var into = string.IsNullOrWhiteSpace(to) ? null : to.Trim();
            var created = string.IsNullOrWhiteSpace(newBaseClass) ? null : newBaseClass.Trim();
            var result = await HierarchyRefactoring.PullUpAsync(snapshot, chosen, into, created, @abstract, workspaces.RootDirectory, cancellationToken);
            var key = $"dotnet_pull_members_up|{string.Join(",", chosen.Select(SymbolFormatter.Id))}|{into}|{created}|{@abstract}";
            var text = new ResponseBuilder(maxTokens);
            var output = await ChangeResponse.RespondAsync(ChangeRequest.For("dotnet_pull_members_up", key, result, apply, offset), session, workspaces, text, cancellationToken);
            if (apply && output.Data.Mode == "applied")
            {
                LogApplied(logger, result.Title, result.Changes.Files.Count, caller.User, caller.Origin);
            }

            return output;
        });

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}
