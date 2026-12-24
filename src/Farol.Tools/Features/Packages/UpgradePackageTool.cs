using System.ComponentModel;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.Building;
using Farol.Engine.CodeActions;
using Farol.Engine.Conversion;
using Farol.Engine.Packages;
using Farol.Engine.Workspaces;
using Farol.Tools.Features.Refactoring;
using Farol.Tools.Infrastructure;
using Farol.Tools.Infrastructure.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NuGet.Frameworks;
using NuGet.Packaging.Core;

namespace Farol.Tools.Features.Packages;

[McpServerToolType]
public sealed partial class UpgradePackageTool(WorkspaceManager workspaces, BuildRunner builds, PackageFeeds feeds, ServerPermissions permissions, CallerContext caller, ILogger<UpgradePackageTool> logger)
{
    private const string Tool = "dotnet_upgrade_package";
    private const int MaxListed = 20;
    private const int MaxPlaces = 6;

    [McpServerTool(Name = Tool, Title = "Change a NuGet package's version", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true, UseStructuredContent = true, OutputSchemaType = typeof(UpgradeOutput))]
    [Description(
        "Changes a NuGet package's version where it is set: the project file, Directory.Packages.props, or packages.config with the classic " +
        "project's paths and binding redirects. Lists the package APIs the code uses that the new version removed or changed. Returns the diff " +
        "and changes no file; with apply=true it writes it, restores, reloads and lists the new errors.")]
    public Task<CallToolResult> Run(
        [Description("Package ID, e.g. Newtonsoft.Json.")] string package,
        [Description("The version to move to. Default: the newest stable one that every target framework of the projects accepts.")] string? version = null,
        [Description("Only this project, by name. Default: every project that sets the package.")] string? project = null,
        [Description("Write the change, restore, reload and compare. Refused when Farol runs with --read-only, or when a file changed since the diff was shown.")] bool apply = false,
        [McpHeader(ToolParameters.WorkspaceHeader), Description(ToolParameters.WorkspaceDescription)] string? workspace = null,
        [Description(ToolParameters.MaxTokensDescription)] int maxTokens = TokenBudget.DefaultTokens,
        [Description(ToolParameters.PreviewOffsetDescription)] int offset = 0,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var id = package?.Trim() ?? string.Empty;
            if (id.Length == 0 || id.Any(char.IsWhiteSpace))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, $"'{package}' is not a package ID.", "Pass the ID as nuget.org shows it, e.g. Newtonsoft.Json.");
            }

            if (apply)
            {
                permissions.Demand("write files", "Call again without apply=true to get the change as a diff.");
            }

            var session = workspaces.GetSession(workspace);
            var task = TaskCall.Current;
            var owner = task?.ToString() ?? $"A {Tool} call";
            using var claim = !apply ? null : task is null or { Form: TaskForm.Extension } ? builds.ClaimForConversion(session.Target, owner) : builds.ClaimForTask(session.Target, owner);
            task?.Admit();
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            var context = NuGetContext.Load(session.Target.Directory);
            var targets = Targets(snapshot, context, id, project, workspaces.RootDirectory);
            var reporter = new ToolProgress(progress);
            reporter.Report($"looking for {id}");
            var frameworks = targets.SelectMany(t => t.Frameworks).Distinct(StringComparer.OrdinalIgnoreCase).Select(NuGetFramework.Parse).Where(f => !f.IsUnsupported).ToList();
            var installed = targets.SelectMany(t => t.Packages).Where(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
            var chosen = await PackageChoice.ChooseAsync(feeds, context, id, version, installed.Max(p => p.Version)!, frameworks, session.Target.Directory, cancellationToken);
            var name = chosen.Version.ToNormalizedString();
            id = installed[0].Id;
            var from = installed.Select(p => p.Version).Distinct().Order().ToList();

            var root = workspaces.RootDirectory;
            var (files, edited, properties) = PackageUpgrade.Compute(targets, id, chosen.Version, chosen.Folder, root, context);
            foreach (var file in files)
            {
                workspaces.Paths.Demand(file.FilePath, $"File '{DisplayPath.From(root, file.FilePath)}'");
            }

            var notes = new List<string>(chosen.Notes);
            if (from.Exists(v => v > chosen.Version))
            {
                notes.Add($"a downgrade, from {string.Join(", ", from.Where(v => v > chosen.Version).Select(v => v.ToNormalizedString()))}");
            }

            notes.AddRange(edited);
            var others = Users(snapshot, context, id).Except(targets).Select(p => (Project: p, Files: SharedBuildFiles.For(p.FilePath, root)))
                .Where(p => files.Any(f => p.Files.Contains(f.FilePath, StringComparer.OrdinalIgnoreCase))).Select(p => p.Project).DistinctBy(p => p.FilePath).Where(p => !targets.Exists(t => t.FilePath == p.FilePath)).ToList();
            if (others.Count > 0)
            {
                notes.Add($"{string.Join(", ", files.Where(f => !IsProject(f.FilePath)).Select(f => DisplayPath.From(root, f.FilePath)))} can change the version in {string.Join(", ", others.Select(p => p.Name))} too");
            }

            var affectedByProperty = new List<string>();

            // A property in a shared file may set another package's version in a project that does not use this one.
            foreach (var other in properties.Count == 0 ? [] : snapshot.Solution.Projects.Where(p => p.FilePath is not null).DistinctBy(p => p.FilePath, StringComparer.OrdinalIgnoreCase)
                .Where(p => !targets.Exists(t => t.FilePath.Equals(p.FilePath, StringComparison.OrdinalIgnoreCase))))
            {
                var read = SharedBuildFiles.For(other.FilePath!, root);
                var moved = properties.Where(p => read.Contains(p.File, StringComparer.OrdinalIgnoreCase)).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => (Property: p, Packages: PackageUpgrade.SetBy(other.FilePath!, p, root).Where(i => !i.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList()))
                    .Where(p => p.Packages.Count > 0).ToList();
                if (moved.Count > 0)
                {
                    affectedByProperty.Add(other.FilePath!);
                    notes.Add($"in {Path.GetFileNameWithoutExtension(other.FilePath)}, {string.Join("; ", moved.Select(m => $"$({m.Property}) also sets {string.Join(", ", m.Packages)}"))}, which move(s) to {name} too: check that it has that version");
                }
            }

            var locks = targets.Concat(others).Select(p => p.FilePath).Concat(affectedByProperty).Select(p => Path.Combine(Path.GetDirectoryName(p)!, "packages.lock.json")).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (locks.Count > 0)
            {
                notes.Add($"the restore writes {string.Join(", ", locks.Select(l => DisplayPath.From(root, l)))} again; where locked mode is on (RestoreLockedMode) it fails instead: run dotnet restore --force-evaluate");
            }
            var title = $"upgrade {id} to {name}";
            var text = new ResponseBuilder(maxTokens);
            var changes = new CodeActionChanges(files, []);
            var fileItems = ChangeResponse.Files(changes, [], root);
            if (files.Count == 0)
            {
                text.Line($"{title}: nothing to change, {string.Join(", ", targets.Select(t => t.Name))} already use(s) it.");
                ChangeResponse.Notes(text, notes, []);
                return ToolOutput.Of(text.ToString(), new UpgradeOutput(title, "nothing", id, [.. from.Select(v => v.ToNormalizedString())], name, fileItems, notes, [], null, null));
            }

            var (api, unknown) = await ApiChangesAsync(snapshot, context, targets, id, chosen, session.Target.Directory, cancellationToken);
            notes.AddRange(unknown);
            var apiItems = api.Select(c => new ApiChangeItem(c.Api, c.Change, c.Now, c.Locations.Count, [.. c.Locations.Take(MaxListed).Select(l => DisplayPath.Location(root, l.FilePath, l.Line))])).ToList();
            var key = ChangeResponse.PreviewKey(session, $"{Tool}|{id.ToUpperInvariant()}|{name}|{project?.Trim().ToUpperInvariant()}");
            var fromText = string.Join(", ", from.Select(v => v.ToNormalizedString()));
            if (!apply)
            {
                ChangeResponse.RememberPage(key, changes, offset, Tool, root);
                text.Line($"preview of {title}, from {fromText}: {files.Count} file(s), diff only — no file was changed");
                ChangeResponse.Notes(text, notes, []);
                Render(text, api, root);
                var preview = ChangeResponse.Preview(text, changes, root, offset);
                text.Line($"to write it: call again with version={name} and apply=true; Farol then restores, reloads the workspace and lists the new errors.");
                return ToolOutput.Of(text.ToString(), new UpgradeOutput(title, "preview", id, [.. from.Select(v => v.ToNormalizedString())], name, fileItems, notes, apiItems, preview.Diff, null) { Summary = preview.Summary, DiffFiles = preview.Files });
            }

            ChangeResponse.EnsureAsPreviewed(key, changes, Tool, root);

            // A file above the projects sets the version of others too: those are compared as well.
            var affected = targets.Concat(others).Select(p => p.FilePath).Concat(affectedByProperty).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var before = await CaptureAsync(snapshot, context, affected, cancellationToken);
            var classic = targets.Any(t => t.Style == PackageStyle.PackagesConfig) || snapshot.Solution.Projects.Any(p => p.FilePath is not null && affected.Contains(p.FilePath, StringComparer.OrdinalIgnoreCase) && snapshot.Projects.Get(p.Id) is { IsSdkStyle: false });
            var result = await ProjectChange.ApplyAsync(
                workspaces, builds, session, files, Tool, owner, affected.Count == 1 ? affected[0] : session.Target.Path, useSdk: !classic,
                updated => CaptureAsync(updated, context, affected, cancellationToken), reporter, cancellationToken, locks);
            LogApplied(logger, title, result.Written.Count, caller.User, caller.Origin);
            var delta = ConversionComparison.Compare(before, result.After);

            text.Line($"applied {title}, from {fromText}: wrote {string.Join(", ", result.Written.Select(p => DisplayPath.From(root, p)))}");
            ChangeResponse.Notes(text, notes, []);
            if (!result.Restored || result.RestoreOutput is not null)
            {
                text.Line(result.Restored ? "the restore warns:" : "restore failed, so the comparison below may miss packages:");
                foreach (var line in (result.RestoreOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    text.Line("  " + line.TrimEnd());
                }
            }

            text.Line(!delta.Loaded
                ? "after reloading, the workspace has no source files for the project: the comparison proves nothing (see dotnet_workspace for load errors)"
                : delta.NewErrors.Count == 0 ? "after reloading: no new error" : $"after reloading: {delta.NewErrors.Count} new error(s)");
            foreach (var error in delta.NewErrors.Take(MaxListed))
            {
                text.Line($"  new error: {error}");
            }

            text.More(delta.NewErrors.Count - Math.Min(MaxListed, delta.NewErrors.Count), "new errors");
            if (delta.AddedPackages.Count > 0)
            {
                text.Line($"packages now resolved ({delta.AddedPackages.Count}): {string.Join(", ", delta.AddedPackages.Take(MaxListed))}{(delta.AddedPackages.Count > MaxListed ? ", …" : string.Empty)}");
            }

            Render(text, api, root);
            text.Line("diff written:");
            var diff = ChangeResponse.Diff(text, changes, root);
            return ToolOutput.Of(text.ToString(), new UpgradeOutput(title, "applied", id, [.. from.Select(v => v.ToNormalizedString())], name, fileItems, notes, apiItems, diff,
                new UpgradeReload(result.Restored, delta.NewErrors, delta.AddedPackages, delta.MissingPackages)));
        });

    private static List<ProjectPackages> Users(WorkspaceSnapshot snapshot, NuGetContext context, string id) =>
        [.. PackageInventory.Read(snapshot, context, projectName: null).Where(p => p.Packages.Any(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))];

    // The projects that set the package themselves. In packages.config every package is set, dependencies too.
    private static List<ProjectPackages> Targets(WorkspaceSnapshot snapshot, NuGetContext context, string id, string? project, string root)
    {
        if (!string.IsNullOrWhiteSpace(project) && snapshot.Projects.FindByName(project).Count == 0)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"No project named '{project}'.", $"Projects: {string.Join(", ", snapshot.Projects.Names.Take(40))}.");
        }

        var users = Users(snapshot, context, id).Where(p => string.IsNullOrWhiteSpace(project) || p.Name.Equals(project.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var where = string.IsNullOrWhiteSpace(project) ? "No project" : project.Trim();
        if (users.Count == 0)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"{where}{(string.IsNullOrWhiteSpace(project) ? string.Empty : " does not")} use{(string.IsNullOrWhiteSpace(project) ? "s" : string.Empty)} {id}.", "dotnet_packages lists the packages in use.");
        }

        var direct = users.Where(p => p.Style == PackageStyle.PackagesConfig || p.Packages.Any(x => x is { IsDirect: true, IsImplicit: false } && x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) || PackageUpgrade.IsPinned(p, id, root)).ToList();
        if (direct.Count == 0)
        {
            var via = users.SelectMany(p => p.Packages).First(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Via;
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"No project sets {id}: {(via.Count == 0 ? "the SDK or a project reference" : string.Join(" > ", via))} brings it in.",
                via.Count == 0 ? "Add a PackageReference with the version you want." : $"Upgrade {via[0]}, or add a PackageReference with the version you want.");
        }

        return direct;
    }

    private static bool IsProject(string path) => Path.GetExtension(path).EndsWith("proj", StringComparison.OrdinalIgnoreCase);

    private async Task<(IReadOnlyList<PackageApiChange> Changes, IReadOnlyList<string> Notes)> ApiChangesAsync(
        WorkspaceSnapshot snapshot, NuGetContext context, List<ProjectPackages> targets, string id, ChosenPackage chosen, string directory, CancellationToken cancellationToken)
    {
        var changes = new List<PackageApiChange>();
        var notes = new List<string>();
        foreach (var version in targets.SelectMany(t => t.Packages).Where(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Select(p => p.Version).Distinct().Where(v => v != chosen.Version))
        {
            var (folder, _) = await PackageChoice.LocateAsync(feeds, context, new PackageIdentity(id, version), directory, cancellationToken);
            if (folder is null)
            {
                notes.Add($"{id} {version.ToNormalizedString()} is not on this machine, so its API was not compared");
                continue;
            }

            var users = targets.Where(t => t.Packages.Any(p => p.Version == version && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).Select(t => t.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // The code may reach the package through a reference to a project that has it.
            var graph = snapshot.Solution.GetProjectDependencyGraph();
            var own = snapshot.Solution.Projects.Where(p => p.FilePath is not null && users.Contains(p.FilePath)).Select(p => p.Id).ToList();
            var projects = own.Concat(own.SelectMany(graph.GetProjectsThatTransitivelyDependOnThisProject)).Distinct()
                .Select(p => (Project: snapshot.Solution.GetProject(p)!, Framework: snapshot.Projects.Get(p)?.TargetFramework)).Where(p => p.Framework is not null)
                .Select(p => (p.Project, NuGetFramework.Parse(p.Framework!)));
            changes.AddRange(await PackageApiChanges.FindAsync(projects, folder, chosen.Folder, cancellationToken));
        }

        return ([.. changes.GroupBy(c => (c.Api, c.Change)).Select(g => g.First() with { Locations = [.. g.SelectMany(c => c.Locations).Distinct()] })], notes);
    }

    private static async Task<ProjectState> CaptureAsync(WorkspaceSnapshot snapshot, NuGetContext context, IReadOnlyList<string> projects, CancellationToken cancellationToken)
    {
        var states = new List<ProjectState>();
        foreach (var project in projects)
        {
            states.Add(await ConversionComparison.CaptureAsync(snapshot, context, project, cancellationToken, byFramework: true));
        }

        static HashSet<string> All(IEnumerable<IReadOnlySet<string>> sets, StringComparer comparer) => sets.SelectMany(s => s).ToHashSet(comparer);
        return new ProjectState(
            All(states.Select(s => s.Documents), StringComparer.OrdinalIgnoreCase),
            All(states.Select(s => s.References), StringComparer.OrdinalIgnoreCase),
            All(states.Select(s => s.Packages), StringComparer.OrdinalIgnoreCase),
            All(states.Select(s => s.Errors), StringComparer.Ordinal));
    }

    private static void Render(ResponseBuilder text, IReadOnlyList<PackageApiChange> changes, string root)
    {
        if (changes.Count == 0)
        {
            return;
        }

        text.Line($"API the code uses that changed ({changes.Count}):");
        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            var now = change.Now.Count == 0 ? string.Empty : $" → {string.Join(" | ", change.Now)}";
            if (index == MaxListed || !text.TryLine($"- {change.Change}: {change.Api}{now} · {DisplayPath.Places(root, change.Locations.Select(l => $"{l.FilePath}:{l.Line}"), MaxPlaces)}"))
            {
                text.More(changes.Count - index, "changed APIs");
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}

/// <summary>Structured output of dotnet_upgrade_package: the change, the API the code uses that it changes, and what the reload showed.</summary>
public sealed record UpgradeOutput(
    string Change,
    [property: Description("preview (nothing written), applied, or nothing (the projects already use the version).")] string Mode,
    string Package,
    IReadOnlyList<string> From,
    string To,
    IReadOnlyList<ChangedFileItem> Files,
    IReadOnlyList<string> Notes,
    [property: Description("The package's public API that the code uses and that differs between the versions.")] IReadOnlyList<ApiChangeItem> ApiChanges,
    string? Diff,
    UpgradeReload? Reload)
{
    [Description("Set when the preview's diff does not fit the budget: its changed lines and files by project, as the text leads with them.")]
    public PreviewSummary? Summary { get; init; }

    [Description("Set when the preview is paged: the files whose diff this page shows. Pass nextOffset as offset for the rest.")]
    public Page<string>? DiffFiles { get; init; }
}

public sealed record ApiChangeItem(
    string Api,
    [property: Description("removed, changed (its signature), moved (an extension method, to another class), another value (of a constant or an optional parameter), now sealed, new to implement, now obsolete, or not in this package any more.")] string Change,
    [property: Description("The signatures of that name in the new version, the new value, or the obsoletion's message.")] IReadOnlyList<string> Now,
    int LocationCount,
    IReadOnlyList<string> Locations);

/// <summary>The projects after the restore and reload, compared with before.</summary>
public sealed record UpgradeReload(bool Restored, IReadOnlyList<string> NewErrors, IReadOnlyList<string> AddedPackages, IReadOnlyList<string> RemovedPackages);
