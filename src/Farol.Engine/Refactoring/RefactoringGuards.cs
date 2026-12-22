using Farol.Engine.CodeActions;
using Farol.Engine.Navigation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharp = Microsoft.CodeAnalysis.CSharp.CSharpExtensions;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;
using VisualBasic = Microsoft.CodeAnalysis.VisualBasic.VisualBasicExtensions;

namespace Farol.Engine.Refactoring;

/// <summary>
/// What Farol checks around Roslyn's inline and introduce refactorings (spec 006, slice 5). Roslyn moves code as it is
/// written, and moved code can compile and mean something else: a name binds to another symbol, <c>d / 2</c> on an
/// <c>int</c> argument divides integers, a value is read before it is written.
/// </summary>
internal static class RefactoringGuards
{
    private static readonly SymbolDisplayFormat TypeName = SymbolDisplayFormat.FullyQualifiedFormat;

    /// <summary>The actions one provider offers on a span, nested ones flattened with the title of their group.</summary>
    public static async Task<List<(string Group, CodeAction Action)>> ActionsAsync(string provider, Document document, TextSpan span, CancellationToken cancellationToken)
    {
        var offered = new List<CodeAction>();
        foreach (var candidate in CodeActionProviders.RefactoringsFor(document.Project.Language).Where(p => p.GetType().Name.Contains(provider, StringComparison.Ordinal)))
        {
            await candidate.ComputeRefactoringsAsync(new CodeRefactoringContext(document, span, offered.Add, cancellationToken));
        }

        return [.. offered.SelectMany(a => Leaves(a.Title, a))];
    }

    private static IEnumerable<(string Group, CodeAction Action)> Leaves(string group, CodeAction action) =>
        action.NestedActions.IsDefaultOrEmpty ? [(group, action)] : action.NestedActions.SelectMany(n => Leaves(action.Title, n));

    public static async Task<Solution?> ChangedAsync(CodeAction action, CancellationToken cancellationToken) =>
        (await action.GetOperationsAsync(cancellationToken)).OfType<ApplyChangesOperation>().FirstOrDefault()?.ChangedSolution;

    /// <summary>
    /// The solution without the project's other target frameworks. Roslyn's inline and introduce-parameter providers
    /// follow a parameter into the same file of those projects, where they throw or write it untranslated, so they work
    /// without them; <see cref="WithTextsAsync"/> brings the result back.
    /// </summary>
    public static Solution WithoutSiblings(Solution solution, Project project)
    {
        foreach (var sibling in solution.Projects.Where(p => p.Id != project.Id && p.FilePath is not null && string.Equals(p.FilePath, project.FilePath, StringComparison.OrdinalIgnoreCase)).Select(p => p.Id).ToList())
        {
            solution = solution.RemoveProject(sibling);
        }

        return solution;
    }

    /// <summary>The solution with the texts that changed between two versions of a copy of it.</summary>
    public static async Task<Solution> WithTextsAsync(Solution solution, Solution before, Solution after, CancellationToken cancellationToken)
    {
        foreach (var id in after.GetChanges(before).GetProjectChanges().SelectMany(p => p.GetChangedDocuments()).ToList())
        {
            solution = solution.WithDocumentText(id, await after.GetDocument(id)!.GetTextAsync(cancellationToken));
        }

        return solution;
    }

    /// <summary>
    /// The compiler errors a change adds to the documents it touches and to <paramref name="others"/>, in every target
    /// framework that compiles them.
    /// </summary>
    public static async Task<List<Diagnostic>> NewErrorsAsync(Solution before, Solution after, IEnumerable<DocumentId> others, CancellationToken cancellationToken)
    {
        var changed = after.GetChanges(before).GetProjectChanges().SelectMany(p => p.GetChangedDocuments()).ToList();
        var documents = changed.Concat(others).Concat(after.GetChanges(before).GetProjectChanges().SelectMany(p => p.GetAddedDocuments())).ToHashSet();
        foreach (var id in changed)
        {
            var text = await after.GetDocument(id)!.GetTextAsync(cancellationToken);
            foreach (var linked in before.GetDocument(id)!.GetLinkedDocumentIds().Where(l => !changed.Contains(l)))
            {
                after = after.WithDocumentText(linked, text);
                documents.Add(linked);
            }
        }

        var errors = new List<Diagnostic>();
        foreach (var id in documents)
        {
            var known = (before.GetDocument(id) is { } old ? await ErrorsAsync(old, cancellationToken) : []).GroupBy(Key).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var group in (await ErrorsAsync(after.GetDocument(id)!, cancellationToken)).GroupBy(Key))
            {
                errors.AddRange(group.Skip(known.GetValueOrDefault(group.Key)));
            }
        }

