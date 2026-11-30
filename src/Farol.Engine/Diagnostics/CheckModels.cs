using Microsoft.CodeAnalysis;

namespace Farol.Engine.Diagnostics;

public enum CheckScope
{
    /// <summary>Files changed since the workspace loaded, plus the projects their declaration changes can break.</summary>
    Changed,
    File,
    Project,
    Solution,
}

/// <summary>
/// What dotnet_check looks at. <paramref name="IncludeExisting"/> also returns what was already there at load;
/// <paramref name="Analyzers"/> runs the projects' analyzers on the edited files too (on the file or project for those scopes), within <paramref name="AnalyzerLimit"/>.
/// </summary>
public sealed record CheckRequest(CheckScope Scope, string? FilePath = null, string? Project = null, bool IncludeExisting = false, bool Analyzers = false, TimeSpan? AnalyzerLimit = null);

/// <summary>One compiler diagnostic. Found in several target frameworks of a project, it is one entry listing them.</summary>
public sealed record DiagnosticEntry(
    string Id,
    DiagnosticSeverity Severity,
    string Message,
    string? FilePath,
    int Line,
    int Column,
    string Project,
    IReadOnlyList<string> TargetFrameworks);

/// <summary>
/// New diagnostics (absent from the load baseline) and, when asked, the existing ones, plus what was checked: the
/// edited files and the files that use changed declarations, or whole projects when a change's reach has no bound.
/// <paramref name="ChangedDuringLoad"/> lists the checked files that changed while the workspace loaded: Farol never saw
/// them before the change, so every diagnostic in them counts as new.
/// </summary>
public sealed record CheckResult(
    IReadOnlyList<DiagnosticEntry> New,
    IReadOnlyList<DiagnosticEntry> Existing,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> CheckedProjects,
    IReadOnlyList<string> CheckedFiles,
    IReadOnlyList<string> ChangedDuringLoad)
{
    /// <summary>The analyzer run, when the request asked for analyzers.</summary>
    public AnalyzerRun? Analyzers { get; init; }
}
