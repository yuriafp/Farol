using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace Farol.Engine.Diagnostics;

/// <summary>
/// The diagnostics of the load snapshot, computed per project or per file the first time a check needs them and
/// kept for as long as that load lives: a reload brings a new load solution, hence a fresh baseline.
/// </summary>
internal sealed class DiagnosticBaseline
{
    private static readonly ConditionalWeakTable<Solution, DiagnosticBaseline> Instances = new();

    private readonly Solution _loaded;
    private readonly ConcurrentDictionary<ProjectId, Lazy<Task<DiagnosticSet>>> _projects = new();
    private readonly ConcurrentDictionary<DocumentId, Lazy<Task<DiagnosticSet>>> _documents = new();
    private readonly ConcurrentDictionary<DocumentId, Lazy<Task<AnalyzerBaseline>>> _analyzerDocuments = new();

    private DiagnosticBaseline(Solution loaded)
    {
        _loaded = loaded;
    }

    public static DiagnosticBaseline For(Solution loaded) => Instances.GetValue(loaded, s => new DiagnosticBaseline(s));

    // Computed without the caller's token: the result is shared and stays valid, so a cancelled request must not poison it.
    // On the thread pool, so callers can compute the current diagnostics while the baseline's are computed.
    public Task<DiagnosticSet> ProjectAsync(ProjectId id, CancellationToken cancellationToken) =>
        _projects.GetOrAdd(id, key => new Lazy<Task<DiagnosticSet>>(() => Task.Run(() => ComputeAsync(_loaded.GetProject(key))))).Value.WaitAsync(cancellationToken);

    public Task<DiagnosticSet> DocumentAsync(DocumentId id, CancellationToken cancellationToken) =>
        _documents.GetOrAdd(id, key => new Lazy<Task<DiagnosticSet>>(() => Task.Run(async () => await ComputeAsync(_loaded.GetDocument(key) ?? await GeneratedAsync(key))))).Value.WaitAsync(cancellationToken);

    /// <summary>
    /// The analyzer diagnostics at load of files of one project, computed in one analyzer run for the files not known
    /// yet and kept for the load. A run where an analyzer failed or did not finish, or that threw, is dropped from the
    /// cache as soon as it ends: the next check tries again.
    /// </summary>
    public async Task<IReadOnlyDictionary<DocumentId, AnalyzerBaseline>> AnalyzerDocumentsAsync(ProjectId project, IReadOnlyList<DocumentId> ids, TimeSpan limit, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        var won = new List<DocumentId>();
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = new Lazy<Task<Dictionary<DocumentId, AnalyzerBaseline>>>(() => Task.Run(async () =>
        {
            // Another check may reach an entry of this call before the loop below ends: the batch waits for the full list.
            await registered.Task;
            return await ComputeAnalyzersAsync(project, [.. won], limit);
        }));
        var entries = new List<(DocumentId Id, Lazy<Task<AnalyzerBaseline>> Entry)>();
        try
        {
            foreach (var id in wanted)
            {
                var mine = Entry(id, async () => (await batch.Value)[id]);
                var entry = _analyzerDocuments.GetOrAdd(id, mine);
                if (ReferenceEquals(entry, mine))
                {
                    won.Add(id);
                }

                entries.Add((id, entry));
            }
        }
        finally
        {
            registered.TrySetResult();
        }

        // The batch starts only now, with the files this call registered; the others are already computing elsewhere.
        var results = await Task.WhenAll(entries.Select(e => e.Entry.Value)).WaitAsync(cancellationToken);
        return entries.Select((e, i) => (e.Id, Result: results[i])).ToDictionary(x => x.Id, x => x.Result);
    }

    private Lazy<Task<AnalyzerBaseline>> Entry(DocumentId id, Func<Task<AnalyzerBaseline>> compute)
    {
        Lazy<Task<AnalyzerBaseline>>? entry = null;
        entry = new Lazy<Task<AnalyzerBaseline>>(async () =>
        {
            try
            {
                var result = await compute();
                if (!result.Complete)
                {
                    _analyzerDocuments.TryRemove(new KeyValuePair<DocumentId, Lazy<Task<AnalyzerBaseline>>>(id, entry!));
                }

                return result;
            }
            catch
            {
                _analyzerDocuments.TryRemove(new KeyValuePair<DocumentId, Lazy<Task<AnalyzerBaseline>>>(id, entry!));
                throw;
            }
        });
        return entry;
    }