        return [.. errors.DistinctBy(e => (e.Id, e.Location.GetLineSpan().Path, e.Location.SourceSpan))];

        static string Key(Diagnostic diagnostic) => $"{diagnostic.Id} {diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static async Task<IEnumerable<Diagnostic>> ErrorsAsync(Document document, CancellationToken cancellationToken) =>
        await document.GetSemanticModelAsync(cancellationToken) is { } model
            ? model.GetDiagnostics(cancellationToken: cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)
            : [];

    public static string Describe(IReadOnlyList<Diagnostic> errors) =>
        string.Join("; ", errors.Take(3).Select(e => $"{e.Id} {e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}"))
        + (errors.Count > 3 ? $"; and {errors.Count - 3} more" : string.Empty);

    /// <summary>
    /// What the code of a node means: how many times it names each member and type, and applies each operator on which
    /// types. With <paramref name="exact"/>, a member counts as itself only, not as those it overrides or implements.
    /// It then counts the members that code runs without naming them too, such as the GetEnumerator of a foreach.
    /// Locals, a method's parameters, type parameters and namespaces are left out, as moving code replaces them.
    /// </summary>
    public static Dictionary<string, int> Meaning(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken, bool exact = false, Func<SyntaxNode, bool>? only = null)
    {
        var meaning = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var current in node.DescendantNodesAndSelf().Where(only ?? (_ => true)))
        {
            foreach (var key in MeaningOf(current, model, exact, cancellationToken).Concat(exact ? Unnamed(current, model, cancellationToken).OfType<ISymbol>().Select(Key) : []))
            {
                meaning[key] = meaning.GetValueOrDefault(key) + 1;
            }
        }

