using System.Text.RegularExpressions;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Engine.Refactoring;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Farol.Engine.Navigation;

/// <summary>One declaration of a symbol in one Roslyn project (a multi-targeted project yields one per target framework).</summary>
public sealed record SymbolVariant(ISymbol Symbol, ProjectId? ProjectId);

/// <summary>A distinct symbol, identified by its documentation comment ID, with every target-framework variant.</summary>
public sealed record SymbolCandidate(string Id, IReadOnlyList<SymbolVariant> Variants)
{
    public ISymbol Symbol => Variants[0].Symbol;
}

/// <summary>
/// Resolves how agents refer to symbols — a name, a dotted name, a documentation comment ID or
/// "path:line[:column]" or "path:text" — into candidates. Several candidates are an answer, not an error.
/// </summary>
public static partial class SymbolLocator
{
    /// <summary>Resolves a reference whose "path:line" form, if it has one, is relative to <paramref name="rootDirectory"/>.</summary>
    public static Task<IReadOnlyList<SymbolCandidate>> ResolveAsync(
        WorkspaceSnapshot snapshot, string rootDirectory, string reference, CancellationToken cancellationToken) =>
        ResolveAsync(snapshot, path => PathSandbox.FullPath(path, rootDirectory), reference, cancellationToken);

    /// <summary>
    /// Resolves a reference. <paramref name="resolvePath"/> turns the path of the "path:line" form into a full path,
    /// and refuses it, before anything is read, when the caller may not read it.
    /// </summary>
    public static async Task<IReadOnlyList<SymbolCandidate>> ResolveAsync(
        WorkspaceSnapshot snapshot, Func<string, string> resolvePath, string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resolvePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var text = reference.Trim();
        IReadOnlyList<ISymbol> symbols;
        if (DocumentationId().IsMatch(text))
        {
            symbols = await FromDocumentationIdAsync(snapshot.Solution, SymbolFormatter.NormalizeId(text), cancellationToken);
        }
        else if (TryParseLocation(text, out var path, out var line, out var column))
        {
            symbols = await FromLocationAsync(snapshot, resolvePath(path), path, line, column, cancellationToken);
        }
        else if (TextPosition().Match(text) is { Success: true } position)
        {
            path = position.Groups["path"].Value;
            symbols = await FromTextAsync(snapshot, resolvePath(path), path, position.Groups["text"].Value, cancellationToken);
        }
        else if (MarkupText().Match(text) is { Success: true } markup)
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"'{markup.Groups["path"].Value}' is markup: a symbol is found by its text only in .cs and .vb files.",
                "Pass the symbol's name, or a position in its code-behind (path/Page.aspx.cs:42).");
        }
        else
        {
            symbols = await FromNameAsync(snapshot.Solution, text, cancellationToken);
        }

        return await GroupAsync(snapshot, symbols, cancellationToken);
    }

    /// <summary>The file of a "path:line[:column]" or "path:text" reference, as given; null for any other form.</summary>
    public static string? LocationPath(string? reference)
    {
        var text = reference?.Trim();
        return text is null || DocumentationId().IsMatch(text) ? null
            : TryParseLocation(text, out var path, out _, out _) ? path
            : TextPosition().Match(text) is { Success: true } match ? match.Groups["path"].Value
            : null;
    }

    /// <summary>Whether a reference is "path:text", which only the loaded sources can resolve: the index has no syntax.</summary>
    public static bool IsTextPosition(string reference) =>
        LocationPath(reference) is not null && !Location().IsMatch(reference.Trim());

    /// <summary>The parts of a "path:line[:column]" or "path:text" reference; null for any other form.</summary>
    internal static (string Path, int Line, int? Column, string? Text)? Position(string reference) =>
        DocumentationId().IsMatch(reference) ? null
        : TryParseLocation(reference, out var path, out var line, out var column) ? (path, line, column, null)
        : TextPosition().Match(reference) is { Success: true } match ? (match.Groups["path"].Value, 0, null, match.Groups["text"].Value)
        : null;

    /// <summary>Recognizes the "path:line[:column]" form.</summary>
    private static bool TryParseLocation(string reference, out string path, out int line, out int? column)
    {
        if (Location().Match(reference) is { Success: true } match)
        {
            path = match.Groups["path"].Value;
            line = int.Parse(match.Groups["line"].ValueSpan, System.Globalization.CultureInfo.InvariantCulture);
            column = match.Groups["column"].Success ? int.Parse(match.Groups["column"].ValueSpan, System.Globalization.CultureInfo.InvariantCulture) : null;
            return true;
        }

        path = string.Empty;
        line = 0;
        column = null;
        return false;
    }

    /// <summary>Groups symbols by ID and adds the variants from other target frameworks of the same project files.</summary>
    public static async Task<IReadOnlyList<SymbolCandidate>> GroupAsync(WorkspaceSnapshot snapshot, IEnumerable<ISymbol> symbols, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var solution = snapshot.Solution;
        var candidates = new List<SymbolCandidate>();
        foreach (var group in symbols.GroupBy(SymbolFormatter.Id, StringComparer.Ordinal))
        {
            var variants = new List<SymbolVariant>();
            foreach (var symbol in group)
            {
                variants.Add(new SymbolVariant(symbol, ProjectOf(solution, symbol)));
            }

            await AddSiblingVariantsAsync(snapshot, group.Key, variants, cancellationToken);
            candidates.Add(new SymbolCandidate(group.Key, variants.DistinctBy(v => v.ProjectId).ToList()));
        }

        return candidates;
    }

    private static async Task<IReadOnlyList<ISymbol>> FromNameAsync(Solution solution, string text, CancellationToken cancellationToken)
    {
        // "Type.Member(int)" → name "Member", qualifier ["Type"]; parameter lists are ignored (overloads come back as candidates).
        var withoutParameters = text.Split('(')[0];
        var segments = withoutParameters.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return [];
        }

        var name = segments[^1];
        var qualifier = segments[..^1];
        bool Matches(ISymbol symbol) => qualifier.Length == 0 || EndsWithQualifier(symbol, qualifier);

        var found = (await SymbolFinder.FindSourceDeclarationsAsync(solution, name, ignoreCase: false, SymbolFilter.TypeAndMember, cancellationToken)).Where(Matches).ToList();
        if (found.Count == 0)
        {
            found = [.. (await SymbolFinder.FindSourceDeclarationsAsync(solution, name, ignoreCase: true, SymbolFilter.TypeAndMember, cancellationToken)).Where(Matches)];
        }

        if (found.Count > 0)
        {
            return found;
        }

        // References first: finding a name in generated code compiles every project that has a generator.
        var referenced = await FromReferencesAsync(solution, name, qualifier, cancellationToken);
        if (referenced.Any(s => s.Name.Equals(name, StringComparison.Ordinal)))
        {
            return referenced;
        }

        var generated = await FromGeneratedCodeAsync(solution, name, Matches, cancellationToken);
        return referenced.Count == 0 || generated.Any(s => s.Name.Equals(name, StringComparison.Ordinal)) ? generated : referenced;
    }

    /// <summary>
    /// Declarations that only a source generator's output has, exact case first: the declaration index covers the files of
    /// a project, and what a generator writes from its compilation is not one.
    /// </summary>
    private static async Task<IReadOnlyList<ISymbol>> FromGeneratedCodeAsync(Solution solution, string name, Func<ISymbol, bool> matches, CancellationToken cancellationToken)
    {
        var perProject = await Task.WhenAll(solution.Projects.Select(project => Task.Run(
            async () => (await project.GetSourceGeneratedDocumentsAsync(cancellationToken)).Any() && await project.GetCompilationAsync(cancellationToken) is { } compilation
                ? compilation.GetSymbolsWithName(n => n.Equals(name, StringComparison.OrdinalIgnoreCase), SymbolFilter.TypeAndMember, cancellationToken).Where(matches).ToList()
                : [],
            cancellationToken)));
        var found = perProject.SelectMany(s => s).ToList();
        var exact = found.Where(s => s.Name.Equals(name, StringComparison.Ordinal)).ToList();
        return exact.Count > 0 ? exact : found;
    }

    /// <summary>
    /// Types and members of packages and the framework, which no source declares, exact case first. The declaration index
    /// of a project's references holds types only, so a member is looked up in the types its qualifier names. One symbol
    /// per ID: projects that target different frameworks reference different builds of an assembly, and the first one
    /// found stands for them all.
    /// </summary>
    private static async Task<IReadOnlyList<ISymbol>> FromReferencesAsync(Solution solution, string name, string[] qualifier, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, ISymbol>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            foreach (var type in await ReferencedTypesAsync(project, name, qualifier, cancellationToken))
            {
                found.TryAdd(SymbolFormatter.Id(type), type);
            }

            if (qualifier.Length == 0)
            {
                continue;
            }

            foreach (var type in await ReferencedTypesAsync(project, qualifier[^1], qualifier[..^1], cancellationToken))
            {
                foreach (var member in type.GetMembers().Where(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    found.TryAdd(SymbolFormatter.Id(member), member);
                }
            }
        }

        var exact = found.Values.Where(s => s.Name.Equals(name, StringComparison.Ordinal)).ToList();
        return exact.Count > 0 ? exact : [.. found.Values];
    }

    private static async Task<IEnumerable<INamedTypeSymbol>> ReferencedTypesAsync(Project project, string name, string[] qualifier, CancellationToken cancellationToken) =>
        (await SymbolFinder.FindDeclarationsAsync(project, name, ignoreCase: true, SymbolFilter.Type, cancellationToken))
            .OfType<INamedTypeSymbol>()
            .Where(t => t.Locations.Any(l => l.IsInMetadata) && EndsWithQualifier(t, qualifier));

    private static bool EndsWithQualifier(ISymbol symbol, string[] qualifier)
    {
        var containers = new List<string>();
        for (var container = symbol.ContainingSymbol; container is not null and not INamespaceSymbol { IsGlobalNamespace: true }; container = container.ContainingSymbol)
        {
            containers.Insert(0, container.Name);
        }

        return containers.Count >= qualifier.Length
            && containers.Skip(containers.Count - qualifier.Length).SequenceEqual(qualifier, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<IReadOnlyList<ISymbol>> FromDocumentationIdAsync(Solution solution, string id, CancellationToken cancellationToken)
    {
        // Fast path: the declaration index finds the name without compiling every project.
        var name = SimpleNameFromDocumentationId(id);
        var indexed = (await SymbolFinder.FindSourceDeclarationsAsync(solution, name, ignoreCase: false, SymbolFilter.TypeAndMember, cancellationToken))
            .Where(s => SymbolFormatter.Id(s) == id)
            .ToList();
        if (indexed.Count > 0)
        {
            return indexed;
        }

        // Constructors, operators and external (metadata) symbols: resolve against each compilation.
        var external = new List<ISymbol>();
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync(cancellationToken);
            if (compilation is null)
            {
                continue;
            }

            foreach (var symbol in DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation))
            {
                if (SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly))
                {
                    indexed.Add(symbol);
                }
                else if (external.Count == 0)
                {
                    external.Add(symbol);
                }
            }
        }

        return indexed.Count > 0 ? indexed : external;
    }

    private static async Task<IReadOnlyList<ISymbol>> FromLocationAsync(
        WorkspaceSnapshot snapshot, string fullPath, string path, int line, int? column, CancellationToken cancellationToken)
    {
        var document = snapshot.Solution.GetDocument(SourceDocuments.Find(snapshot, fullPath, path)[0])!;
        var text = await document.GetTextAsync(cancellationToken);
        if (line < 1 || line > text.Lines.Count)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"Line {line} is outside '{path}' ({text.Lines.Count} lines).");
        }

        var span = text.Lines[line - 1].Span;
        if (column is { } c)
        {
            var position = span.Start + Math.Clamp(c - 1, 0, span.Length);
            return await SymbolFinder.FindSymbolAtPositionAsync(document, position, cancellationToken) is { } atColumn ? [atColumn] : [];
        }

        // No column: prefer what the line declares; otherwise the first meaningful symbol it references.
        var root = await document.GetSyntaxRootAsync(cancellationToken);
        var model = await document.GetSemanticModelAsync(cancellationToken);
        var declared = root!.DescendantNodes(span)
            .Where(n => span.Contains(n.SpanStart))
            .Select(n => model!.GetDeclaredSymbol(n, cancellationToken))
            .OfType<ISymbol>()
            .FirstOrDefault(s => s is INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol);
        if (declared is not null)
        {
            return [declared];
        }

        foreach (var token in root.DescendantTokens(span).Where(t => t.Text.Length > 0 && (char.IsLetter(t.Text[0]) || t.Text[0] == '_')))
        {
            var symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, token.SpanStart, cancellationToken);
            if (symbol is not null and not ITypeSymbol { SpecialType: not SpecialType.None } and not INamespaceSymbol)
            {
                return [symbol];
            }
        }

        return [];
    }

    /// <summary>The symbol of the identifier the one match of a text starts on, as "path:line:column" there would give.</summary>
    private static async Task<IReadOnlyList<ISymbol>> FromTextAsync(
        WorkspaceSnapshot snapshot, string fullPath, string path, string text, CancellationToken cancellationToken)
    {
        string? refusal = null;
        var unbound = false;

        // One document per target framework: code that #if leaves out of one is code in another.
        foreach (var id in SourceDocuments.Find(snapshot, fullPath, path))
        {
            var document = snapshot.Solution.GetDocument(id)!;
            var span = TextSelection.Find(await document.GetTextAsync(cancellationToken), text, startLine: null, document.Project.Language, path, TextSelectionHints.Symbol);
            var root = await document.GetSyntaxRootAsync(cancellationToken);
            if (TextSelection.NoIdentifierAt(root!, span) is { } reason)
            {
                // Where the code is compiled, the reason is the text's own.
                refusal = refusal is null or TextSelection.LeftOut ? reason : refusal;
                continue;
            }

            if (await SymbolFinder.FindSymbolAtPositionAsync(document, span.Start, cancellationToken) is { } symbol)
            {
                return [symbol];
            }

            unbound = true;
        }

        if (unbound)
        {
            return [];
        }

        throw new FarolException(
            ErrorCodes.InvalidArgument,
            $"The text `{TextSelection.Excerpt(text)}` in {path} {refusal}, so it names no symbol.",
            "Start the text with the name of the symbol, as the file writes it, or pass path:line:column.");
    }

    private static async Task AddSiblingVariantsAsync(WorkspaceSnapshot snapshot, string id, List<SymbolVariant> variants, CancellationToken cancellationToken)
    {
        var solution = snapshot.Solution;
        var known = variants.Select(v => v.ProjectId).OfType<ProjectId>().ToHashSet();
        var files = known.Select(p => snapshot.Projects.Get(p)?.FilePath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects.Where(p => p.FilePath is not null && files.Contains(p.FilePath) && !known.Contains(p.Id)))
        {
            var compilation = await project.GetCompilationAsync(cancellationToken);
            var sibling = compilation is null
                ? null
                : DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation)
                    .FirstOrDefault(s => SymbolEqualityComparer.Default.Equals(s.ContainingAssembly, compilation.Assembly));
            if (sibling is not null)
            {
                variants.Add(new SymbolVariant(sibling, project.Id));
            }
        }
    }

    private static ProjectId? ProjectOf(Solution solution, ISymbol symbol) =>
        symbol.ContainingAssembly is { } assembly ? solution.GetProject(assembly)?.Id : null;

    private static string SimpleNameFromDocumentationId(string id)
    {
        var body = id[2..].Split('(')[0];
        var name = body[(body.LastIndexOf('.') + 1)..];
        var arity = name.IndexOf('`', StringComparison.Ordinal);
        return arity >= 0 ? name[..arity] : name;
    }

    // "F:\src\A.cs:12" is a path on drive F, not the ID of a field: no ID has a slash right after the colon.
    [GeneratedRegex(@"^[TMPFEN]:(?![\\/])\S+$")]
    private static partial Regex DocumentationId();

    [GeneratedRegex(@"^(?<path>.+?\.(cs|vb)):(?<line>\d+)(:(?<column>\d+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Location();

    [GeneratedRegex(@"^(?<path>[^\r\n]+?\.(cs|vb)):(?<text>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TextPosition();

    // "Default.aspx:12" is left to fail as a name, as before: only a text is told apart from a line here.
    [GeneratedRegex(@"^(?<path>[^\r\n]+?\.(aspx|ascx|master|asmx|svc|ashx|asax|xaml|cshtml|vbhtml|razor)):(?!\d+(:\d+)?$).+$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MarkupText();
}
