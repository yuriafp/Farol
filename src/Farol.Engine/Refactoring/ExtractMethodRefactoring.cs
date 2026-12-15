using System.Text;
using Farol.Core;
using Farol.Engine.CodeActions;
using Farol.Engine.Navigation;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharpSyntaxFactory = Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Farol.Engine.Refactoring;

/// <summary>A refactoring computed on a snapshot: its title, the file edits, the files it moves, and what it left as is.</summary>
public sealed record RefactoringResult(string Title, CodeActionChanges Changes, IReadOnlyList<SourceMove> Moves, IReadOnlyList<string> Notes)
{
    /// <summary>New source files of classic projects, with the project file the change makes list them.</summary>
    public IReadOnlyList<(string Path, string ProjectFile)> Added { get; init; } = [];
}

/// <summary>
/// Extract method: Roslyn's extract-method provider on whole lines of statements, then <see cref="Renamer"/> from the
/// name it generates to the requested one.
/// </summary>
public static class ExtractMethodRefactoring
{
    public static Task<RefactoringResult> ComputeAsync(WorkspaceSnapshot snapshot, Document document, int startLine, int endLine, string name, string displayPath, CancellationToken cancellationToken) =>
        ComputeAsync(snapshot, document, null, startLine, endLine, name, displayPath, cancellationToken);