    private async Task<Dictionary<DocumentId, AnalyzerBaseline>> ComputeAnalyzersAsync(ProjectId id, List<DocumentId> ids, TimeSpan limit)
    {
        var none = new AnalyzerBaseline(DiagnosticSet.Empty, [], [], new HashSet<string>(StringComparer.Ordinal));
        var result = ids.ToDictionary(d => d, _ => none);
        if (_loaded.GetProject(id) is not { } project || await project.GetCompilationAsync() is not { } compilation)
        {
            return result;
        }

        var trees = new List<(DocumentId Id, SyntaxTree Tree)>();
        foreach (var documentId in ids)
        {
            if (project.GetDocument(documentId) is { } document && await document.GetSyntaxTreeAsync() is { } tree)
            {
                trees.Add((documentId, tree));
            }
        }

        var run = await AnalyzerDiagnostics.ForTreesAsync(project, compilation, [.. trees.Select(t => t.Tree)], limit, CancellationToken.None);
        foreach (var (documentId, tree) in trees)
        {
            result[documentId] = new AnalyzerBaseline(DiagnosticSet.From([.. run.Diagnostics.Where(d => d.Location.SourceTree == tree)]), run.Failures, run.Unfinished, run.Uncovered);
        }

        return result;
    }

    private async Task<Document?> GeneratedAsync(DocumentId id) =>
        _loaded.GetProject(id.ProjectId) is { } project ? await project.GetSourceGeneratedDocumentAsync(id) : null;

    private static async Task<DiagnosticSet> ComputeAsync(Project? project) =>
        project is null ? DiagnosticSet.Empty : DiagnosticSet.From(await CompilerDiagnostics.ForProjectAsync(project, CancellationToken.None));

    private static async Task<DiagnosticSet> ComputeAsync(Document? document) =>
        document is null ? DiagnosticSet.Empty : DiagnosticSet.From(await CompilerDiagnostics.ForDocumentAsync(document, CancellationToken.None));
}

/// <summary>Errors and warnings as the build reports them (severity overrides, #pragma and NoWarn applied).</summary>
internal static class CompilerDiagnostics
{
    public static async Task<ImmutableArray<Diagnostic>> ForProjectAsync(Project project, CancellationToken cancellationToken)
    {
        var compilation = await project.GetCompilationAsync(cancellationToken);
        return compilation is null ? [] : Reportable(compilation.GetDiagnostics(cancellationToken));
    }

    /// <summary>Syntax, declaration and member-body diagnostics located in one file.</summary>
    public static async Task<ImmutableArray<Diagnostic>> ForDocumentAsync(Document document, CancellationToken cancellationToken)
    {
        var model = await document.GetSemanticModelAsync(cancellationToken);
        return model is null ? [] : Reportable(model.GetDiagnostics(cancellationToken: cancellationToken));
    }

    public static ImmutableArray<Diagnostic> ForCompilation(Compilation? compilation, CancellationToken cancellationToken) =>
        compilation is null ? [] : Reportable(compilation.GetDiagnostics(cancellationToken));

    /// <summary>The diagnostics located in one file, bound against a given compilation of its project.</summary>
    public static ImmutableArray<Diagnostic> ForTree(Compilation? compilation, SyntaxTree? tree, CancellationToken cancellationToken) =>
        compilation is null || tree is null ? [] : Reportable(compilation.GetSemanticModel(tree).GetDiagnostics(cancellationToken: cancellationToken));

    private static ImmutableArray<Diagnostic> Reportable(ImmutableArray<Diagnostic> diagnostics) =>
        [.. diagnostics.Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning && !d.IsSuppressed)];
}

/// <summary>
/// Identifies a diagnostic across edits without its line number: id, file, message and the trimmed text of its
/// line. Inserting lines above a warning moves it without making it new; editing its own line does.
/// </summary>
internal readonly record struct DiagnosticFingerprint(string Id, string? FilePath, string Message, string LineText)
{
    public static DiagnosticFingerprint Of(Diagnostic diagnostic)
    {
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        if (diagnostic.Location.SourceTree is not { } tree)
        {
            return new DiagnosticFingerprint(diagnostic.Id, null, message, string.Empty);
        }

        var text = tree.GetText();
        var line = text.Lines.GetLineFromPosition(Math.Min(diagnostic.Location.SourceSpan.Start, text.Length));
        return new DiagnosticFingerprint(diagnostic.Id, tree.FilePath, message, line.ToString().Trim());
    }
}