        return meaning;
    }

    /// <summary>Whether a node can run a member that its text does not name.</summary>
    public static bool RunsUnnamed(SyntaxNode node) => node is CS.CommonForEachStatementSyntax or VB.ForEachStatementSyntax or CS.AwaitExpressionSyntax or CS.AssignmentExpressionSyntax
        or CS.RecursivePatternSyntax or CS.InitializerExpressionSyntax or CS.QueryClauseSyntax or CS.SelectOrGroupClauseSyntax or CS.OrderingSyntax
        or CS.ElementAccessExpressionSyntax or CS.ElementBindingExpressionSyntax or CS.ImplicitElementAccessSyntax or VB.InvocationExpressionSyntax;

    private static IEnumerable<ISymbol?> Unnamed(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken)
    {
        switch (node)
        {
            case CS.CommonForEachStatementSyntax loop:
                var each = CSharp.GetForEachStatementInfo(model, loop);
                return [each.GetEnumeratorMethod, each.CurrentProperty, each.MoveNextMethod, .. loop is CS.ForEachVariableStatementSyntax parts ? Deconstructs(CSharp.GetDeconstructionInfo(model, parts)) : []];
            case VB.ForEachStatementSyntax loop:
                return [VisualBasic.GetForEachStatementInfo(model, loop).GetEnumeratorMethod];
            case CS.AwaitExpressionSyntax awaited:
                return [CSharp.GetAwaitExpressionInfo(model, awaited).GetAwaiterMethod];
            case CS.AssignmentExpressionSyntax { Left: CS.TupleExpressionSyntax or CS.DeclarationExpressionSyntax } assignment:
                return Deconstructs(CSharp.GetDeconstructionInfo(model, assignment));
            case CS.RecursivePatternSyntax { PositionalPatternClause: not null }:
                return [(model.GetOperation(node, cancellationToken) as Microsoft.CodeAnalysis.Operations.IRecursivePatternOperation)?.DeconstructSymbol];
            case CS.InitializerExpressionSyntax initializer when initializer.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.CollectionInitializerExpression):
                return initializer.Expressions.Select(e => CSharp.GetCollectionInitializerSymbolInfo(model, e, cancellationToken).Symbol);
            case CS.QueryClauseSyntax clause:
                var query = CSharp.GetQueryClauseInfo(model, clause, cancellationToken);
                return [query.CastInfo.Symbol, query.OperationInfo.Symbol];
            case CS.SelectOrGroupClauseSyntax or CS.OrderingSyntax or CS.ElementBindingExpressionSyntax or CS.ImplicitElementAccessSyntax:
                return [model.GetSymbolInfo(node, cancellationToken).Symbol];
            case VB.InvocationExpressionSyntax:
                return [model.GetSymbolInfo(node, cancellationToken).Symbol as IPropertySymbol];
            default:
                return [];
        }
    }

    private static IEnumerable<ISymbol?> Deconstructs(Microsoft.CodeAnalysis.CSharp.DeconstructionInfo info) =>
        [info.Method, .. info.Nested.IsDefaultOrEmpty ? [] : info.Nested.SelectMany(Deconstructs)];

    // A member also counts as the ones it overrides or implements: List<T>.Count where the code named
    // IReadOnlyCollection<T>.Count runs the same code.
    private static IEnumerable<string> MeaningOf(SyntaxNode node, SemanticModel model, bool exact, CancellationToken cancellationToken)
    {
        if (node is CS.BinaryExpressionSyntax or VB.BinaryExpressionSyntax)
        {
            var left = node is CS.BinaryExpressionSyntax cs ? cs.Left : (SyntaxNode)((VB.BinaryExpressionSyntax)node).Left;
            return [$"operator {node.RawKind} on {model.GetTypeInfo(left, cancellationToken).ConvertedType?.ToDisplayString(TypeName)} gives {model.GetTypeInfo(node, cancellationToken).Type?.ToDisplayString(TypeName)}"];
        }

        if (node is not (CS.SimpleNameSyntax or VB.SimpleNameSyntax or CS.BaseObjectCreationExpressionSyntax or VB.ObjectCreationExpressionSyntax
            or CS.ElementAccessExpressionSyntax or CS.PrefixUnaryExpressionSyntax or VB.UnaryExpressionSyntax)
            || model.GetSymbolInfo(node, cancellationToken).Symbol is not { } symbol)
        {
            return [];
        }

        if (IsPrimary(symbol))
        {
            return [$"parameter {SymbolFormatter.Id(symbol.ContainingType)}({symbol.Name})"];
        }

        if (symbol.Kind is not (SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event or SymbolKind.NamedType))
        {
            return [];
        }

        // What a generic method was inferred for: Describe(this) is another call once "this" is the base type.
        if (exact && symbol is IMethodSymbol { TypeArguments.Length: > 0 } generic && generic.TypeArguments.All(IsClosed))
        {
            return [Key(symbol), $"{Key(symbol)} of {string.Join(", ", generic.TypeArguments.Select(t => t.ToDisplayString()))}"];
        }

        return exact ? [Key(symbol)] : SameCode(symbol).Select(Key).Distinct(StringComparer.Ordinal);
    }

    private static bool IsClosed(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => false,
        IArrayTypeSymbol array => IsClosed(array.ElementType),
        INamedTypeSymbol named => named.TypeArguments.All(IsClosed),
        _ => true,
    };

    /// <summary>A primary constructor's parameter, which the type's members use as if it were a field.</summary>
    public static bool IsPrimary(ISymbol symbol) =>
        symbol is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } constructor }
        && constructor.DeclaringSyntaxReferences.Any(d => d.GetSyntax() is CS.TypeDeclarationSyntax);

    private static IEnumerable<ISymbol> SameCode(ISymbol symbol)
    {
        yield return symbol;
        for (var overridden = Overridden(symbol); overridden is not null; overridden = Overridden(overridden))
        {
            yield return overridden;
        }

        if (symbol.IsStatic || symbol.Kind is not (SymbolKind.Method or SymbolKind.Property) || symbol.ContainingType is not { TypeKind: TypeKind.Class or TypeKind.Struct } type)
        {
            yield break;
        }

        foreach (var member in type.AllInterfaces.SelectMany(i => i.GetMembers(symbol.Name)).Where(m => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), symbol)))
        {
            yield return member;
        }

        static ISymbol? Overridden(ISymbol member) => member switch
        {
            IMethodSymbol method => method.OverriddenMethod,
            IPropertySymbol property => property.OverriddenProperty,
            _ => null,
        };
    }

    public static string Key(ISymbol symbol) =>
        $"{symbol.Kind} {SymbolFormatter.Id((symbol is IMethodSymbol { ReducedFrom: { } from } ? from : symbol).OriginalDefinition)}";
}