    /// <summary>
    /// Extracts the code given by <paramref name="text"/> (spec 005: an expression or whole statements, found with
    /// flexible whitespace, the occurrence on <paramref name="startLine"/> when there are several), or else the whole
    /// statements of lines <paramref name="startLine"/>–<paramref name="endLine"/>.
    /// </summary>
    public static async Task<RefactoringResult> ComputeAsync(WorkspaceSnapshot snapshot, Document document, string? text, int? startLine, int? endLine, string name, string displayPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(document);

        var source = await document.GetTextAsync(cancellationToken);
        var root = await document.GetSyntaxRootAsync(cancellationToken);
        var model = await document.GetSemanticModelAsync(cancellationToken);
        TextSpan span;
        string what;
        if (text is not null)
        {
            if (endLine is not null)
            {
                throw new FarolException(ErrorCodes.InvalidArgument, "Pass 'text' or a line range, not both: endLine goes with startLine alone.", "With 'text', startLine only picks the occurrence that starts on that line.");
            }

            span = TextSelection.Find(source, text, startLine, document.Project.Language, displayPath);
            if (root is not null)
            {
                TextSelection.EnsureExtractable(root, span, displayPath);
            }

            what = $"`{TextSelection.Excerpt(source.ToString(span))}` on line {source.Lines.GetLineFromPosition(span.Start).LineNumber + 1} of {displayPath}";
        }
        else
        {
            if (startLine is not { } first || endLine is not { } last)
            {
                throw new FarolException(ErrorCodes.InvalidArgument, "Pass the code to extract as 'text', or startLine and endLine.", "'text' is the code as the file writes it: an expression or whole statements.");
            }

            if (first < 1 || last < first || last > source.Lines.Count)
            {
                throw new FarolException(
                    ErrorCodes.InvalidArgument,
                    $"Lines {first}–{last} are not a range of {displayPath}, which has {source.Lines.Count} lines.",
                    "Pass startLine ≤ endLine within the file, as dotnet_outline or dotnet_symbol report them.");
            }

            span = Trimmed(source, TextSpan.FromBounds(source.Lines[first - 1].Start, source.Lines[last - 1].End));
            what = $"lines {first}–{last} of {displayPath}";
        }

        var container = root is null || model is null ? null : Container(model, root.FindNode(span, getInnermostNodeForTie: true), cancellationToken);
        if (container is null)
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"{Capitalized(what)} {(text is null ? "are" : "is")} not inside a method, property or constructor body.",
                "Pass code of one member's body.");
        }

        name = (name ?? string.Empty).Trim();
        RenameRefactoring.ValidateName(snapshot.Solution, container, name);
        var comparison = document.Project.Language == LanguageNames.VisualBasic ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (container.ContainingType?.GetMembers().FirstOrDefault(m => string.Equals(m.Name, name, comparison)) is { } existing)
        {
            throw new FarolException(
                ErrorCodes.Conflict,
                $"'{name}' already exists in {container.ContainingType.ToDisplayString(SymbolFormatter.Signature)}: {SymbolFormatter.Display(existing)}. Nothing was written.",
                "Pick another name.");
        }

        var action = await ExtractActionAsync(document, span, cancellationToken)
            ?? throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"Roslyn cannot extract {what} into a method{(document.Project.Language == LanguageNames.VisualBasic ? " (Visual Basic)" : string.Empty)}: it must be a whole expression, or whole statements of one block without a return of only some paths or a jump out of it.",
                "Pass a whole expression or whole statements; dotnet_code_actions on one line lists what Roslyn offers there.");

        var operations = await action.GetOperationsAsync(cancellationToken);
        if (operations.OfType<ApplyChangesOperation>().FirstOrDefault()?.ChangedSolution is not { } extracted)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"Roslyn's extract method changed no file for {what}.");
        }

        var renamed = await AmongMethodsAsync(document.Id, await RenameGeneratedAsync(document, extracted, name, cancellationToken), name, cancellationToken);
        var encoding = source.Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var changes = await CodeActionEditor.ComputeAsync(snapshot, renamed, encoding, cancellationToken);
        return new RefactoringResult($"extract {what} into {name}", changes, [], []);
    }

    // The member whose body holds the range: a method, an accessor, a constructor, a local function's owner.
    private static ISymbol? Container(SemanticModel model, SyntaxNode node, CancellationToken cancellationToken)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (model.GetDeclaredSymbol(current, cancellationToken) is { } declared and (IMethodSymbol { MethodKind: not MethodKind.LocalFunction and not MethodKind.AnonymousFunction } or IPropertySymbol or IEventSymbol))
            {
                return declared is IMethodSymbol { AssociatedSymbol: { } owner } ? owner : declared;
            }
        }

        return null;
    }

    private static async Task<CodeAction?> ExtractActionAsync(Document document, TextSpan span, CancellationToken cancellationToken)
    {
        foreach (var provider in CodeActionProviders.RefactoringsFor(document.Project.Language).Where(p => p.GetType().Name.Contains("ExtractMethod", StringComparison.Ordinal)))
        {
            var actions = new List<CodeAction>();
            try
            {
                await provider.ComputeRefactoringsAsync(new CodeRefactoringContext(document, span, actions.Add, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // A provider that fails outside Visual Studio only means the range cannot be extracted.
            catch (Exception)
#pragma warning restore CA1031
            {
                continue;
            }

            if (actions.SelectMany(Leaves).FirstOrDefault(a => a is not CodeActionWithOptions && a.Title.StartsWith("Extract method", StringComparison.OrdinalIgnoreCase)) is { } extract)
            {
                return extract;
            }
        }

        return null;
    }

    private static IEnumerable<CodeAction> Leaves(CodeAction action) =>
        action.NestedActions.IsDefaultOrEmpty ? [action] : action.NestedActions.SelectMany(Leaves);

    /// <summary>The method the provider added (the one declared in the document now that was not before), renamed to <paramref name="name"/>.</summary>
    private static async Task<Solution> RenameGeneratedAsync(Document original, Solution extracted, string name, CancellationToken cancellationToken)
    {
        var before = await DeclaredAsync(original, cancellationToken);
        if (extracted.GetDocument(original.Id) is not { } changed)
        {
            return extracted;
        }

        var after = await DeclaredWithKeysAsync(changed, cancellationToken);
        var added = after.Where(a => !before.Contains(a.Key)).ToList();
        if (added.Count != 1)
        {
            return extracted;
        }

        var generated = added[0].Symbol;
        return string.Equals(generated.Name, name, StringComparison.Ordinal)
            ? extracted
            : await Renamer.RenameSymbolAsync(extracted, generated, new SymbolRenameOptions(), name, cancellationToken);
    }

    /// <summary>
    /// Roslyn puts the new method right after the member it came from. When that member is a property, a field or a
    /// constructor followed by more of them, the method lands among them, which the usual member order (StyleCop's
    /// SA1201, an error in projects that treat its warnings so) forbids: in C#, it moves after the type's last method.
    /// </summary>
    private static async Task<Solution> AmongMethodsAsync(DocumentId id, Solution solution, string name, CancellationToken cancellationToken)
    {
        if (solution.GetDocument(id) is not { } document || document.Project.Language != LanguageNames.CSharp
            || await document.GetSyntaxRootAsync(cancellationToken) is not { } root)
        {
            return solution;
        }

        var methods = root.DescendantNodes().OfType<CS.MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == name).ToList();
        if (methods is not [{ Parent: CS.TypeDeclarationSyntax type } method])
        {
            return solution;
        }

        var members = type.Members;
        var index = members.IndexOf(method);
        if (index + 1 >= members.Count || !BeforeMethods(members[index + 1]))
        {
            return solution;
        }

        var anchor = members.Skip(index + 1).LastOrDefault(m => m is CS.MethodDeclarationSyntax)
            ?? members.Skip(index + 1).Last(BeforeMethods);
        var lineBreak = (await document.GetTextAsync(cancellationToken)).ToString().Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var indentation = method.GetLeadingTrivia().LastOrDefault(t => t.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.WhitespaceTrivia));
        var moved = method.WithLeadingTrivia(CSharpSyntaxFactory.EndOfLine(lineBreak), indentation);
        var tracked = type.TrackNodes(method, anchor);
        tracked = tracked.RemoveNode(tracked.GetCurrentNode(method)!, SyntaxRemoveOptions.KeepNoTrivia)!;
        tracked = tracked.InsertNodesAfter(tracked.GetCurrentNode(anchor)!, [moved]);
        return solution.WithDocumentSyntaxRoot(id, root.ReplaceNode(type, tracked));
    }

    // The members StyleCop orders before methods.
    private static bool BeforeMethods(CS.MemberDeclarationSyntax member) =>
        member is CS.FieldDeclarationSyntax or CS.ConstructorDeclarationSyntax or CS.DestructorDeclarationSyntax or CS.DelegateDeclarationSyntax
            or CS.EventDeclarationSyntax or CS.EventFieldDeclarationSyntax or CS.PropertyDeclarationSyntax or CS.IndexerDeclarationSyntax;

    private static async Task<List<(ISymbol Symbol, string Key)>> DeclaredWithKeysAsync(Document document, CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken);
        var model = await document.GetSemanticModelAsync(cancellationToken);
        if (root is null || model is null)
        {
            return [];
        }

        return [.. root.DescendantNodes()
            .Select(n => model.GetDeclaredSymbol(n, cancellationToken))
            .OfType<IMethodSymbol>()
            .Where(m => m.MethodKind is MethodKind.Ordinary)
            .Distinct(SymbolEqualityComparer.Default)
            .Cast<IMethodSymbol>()
            .Select(m => ((ISymbol)m, Key(m)))];
    }

    private static async Task<HashSet<string>> DeclaredAsync(Document document, CancellationToken cancellationToken) =>
        [.. (await DeclaredWithKeysAsync(document, cancellationToken)).Select(d => d.Key)];

    private static string Key(ISymbol symbol) => SymbolFormatter.Id(symbol);

    private static string Capitalized(string text) => string.Concat(char.ToUpperInvariant(text[0]).ToString(), text.AsSpan(1));

    private static TextSpan Trimmed(SourceText text, TextSpan span)
    {
        var start = span.Start;
        var end = span.End;
        while (start < end && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        return TextSpan.FromBounds(start, end);
    }
}
