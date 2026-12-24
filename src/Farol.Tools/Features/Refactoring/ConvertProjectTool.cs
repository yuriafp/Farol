using System.ComponentModel;
using System.Text;
using Farol.Core;
using Farol.Core.Files;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.Analysis;
using Farol.Engine.Building;
using Farol.Engine.CodeActions;
using Farol.Engine.Conversion;
using Farol.Engine.Legacy;
using Farol.Engine.Packages;
using Farol.Engine.Toolchain;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Farol.Tools.Infrastructure.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Refactoring;

[McpServerToolType]
public sealed partial class ConvertProjectTool(WorkspaceManager workspaces, BuildRunner builds, ToolchainProbe toolchain, ServerPermissions permissions, CallerContext caller, ILogger<ConvertProjectTool> logger)
{
    private const string Tool = "dotnet_convert_project";

    [McpServerTool(Name = Tool, Title = "Convert a project file to SDK-style or PackageReference, or change its target", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true, UseStructuredContent = true, OutputSchemaType = typeof(ConvertOutput))]
    [Description(
        "Changes a project file. kind=sdk_style turns a classic .csproj/.vbproj into an SDK-style one with the same .NET Framework target, files, " +
        "references and settings (packages.config becomes PackageReference with it); kind=package_reference moves packages.config into " +
        "PackageReference items and keeps the classic format; kind=target sets an SDK-style project's target frameworks, e.g. net48;net10.0. " +
        "Returns the diff of the project file and the removed files, and what it could not convert; changes no file. With apply=true it writes " +
        "them, restores, reloads the workspace and compares the project's files, references, packages and errors with before.")]
    public Task<CallToolResult> Run(
        [Description("The project, by name as dotnet_overview lists it.")] string project,
        [Description("sdk_style (classic project file to SDK-style, same target framework), package_reference (packages.config to PackageReference), or target (the target frameworks of an SDK-style project).")] string kind,
        [Description("For kind=target: the target frameworks to set, all of them, e.g. net48;net10.0. Default: the ones dotnet_migration_plan gives the project.")] string? targetFramework = null,
        [Description("Write the change, restore, reload and compare. Refused when Farol runs with --read-only, or when a file changed since the diff was shown.")] bool apply = false,
        [McpHeader(ToolParameters.WorkspaceHeader), Description(ToolParameters.WorkspaceDescription)] string? workspace = null,
        [Description(ToolParameters.MaxTokensDescription)] int maxTokens = TokenBudget.DefaultTokens,
        [Description(ToolParameters.PreviewOffsetDescription)] int offset = 0,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var conversionKind = (kind ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "sdk_style" or "sdk-style" or "sdk" => ConversionKind.SdkStyle,
                "package_reference" or "packagereference" or "package-reference" => ConversionKind.PackageReference,
                "target" or "retarget" => ConversionKind.Target,
                _ => throw new FarolException(ErrorCodes.InvalidArgument, $"'{kind}' is not a conversion.", "Pass kind=sdk_style, kind=package_reference or kind=target."),
            };
            var retarget = conversionKind == ConversionKind.Target;
            if (!retarget && !string.IsNullOrWhiteSpace(targetFramework))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, $"kind={kind} keeps the target framework.", "Leave out targetFramework, or pass kind=target.");
            }

            if (apply)
            {
                permissions.Demand("write files", "Call again without apply=true to get the change as a diff.");
            }

            var session = workspaces.GetSession(workspace);
            var task = TaskCall.Current;
            var owner = task?.ToString() ?? $"A {Tool} call";
            // An extension call converts as a synchronous one does: the claim it takes at once already names its task.
            using var claim = !apply ? null : task is null or { Form: TaskForm.Extension } ? builds.ClaimForConversion(session.Target, owner) : builds.ClaimForTask(session.Target, owner);
            task?.Admit();
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            var matches = snapshot.Projects.FindByName((project ?? string.Empty).Trim());
            var entry = (matches.Count > 0 ? matches[0] : null)
                ?? throw new FarolException(ErrorCodes.InvalidArgument, $"No project named '{project}'.", $"Projects: {string.Join(", ", snapshot.Projects.Names.Take(40))}.");
            workspaces.Paths.Demand(entry.FilePath, $"Project '{entry.Name}'");

            var (conversion, targets) = retarget ? await RetargetAsync(session, snapshot, entry, targetFramework, cancellationToken) : (ProjectConverter.Convert(entry.FilePath, conversionKind), null);
            var encoding = TextFiles.EncodingOf(entry.FilePath);
            var files = new List<FileEdit> { new(entry.FilePath, conversion.OldText, conversion.NewText, encoding, entry.Name, entry.IsSdkStyle, ProjectFileUpdated: true) };
            files.AddRange(conversion.DeletedFiles.Select(path => new FileEdit(path, File.ReadAllText(path, TextFiles.EncodingOf(path)), null, TextFiles.EncodingOf(path), entry.Name, entry.IsSdkStyle, ProjectFileUpdated: true)));
            var changes = new CodeActionChanges(files, []);
            var title = retarget ? $"retarget {entry.Name} to {targets}" : $"convert {entry.Name} to {(conversionKind == ConversionKind.SdkStyle ? "an SDK-style project" : "PackageReference")}";
            var key = ChangeResponse.PreviewKey(session, $"{Tool}|{entry.FilePath}|{conversionKind}|{targets}");
            var root = workspaces.RootDirectory;
            var text = new ResponseBuilder(maxTokens);
            var fileItems = ChangeResponse.Files(changes, [], root);

            if (!apply)
            {
                ChangeResponse.RememberPage(key, changes, offset, Tool, root);
                text.Line($"preview of {title}: {files.Count} file(s), diff only — no file was changed");
                ChangeResponse.Notes(text, conversion.Notes, []);
                var preview = ChangeResponse.Preview(text, changes, root, offset);
                text.Line("to write it: call again with the same arguments and apply=true; Farol then restores, reloads the workspace and compares the project with before.");
                return ToolOutput.Of(text.ToString(), new ConvertOutput(title, "preview", fileItems, conversion.Notes, preview.Diff, null) { Summary = preview.Summary, DiffFiles = preview.Files });
            }

            ChangeResponse.EnsureAsPreviewed(key, changes, Tool, root);
            var reporter = new ToolProgress(progress);
            var context = NuGetContext.Load(session.Target.Directory);
            var before = await ConversionComparison.CaptureAsync(snapshot, context, entry.FilePath, cancellationToken, retarget);

            var result = await ProjectChange.ApplyAsync(
                workspaces, builds, session, files, Tool, owner, entry.FilePath, useSdk: retarget,
                updated => ConversionComparison.CaptureAsync(updated, context, entry.FilePath, cancellationToken, retarget), reporter, cancellationToken);
            LogApplied(logger, title, result.Written.Count, caller.User, caller.Origin);
            var (restored, restoreOutput) = (result.Restored, result.RestoreOutput);
            var delta = ConversionComparison.Compare(before, result.After);

            text.Line($"applied {title}: wrote {string.Join(", ", result.Written.Select(p => DisplayPath.From(root, p)))}");
            ChangeResponse.Notes(text, conversion.Notes, []);
            if (!restored || restoreOutput is not null)
            {
                text.Line(restored ? "the restore warns:" : "restore failed, so packages may be missing from the reload:");
                foreach (var line in (restoreOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    text.Line("  " + line.TrimEnd());
                }
            }

            var reload = Render(text, delta, restored, targets);
            text.Line("diff written:");
            var diff = ChangeResponse.Diff(text, changes, root);
            return ToolOutput.Of(text.ToString(), new ConvertOutput(title, "applied", fileItems, conversion.Notes, diff, reload));
        });

    private async Task<(ProjectConversion Conversion, string? Targets)> RetargetAsync(WorkspaceSession session, WorkspaceSnapshot snapshot, ProjectEntry entry, string? targetFramework, CancellationToken cancellationToken)
    {
        var overview = SolutionOverviewBuilder.Build(session.Target, snapshot.Solution, session.Report).Projects.FirstOrDefault(p => string.Equals(p.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase));
        var wanted = targetFramework;
        if (string.IsNullOrWhiteSpace(wanted) && entry.IsSdkStyle && overview is not null)
        {
            wanted = MigrationPlanner.TargetsOf(overview, TargetSurface.ParseTarget(string.Empty))
                ?? throw new FarolException(ErrorCodes.InvalidArgument, $"{entry.Name} is a web application on System.Web, which .NET does not have: the plan is a new ASP.NET Core project beside it.", "See dotnet_migration_plan, or pass targetFramework to change it anyway.");
        }

        var frameworks = ProjectRetarget.Parse(string.IsNullOrWhiteSpace(wanted) ? "net10.0" : wanted);
        var conversion = ProjectRetarget.Retarget(entry.FilePath, frameworks, overview?.AppModels ?? []);
        ProjectRetarget.DemandSdk(frameworks, (await toolchain.ProbeAsync(Path.GetDirectoryName(entry.FilePath)!, cancellationToken)).DotnetSdkVersion);
        var ids = snapshot.Solution.Projects.Where(p => string.Equals(p.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase)).Select(p => p.Id).ToHashSet();
        var dependents = snapshot.Solution.Projects.Where(p => !ids.Contains(p.Id) && p.ProjectReferences.Any(r => ids.Contains(r.ProjectId)))
            .Select(p => snapshot.Projects.Get(p.Id)).OfType<ProjectEntry>().Where(p => p.TargetFramework is not null).Select(p => (p.Name, p.TargetFramework!));
        if (ProjectRetarget.LostDependents(dependents, frameworks) is { Count: > 0 } lost)
        {
            conversion = conversion with
            {
                Notes = [.. conversion.Notes, $"{string.Join(", ", lost)} reference(s) {entry.Name} and cannot use it for {string.Join(", ", frameworks.Select(f => f.GetShortFolderName()))} (NU1201): their new errors come from that. Keep a target framework they accept, or retarget them too"],
            };
        }

        return (conversion, string.Join(';', frameworks.Select(f => f.GetShortFolderName())));
    }

    private static ReloadOutput Render(ResponseBuilder text, ConversionDelta delta, bool restored, string? targets)
    {
        var same = delta.Same && restored;
        text.Line(same
            ? targets is null
                ? "after reloading: same source files, references and packages, and no new error"
                : $"after reloading for {targets}: same source files and packages, and no new error"
            : !delta.Loaded
                ? "after reloading, the workspace has no source files for the project: the comparison proves nothing (see dotnet_workspace for load errors)"
                : "after reloading, the project differs from before:");
        void List(string label, IReadOnlyList<string> items)
        {
            if (items.Count > 0)
            {
                text.Line($"  {label} ({items.Count}): {string.Join(", ", items.Take(20))}{(items.Count > 20 ? ", …" : string.Empty)}");
            }
        }

        List("source files no longer compiled", delta.MissingDocuments);
        List("source files now compiled", delta.AddedDocuments);
        List("references lost", delta.MissingReferences);
        List("references the SDK adds", delta.AddedReferences);
        List("packages lost", delta.MissingPackages);
        List("packages now resolved", delta.AddedPackages);
        foreach (var error in delta.NewErrors.Take(20))
        {
            text.Line($"  new error: {error}");
        }

        text.More(delta.NewErrors.Count - Math.Min(20, delta.NewErrors.Count), "new errors");
        return new ReloadOutput(same, restored, delta.MissingDocuments, delta.AddedDocuments, delta.MissingReferences, delta.AddedReferences, delta.MissingPackages, delta.AddedPackages, delta.NewErrors);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}

