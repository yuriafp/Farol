using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.Navigation;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Microsoft.CodeAnalysis;

namespace Farol.Tools.Features.Navigation;

/// <summary>Shared rendering for navigation results: one line per symbol or hit, grouped by project.</summary>
internal static class NavigationText
{
    private const int MaxCountedProjects = 8;
    private const int MaxCountedFiles = 5;

    public static string Candidate(SymbolCandidate candidate, WorkspaceSnapshot snapshot, string root)
    {
        var frameworks = Frameworks(candidate, snapshot);
        return $"{SymbolFormatter.Display(candidate.Symbol)} · {SymbolFormatter.Location(candidate.Symbol, root)}{frameworks} · id {candidate.Id}";
    }

    public static string Symbol(ISymbol symbol, string root) =>
        $"{SymbolFormatter.Display(symbol)} · {SymbolFormatter.Location(symbol, root)}";

    /// <summary>Hits grouped under project headers, paged by <paramref name="offset"/> over the flat list.</summary>
    public static ListWindow Hits(ResponseBuilder text, IReadOnlyList<SourceHit> hits, string root, int offset, Func<string, string>? mark = null)
    {
        var start = Math.Clamp(offset, 0, hits.Count);
        string? project = null;
        var index = start;
        for (; index < hits.Count; index++)
        {
            var hit = hits[index];
            if (!string.Equals(project, hit.Project, StringComparison.Ordinal))
            {
                if (index > start && !text.TryLine($"{hit.Project}:"))
                {
                    break;
                }

                project = hit.Project;
            }

            // The first hit of a page is written whatever the budget, so the next offset always moves on.
            if (index == start)
            {
                text.Line($"{hit.Project}:").Line(HitLine(hit, root, mark));
            }
            else if (!text.TryLine(HitLine(hit, root, mark)))
            {
                break;
            }
        }

        text.More(hits.Count - index, ResponseBuilder.OffsetHint(index));
        return new ListWindow(start, index, hits.Count);
    }

    /// <summary>Writes the hits' counts by project and by file when the whole list does not fit the budget (spec 006, AC-118).</summary>
    public static ReferenceCounts? CountsIfCut(ResponseBuilder text, IReadOnlyList<SourceHit> hits, string root, Func<string, string>? mark = null)
    {
        if (text.Fits([.. HitLines(hits, root, mark)]))
        {
            return null;
        }

        var counts = new ReferenceCounts(
            Tally.Of(hits, h => h.Project, MaxCountedProjects),
            Tally.Of(hits, h => DisplayPath.From(root, h.FilePath), MaxCountedFiles));
        text.Line($"counts: by project {counts.ByProject} · by file {counts.ByFile}");
        return counts;
    }

    // Every line Hits would write for the whole list, project headers included.
    private static IEnumerable<string> HitLines(IReadOnlyList<SourceHit> hits, string root, Func<string, string>? mark)
    {
        string? project = null;
        foreach (var hit in hits)
        {
            if (!string.Equals(project, hit.Project, StringComparison.Ordinal))
            {
                project = hit.Project;
                yield return $"{hit.Project}:";
            }

            yield return HitLine(hit, root, mark);
        }
    }

    private static string HitLine(SourceHit hit, string root, Func<string, string>? mark)
    {
        var frameworks = hit.TargetFrameworks.Count > 1 ? $" · {string.Join(", ", hit.TargetFrameworks)}" : string.Empty;
        var via = hit.Via is null ? string.Empty : $" via {hit.Via}";
        return $"- {DisplayPath.Location(root, hit.FilePath, hit.Line)} · {hit.Kind}{via}{frameworks} · {hit.Snippet}{mark?.Invoke(hit.FilePath)}";
    }

    private static string Frameworks(SymbolCandidate candidate, WorkspaceSnapshot snapshot)
    {
        var frameworks = candidate.Variants
            .Select(v => snapshot.Projects.Get(v.ProjectId)?.TargetFramework)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return frameworks.Count > 1 ? $" · {string.Join(", ", frameworks)}" : string.Empty;
    }
}
