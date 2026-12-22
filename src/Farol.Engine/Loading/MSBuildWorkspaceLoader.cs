using System.Collections.Concurrent;
using System.Diagnostics;
using Farol.Core.Paths;
using Farol.Engine.CodeActions;
using Farol.Engine.Packages;
using Farol.Engine.Toolchain;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;

namespace Farol.Engine.Loading;

public sealed record LoadedWorkspace(Workspace Workspace, Solution Solution, LoadReport Report);

/// <summary>
/// Loads solutions through Roslyn's MSBuildWorkspace. MSBuild runs out of process in a BuildHost:
/// SDK-style projects use the .NET SDK host, and classic .NET Framework projects use the net472 host
/// with Visual Studio's MSBuild — which is what gives legacy projects full fidelity.
/// </summary>
public sealed partial class MSBuildWorkspaceLoader(ToolchainProbe toolchain, PathSandbox sandbox, ILogger<MSBuildWorkspaceLoader> logger)
{
    public const string Name = "msbuild-workspace";

    public async Task<LoadedWorkspace> LoadAsync(
        WorkspaceTarget target,
        IReadOnlyDictionary<string, string> properties,
        Action<ProjectLoadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(properties);

        var stopwatch = Stopwatch.StartNew();
        var frameworks = new ConcurrentDictionary<string, ConcurrentDictionary<string, byte>>(StringComparer.OrdinalIgnoreCase);
        var progress = new SynchronousProgress<ProjectLoadProgress>(p =>
        {
            if (!string.IsNullOrEmpty(p.TargetFramework))
            {
                frameworks.GetOrAdd(p.FilePath, _ => new(StringComparer.OrdinalIgnoreCase)).TryAdd(p.TargetFramework, 0);
            }

            onProgress?.Invoke(p);
        });

        var workspace = await CreateAsync(target, properties, cancellationToken);
        try
        {
            var solution = target.Kind == WorkspaceTargetKind.Project
                ? (await workspace.OpenProjectAsync(target.Path, progress, cancellationToken)).Solution
                : await workspace.OpenSolutionAsync(target.Path, progress, cancellationToken);
            (solution, var outside) = WithinTrust(solution, sandbox);
            (solution, var prepared) = await PrepareAsync(solution, target.Directory, cancellationToken);
            stopwatch.Stop();

            var report = new LoadReport(
                Name,
                stopwatch.Elapsed,
                ProjectFiles: solution.Projects.Select(p => p.FilePath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                RoslynProjects: solution.ProjectIds.Count,
                Documents: solution.Projects.SelectMany(p => p.Documents).Select(d => d.FilePath ?? d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                TargetFrameworks: frameworks.ToDictionary(
                    kv => kv.Key,
                    kv => (IReadOnlyList<string>)[.. kv.Value.Keys.Order(StringComparer.OrdinalIgnoreCase)],
                    StringComparer.OrdinalIgnoreCase),
                Issues: [.. Issues(workspace.Diagnostics, solution), .. outside, .. prepared]);

            LogLoaded(logger, target.Path, report.ProjectFiles, report.Documents, report.Issues.Count, report.Elapsed);
            return new LoadedWorkspace(workspace, solution, report);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    /// <summary>An MSBuildWorkspace with the load's global properties, and VSToolsPath when Visual Studio has one.</summary>
    internal async Task<MSBuildWorkspace> CreateAsync(WorkspaceTarget target, IReadOnlyDictionary<string, string> properties, CancellationToken cancellationToken)
    {
        var global = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase);
        if (!global.ContainsKey("VSToolsPath") && await VisualStudioToolsPathAsync(target.Directory, cancellationToken) is { } vsTools)
        {
            global["VSToolsPath"] = vsTools;
        }

        return MSBuildWorkspace.Create(global, RoslynHost.Services);
    }

    /// <summary>
    /// What every load does to the solution it opened: analyzers that do not exist or cannot run in this compiler are
    /// dropped (with an issue), the others are copied so builds can replace them, and all text is read now.
    /// </summary>
    internal static async Task<(Solution Solution, List<LoadIssue> Issues)> PrepareAsync(Solution solution, string directory, CancellationToken cancellationToken)
    {
        (solution, var missingAnalyzers) = WithoutUnresolvedAnalyzers(solution);
        (solution, var newerAnalyzers) = AnalyzerCompatibility.WithRunnableAnalyzers(solution, directory);
        (solution, var uncopiedAnalyzers) = AnalyzerCopies.WithCopies(solution);
        solution = WithOwnTrees(solution);
        await ReadAllTextAsync(solution, cancellationToken);
        return (solution, [.. missingAnalyzers, .. newerAnalyzers, .. uncopiedAnalyzers]);
    }

    /// <summary>
    /// A Roslyn workspace parses a file that several projects or target frameworks compile once, and compares their
    /// symbols but not their language versions: a <c>record</c> read as C# 8 is an error in C# 14 too, and the other way
    /// round an error is missed. A project that shares a file with one of another version gets its parse options again,
    /// which gives it trees of its own.
    /// </summary>
    internal static Solution WithOwnTrees(Solution solution)
    {
        ArgumentNullException.ThrowIfNull(solution);
        var other = new Dictionary<ProjectId, ParseOptions>();
        foreach (var file in solution.Projects.SelectMany(p => p.Documents).Where(d => d.FilePath is not null).GroupBy(d => d.FilePath!, StringComparer.OrdinalIgnoreCase).Where(g => g.Skip(1).Any()))
        {
            foreach (var project in file.Select(d => d.Project).Where(p => !other.ContainsKey(p.Id)))
            {
                if (file.Select(d => d.Project).FirstOrDefault(p => p.Language == project.Language && Version(p) != Version(project))?.ParseOptions is { } options)
                {
                    other[project.Id] = options;
                }
            }
        }

        foreach (var (id, options) in other)
        {
            var own = solution.GetProject(id)!.ParseOptions!;
            solution = solution.WithProjectParseOptions(id, options).WithProjectParseOptions(id, own);
        }

        return solution;

        static string? Version(Project project) => project.ParseOptions switch
        {
            Microsoft.CodeAnalysis.CSharp.CSharpParseOptions cs => cs.LanguageVersion.ToString(),
            Microsoft.CodeAnalysis.VisualBasic.VisualBasicParseOptions vb => vb.LanguageVersion.ToString(),
            _ => null,
        };
    }

    /// <summary>
    /// Sources outside the root and Farol:TrustedPaths are left out of the workspace, as a binary-log load does: a solution,
    /// a project reference or a Compile item can name files anywhere, and Farol only reads inside the folders it trusts.
    /// </summary>
    internal static (Solution Solution, List<LoadIssue> Issues) WithinTrust(Solution solution, PathSandbox paths)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(paths);
        var outside = new List<string>();
        var directories = new Dictionary<string, bool>(StringComparer.Ordinal);
        var documents = new List<DocumentId>();
        var additional = new List<DocumentId>();
        foreach (var project in solution.Projects)
        {
            documents.AddRange(project.Documents.Where(d => IsOutside(d.FilePath)).Select(d => d.Id));
            additional.AddRange(project.AdditionalDocuments.Where(d => IsOutside(d.FilePath)).Select(d => d.Id));
        }

        if (outside.Count == 0)
        {
            return (solution, []);
        }

        solution = solution.RemoveDocuments([.. documents]).RemoveAdditionalDocuments([.. additional]);
        var example = outside.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).First();
        return (solution, [new LoadIssue(
            "warning",
            $"{outside.Distinct(StringComparer.OrdinalIgnoreCase).Count()} source file(s) the projects name are outside the root and Farol:TrustedPaths and were left out, e.g. {example}. " +
            "Add their folder to Farol:TrustedPaths to load them.")]);

        // One look per folder: resolving links segment by segment for every file of a large solution is slow. A file that
        // is itself a link is resolved on its own.
        bool IsOutside(string? filePath)
        {
            if (filePath is null)
            {
                return false;
            }

            var fullPath = Path.GetFullPath(filePath);
            var directory = Path.GetDirectoryName(fullPath);
            bool trusted;
            if (directory is null)
            {
                trusted = paths.Contains(fullPath);
            }
            else
            {
                if (!directories.TryGetValue(directory, out var folderTrusted))
                {
                    directories[directory] = folderTrusted = paths.Contains(directory);
                }

                trusted = folderTrusted && (!IsLink(fullPath) || paths.Contains(fullPath));
            }

            if (!trusted)
            {
                outside.Add(fullPath);
            }

            return !trusted;
        }
    }

    private static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>MSBuildWorkspace's diagnostics as load issues (see <see cref="Issues(IEnumerable{WorkspaceDiagnostic}, Solution)"/>).</summary>
    internal static List<LoadIssue> IssuesOf(MSBuildWorkspace workspace, Solution solution) => Issues(workspace.Diagnostics, solution);

    /// <summary>
    /// MSBuildWorkspace reports every message of a design-time build as a failure, warnings included. Design-time builds
    /// replay the warnings restore recorded (vulnerable packages, version conflicts…): those are warnings, with their
    /// NuGet code, never load errors.
    /// </summary>
    private static List<LoadIssue> Issues(IEnumerable<WorkspaceDiagnostic> diagnostics, Solution solution)
    {
        var restore = solution.Projects
            .Where(p => p.FilePath is not null)
            .GroupBy(p => p.FilePath!, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => PackageInventory.RestoreMessages(g.Key, g))
            .Where(m => !m.IsError)
            .ToList();

        return [.. diagnostics
            .Select(d => d.Kind == WorkspaceDiagnosticKind.Failure && restore.FirstOrDefault(m => d.Message.EndsWith(m.Message, StringComparison.Ordinal)) is { } replayed
                ? new LoadIssue("warning", $"{replayed.Code} in {replayed.ProjectPath}: {replayed.Message}")
                : new LoadIssue(d.Kind == WorkspaceDiagnosticKind.Failure ? "error" : "warning", d.Message))
            .Distinct()];
    }

    /// <summary>
    /// SDK-style projects always load in the .NET SDK's build host, but some .NET Framework web projects in SDK format still
    /// import Visual Studio's targets through $(VSToolsPath) (WebApplications, for one), which only exist in a Visual
    /// Studio installation: point them there, as Visual Studio's own MSBuild does.
    /// </summary>
    private async Task<string?> VisualStudioToolsPathAsync(string directory, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || (await toolchain.ProbeAsync(directory, cancellationToken)).PreferredVisualStudio is not { } visualStudio)
        {
            return null;
        }

        var path = Path.Combine(visualStudio.InstallationPath, "MSBuild", "Microsoft", "VisualStudio", $"v{visualStudio.Version.Split('.')[0]}.0");
        return Directory.Exists(path) ? path : null;
    }