/// <summary>Structured output of dotnet_convert_project: the change, as a preview or applied, and how the reloaded project compares.</summary>
public sealed record ConvertOutput(
    string Change,
    [property: Description("preview (nothing written) or applied.")] string Mode,
    IReadOnlyList<ChangedFileItem> Files,
    IReadOnlyList<string> Notes,
    string? Diff,
    ReloadOutput? Reload)
{
    /// <summary>Set when a preview's diff does not fit the budget (spec 006, AC-117).</summary>
    [Description("Set when the preview's diff does not fit the budget: its changed lines and files by project, as the text leads with them.")]
    public PreviewSummary? Summary { get; init; }

    [Description("Set when the preview is paged: the files whose diff this page shows. Pass nextOffset as offset for the rest.")]
    public Page<string>? DiffFiles { get; init; }
}

/// <summary>The project after the restore and reload, compared with before the conversion.</summary>
public sealed record ReloadOutput(
    [property: Description("True when nothing was lost (files, references, packages) and no error is new.")] bool Same,
    bool Restored,
    IReadOnlyList<string> MissingDocuments,
    IReadOnlyList<string> AddedDocuments,
    IReadOnlyList<string> MissingReferences,
    IReadOnlyList<string> AddedReferences,
    IReadOnlyList<string> MissingPackages,
    IReadOnlyList<string> AddedPackages,
    IReadOnlyList<string> NewErrors);