/// <summary>
/// Changes Farol made since the load that a load diagnostic survives: file moves (its file is read as the new path),
/// lines its refactorings rewrote (its line is read as rewritten; the message must still match), and renames (its
/// message and line are read with the new name, whole words, in order).
/// </summary>
internal sealed record BaselineRewrites(IReadOnlyList<(string Old, string New)> Renames, IReadOnlyList<(string From, string To)> Moves)
{
    public IReadOnlyList<(string Path, string Old, string New)> LineEdits { get; init; } = [];

    public bool IsEmpty => Renames.Count == 0 && Moves.Count == 0 && LineEdits.Count == 0;

    public DiagnosticFingerprint Apply(DiagnosticFingerprint fingerprint)
    {
        var path = Moved(fingerprint.FilePath);
        return fingerprint with
        {
            FilePath = path,
            Message = Renamed(fingerprint.Message),
            LineText = Renamed(Rewritten(path, fingerprint.LineText)),
        };
    }

    private string Rewritten(string? path, string line)
    {
        foreach (var edit in LineEdits)
        {
            if (string.Equals(edit.Path, path, StringComparison.OrdinalIgnoreCase) && string.Equals(edit.Old, line, StringComparison.Ordinal))
            {
                line = edit.New;
            }
        }

        return line;
    }

    private string? Moved(string? path)
    {
        foreach (var (from, to) in Moves)
        {
            if (string.Equals(path, from, StringComparison.OrdinalIgnoreCase))
            {
                path = to;
            }
        }

        return path;
    }

    private string Renamed(string text) =>
        Renames.Aggregate(text, (current, rename) =>
            Regex.Replace(current, $@"(?<!\w){Regex.Escape(rename.Old)}(?!\w)", rename.New.Replace("$", "$$", StringComparison.Ordinal), RegexOptions.CultureInvariant));
}

/// <summary>A multiset of fingerprints: two identical warnings at load allow two identical warnings now.</summary>
internal sealed class DiagnosticSet
{
    public static readonly DiagnosticSet Empty = new([]);

    private readonly Dictionary<DiagnosticFingerprint, int> _counts;

    private DiagnosticSet(Dictionary<DiagnosticFingerprint, int> counts)
    {
        _counts = counts;
    }

    public static DiagnosticSet From(IEnumerable<Diagnostic> diagnostics)
    {
        var counts = new Dictionary<DiagnosticFingerprint, int>();
        foreach (var diagnostic in diagnostics)
        {
            var fingerprint = DiagnosticFingerprint.Of(diagnostic);
            counts[fingerprint] = counts.GetValueOrDefault(fingerprint) + 1;
        }

        return new DiagnosticSet(counts);
    }

    /// <summary>
    /// Splits <paramref name="current"/> into diagnostics this set does not account for and those it does; after
    /// renames and moves Farol applied, the set is read through them.
    /// </summary>
    public (List<Diagnostic> New, List<Diagnostic> Existing) Split(IEnumerable<Diagnostic> current, BaselineRewrites? rewrites = null)
    {
        var remaining = rewrites is null || rewrites.IsEmpty
            ? new Dictionary<DiagnosticFingerprint, int>(_counts)
            : _counts
                .GroupBy(c => rewrites.Apply(c.Key))
                .ToDictionary(g => g.Key, g => g.Sum(c => c.Value));
        var fresh = new List<Diagnostic>();
        var existing = new List<Diagnostic>();
        foreach (var diagnostic in current)
        {
            var fingerprint = DiagnosticFingerprint.Of(diagnostic);
            if (remaining.TryGetValue(fingerprint, out var count) && count > 0)
            {
                remaining[fingerprint] = count - 1;
                existing.Add(diagnostic);
            }
            else
            {
                fresh.Add(diagnostic);
            }
        }

        return (fresh, existing);
    }
}