    /// <summary>
    /// An analyzer or source generator whose file does not exist (typically a generator project of the solution that was
    /// never built) carries no code, and Roslyn's reference and implementation searches fail on it: drop it, and say
    /// what to build to get its generated code.
    /// </summary>
    internal static (Solution Solution, List<LoadIssue> Issues) WithoutUnresolvedAnalyzers(Solution solution)
    {
        var missing = new SortedDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects.ToList())
        {
            var unresolved = project.AnalyzerReferences.OfType<UnresolvedAnalyzerReference>().ToList();
            if (unresolved.Count == 0)
            {
                continue;
            }

            solution = solution.WithProjectAnalyzerReferences(project.Id, project.AnalyzerReferences.Where(r => r is not UnresolvedAnalyzerReference));
            foreach (var reference in unresolved)
            {
                var path = reference.FullPath ?? reference.Display;
                if (!missing.TryGetValue(path, out var projects))
                {
                    missing[path] = projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                projects.Add(project.FilePath ?? project.Name);
            }
        }

        return (solution, [.. missing.Select(kv =>
        {
            var producer = solution.Projects.FirstOrDefault(p => string.Equals(p.AssemblyName, Path.GetFileNameWithoutExtension(kv.Key), StringComparison.OrdinalIgnoreCase));
            var build = producer?.FilePath is { } file ? $"build {file} once, then reload" : "build the project that produces it, then reload";
            return new LoadIssue("warning", $"Analyzer or source generator not found: {kv.Key}. Code it generates is missing from {kv.Value.Count} project(s): {build}.");
        })]);
    }

    // Roslyn reads document text lazily, on first use. Read it all now, so the loaded solution is a true snapshot:
    // a file edited before anything looked at it must not leak into the load baseline that dotnet_check compares against.
    private static Task ReadAllTextAsync(Solution solution, CancellationToken cancellationToken) =>
        Parallel.ForEachAsync(
            solution.Projects.SelectMany(p => p.Documents),
            new ParallelOptions { CancellationToken = cancellationToken },
            async (document, token) => await document.GetTextAsync(token));

    [LoggerMessage(Level = LogLevel.Information, Message = "Loaded {Workspace}: {Projects} project file(s), {Documents} document(s), {Issues} issue(s) in {Elapsed}")]
    private static partial void LogLoaded(ILogger logger, string workspace, int projects, int documents, int issues, TimeSpan elapsed);

    // Progress<T> posts callbacks asynchronously; we need them applied before the load completes.
    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
