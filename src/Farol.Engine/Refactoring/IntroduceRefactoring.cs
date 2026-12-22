using System.Text;
using System.Text.RegularExpressions;
using Farol.Core;
using Farol.Engine.CodeActions;
using Farol.Engine.Markup;
using Farol.Engine.Navigation;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Farol.Engine.Refactoring;

/// <summary>What to introduce, and how: see <see cref="IntroduceRefactoring"/>.</summary>
public sealed record IntroduceRequest(string Text, int? StartLine, string Name, bool Parameter, bool AllOccurrences, bool Overload);

/// <summary>
/// Introduce variable and introduce parameter: Roslyn's providers on an expression given by its text, then
/// <see cref="Renamer"/> from the name they generate to the requested one. A change that would compile and mean
/// something else (a value read after a write, an expression that names other members at a call site) is refused.
/// </summary>
public static class IntroduceRefactoring
{
    private const string UseOverload = "Pass overload=true: the old signature stays and passes the expression, so no caller changes.";

    public static async Task<RefactoringResult> ComputeAsync(WorkspaceSnapshot snapshot, Document document, IntroduceRequest request, string displayPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(request);

        var source = await document.GetTextAsync(cancellationToken);
        var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        var span = TextSelection.Find(source, request.Text, request.StartLine, document.Project.Language, displayPath, TextSelectionHints.Introduce, sameMember: request.AllOccurrences ? position => root.FindToken(position).Parent is { } at ? MemberSyntax(at) : null : null);
        TextSelection.EnsureExtractable(root, span, displayPath);
        var what = $"`{TextSelection.Excerpt(source.ToString(span))}` on line {source.Lines.GetLineFromPosition(span.Start).LineNumber + 1} of {displayPath}";
        if (Expression(root, span) is not { } expression || MovedCode.OperationOf(expression, model, cancellationToken) is not { } operation)
        {
            throw Refused($"{what} is not an expression with a value.", "Pass one whole expression, e.g. order.Lines.Count; dotnet_extract_method takes statements.");
        }

        var name = (request.Name ?? string.Empty).Trim();
        var member = Member(model, span.Start, cancellationToken)
            ?? throw Refused($"{what} is not inside a method, property or constructor body.", "Pass an expression of one member's body.");
        RenameRefactoring.ValidateName(snapshot.Solution, member, name);
        var declaration = MemberSyntax(expression);
        if (Clash(declaration, name, document.Project.Language) is { } clash)
        {
            throw new FarolException(ErrorCodes.Conflict, $"'{name}' is already used in {SymbolFormatter.Display(member)}, on line {source.Lines.GetLineFromPosition(clash.SpanStart).LineNumber + 1}. Nothing was written.", "Pick another name.");
        }

        var moved = new MovedCode(operation);
        var notes = new List<string>();
        var changed = request.Parameter
            ? await ParameterAsync(snapshot, document, expression, member, name, what, request, moved, notes, cancellationToken)
            : await VariableAsync(document, expression, name, what, request, moved, notes, cancellationToken);
        if (await RefactoringGuards.NewErrorsAsync(snapshot.Solution, changed, [], cancellationToken) is { Count: > 0 } errors)
        {
            throw Refused($"Introducing {name} for {what} does not compile: {RefactoringGuards.Describe(errors)}.", request is { Parameter: true, Overload: false } ? UseOverload : "Change the code by hand.");
        }

        var encoding = source.Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var changes = await CodeActionEditor.ComputeAsync(snapshot, changed, encoding, cancellationToken);
        var kind = request.Parameter ? request.Overload ? "parameter (in a new overload)" : "parameter" : "variable";
        return new RefactoringResult($"introduce {kind} {name} for {what}{(request.AllOccurrences ? " (allOccurrences)" : string.Empty)}", changes, [], notes);
    }

    private static FarolException Refused(string message, string hint) => new(ErrorCodes.InvalidArgument, message, hint);

    private static SyntaxNode? Expression(SyntaxNode root, TextSpan span)
    {
        for (var node = root.FindNode(span, getInnermostNodeForTie: true); node is not null && node.Span == span; node = node.Parent)
        {
            if (node is CS.ExpressionSyntax or VB.ExpressionSyntax)
            {
                return node;
            }
        }

        return null;
    }

    // The method, constructor or accessor the position is in; lambdas belong to the member around them.
    private static IMethodSymbol? Member(SemanticModel model, int position, CancellationToken cancellationToken)
    {
        var symbol = model.GetEnclosingSymbol(position, cancellationToken);
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction })
        {
            symbol = symbol.ContainingSymbol;
        }

        return symbol as IMethodSymbol;
    }

    private static SyntaxNode MemberSyntax(SyntaxNode node) =>
        node.Ancestors().FirstOrDefault(a => a is CS.MemberDeclarationSyntax or VB.MethodBlockBaseSyntax) ?? node;

    // A name already used in the member as a simple name: a new local or parameter would hide it, or be hidden.
    private static SyntaxNode? Clash(SyntaxNode member, string name, string language)
    {
        var comparison = language == LanguageNames.VisualBasic ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return member.DescendantTokens()
            .Where(t => string.Equals(t.ValueText, name, comparison) && t.Parent is not (null or CS.LiteralExpressionSyntax or VB.LiteralExpressionSyntax))
            .Select(t => t.Parent!)
            .FirstOrDefault(p => p switch
            {
                CS.IdentifierNameSyntax { Parent: CS.MemberAccessExpressionSyntax access } => access.Name != p,
                CS.IdentifierNameSyntax { Parent: CS.MemberBindingExpressionSyntax or CS.NameColonSyntax or CS.NameEqualsSyntax } => false,
                VB.IdentifierNameSyntax { Parent: VB.MemberAccessExpressionSyntax access } => access.Name != p,
                VB.IdentifierNameSyntax { Parent: VB.NameColonEqualsSyntax } => false,
                CS.IdentifierNameSyntax or VB.IdentifierNameSyntax or CS.VariableDeclaratorSyntax or CS.ParameterSyntax or CS.SingleVariableDesignationSyntax or CS.ForEachStatementSyntax
                    or CS.CatchDeclarationSyntax or CS.LocalFunctionStatementSyntax or CS.FromClauseSyntax or CS.LetClauseSyntax or VB.ModifiedIdentifierSyntax => true,
                _ => false,
            });
    }

    private static async Task<Solution> RunAsync(string provider, Document document, TextSpan span, Func<(string Group, string Title), bool> wanted, Func<IReadOnlyList<string>, FarolException> none, string what, CancellationToken cancellationToken)
    {
        try
        {
            var actions = await RefactoringGuards.ActionsAsync(provider, document, span, cancellationToken);
            var action = actions.FirstOrDefault(a => wanted((a.Group, a.Action.Title))).Action;
            return action is not null && await RefactoringGuards.ChangedAsync(action, cancellationToken) is { } changed
                ? changed
                : throw none([.. actions.Select(a => a.Action.Title)]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FarolException)
        {
            throw;
        }
#pragma warning disable CA1031 // A provider that throws means the expression cannot be introduced; its message says why.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            throw Refused($"Roslyn fails on {what}: {ex.Message}", "Change the code by hand.");
        }
    }

    private static async Task<Solution> VariableAsync(Document document, SyntaxNode expression, string name, string what, IntroduceRequest request, MovedCode moved, List<string> notes, CancellationToken cancellationToken)
    {
        var occurrences = request.AllOccurrences ? " for all occurrences of" : " for '";
        var changed = await RunAsync(
            "IntroduceVariableCodeRefactoringProvider",
            document,
            expression.Span,
            a => a.Title.StartsWith("Introduce local" + occurrences, StringComparison.Ordinal) || a.Title.StartsWith("Introduce local constant" + occurrences, StringComparison.Ordinal),
            offered => Refused(
                $"Roslyn cannot put {what} in a local variable{(offered.Count > 0 ? $"; it offers: {string.Join(", ", offered.Take(4))}" : string.Empty)}.",
                "Pass an expression with a value inside a body, that is not already the whole value of a local."),
            what,
            cancellationToken);

        var before = await LocalsAsync(document, cancellationToken);
        var after = await LocalsAsync(changed.GetDocument(document.Id)!, cancellationToken);
        var added = after.Where(a => a.Value.Count > (before.TryGetValue(a.Key, out var known) ? known.Count : 0)).ToList();
        if (added is not [{ Value: { } locals }])
        {
            throw Refused($"Roslyn's change for {what} declares no single new local.", "Change the code by hand.");
        }

        // The new local is declared before the expression's place, so among equal names it is the first one not there before.
        var local = locals.Count == 1 ? locals[0] : locals.First(l => l.DeclaringSyntaxReferences[0].Span.Start >= MemberSyntax(expression).SpanStart);
        var changedDocument = changed.GetDocument(document.Id)!;
        var root = (await changedDocument.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await changedDocument.GetSemanticModelAsync(cancellationToken))!;
        var declarator = await local.DeclaringSyntaxReferences[0].GetSyntaxAsync(cancellationToken);
        var uses = root.DescendantNodes().Where(n => n is CS.IdentifierNameSyntax or VB.IdentifierNameSyntax)
            .Where(n => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(n, cancellationToken).Symbol, local)).ToList();
        if (MovedCode.BodyOf(declarator, model, cancellationToken) is { } body)
        {
            CheckMove(moved, body, declarator.Span.End, uses, MovedCode.DecidesALoop(expression), what, "the statement", request.AllOccurrences ? "Introduce one occurrence, without allOccurrences." : "Change the code by hand.", local.Name, name, notes);
        }

        // Roslyn declares the local in the innermost block with the expression, and replaces that block's occurrences only.
        var member = MemberSyntax(expression);
        var all = member.DescendantNodes().Count(n => n.RawKind == expression.RawKind && n.IsEquivalentTo(expression, topLevel: false));
        if (request.AllOccurrences && all > uses.Count)
        {
            notes.Add($"{uses.Count} of the member's {all} occurrences {(uses.Count == 1 ? "is" : "are")} replaced: the others are outside the block where {name} is declared. To cover them, write the declaration by hand in the block that holds them all");
        }

        return local.Name == name ? changed : await Renamer.RenameSymbolAsync(changed, local, new SymbolRenameOptions(), name, cancellationToken);
    }

    private static async Task<Dictionary<string, List<ILocalSymbol>>> LocalsAsync(Document document, CancellationToken cancellationToken)
    {
        var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        return root.DescendantNodes()
            .Where(n => n is CS.VariableDeclaratorSyntax or VB.ModifiedIdentifierSyntax)
            .Select(n => model.GetDeclaredSymbol(n, cancellationToken))
            .OfType<ILocalSymbol>()
            .GroupBy(l => l.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    }

    /// <summary>Refuses an expression that, computed at <paramref name="takenAt"/>, would give another value or fail where it did not run.</summary>
    private static void CheckMove(MovedCode moved, IOperation body, int takenAt, List<SyntaxNode> uses, bool decidesALoop, string what, string before, string hint, string generated, string name, List<string> notes)
    {
        if (moved.IsConstant || uses.Count == 0)
        {
            return;
        }

        var (write, maybe) = moved.ChangedBefore(body, takenAt, [.. uses.Select(u => u.Span)]);
        if (write is not null)
        {
            throw Refused($"{what} reads something that changes before the value is used (`{TextSelection.Excerpt(write.Syntax.ToString())}`): computed before {before}, it would keep the old value.", hint);
        }

        if (uses.Count > 1 && (moved.ChangesState || moved.IsFresh))
        {
            throw Refused($"{what} {(moved.ChangesState ? "changes something" : "gives another value")} each time it runs, and computed before {before} it would run once.", "Introduce one occurrence, without allOccurrences.");
        }

        // What the code reads before the use, it now reads after the expression has run.
        var passedBy = moved.IsImpureCode ? body.DescendantsAndSelf().Where(o => o.Syntax.SpanStart >= takenAt && o.Syntax.Span.End <= uses[0].SpanStart).ToList() : [];
        if (passedBy.Find(o => moved.On(o) == Effect.Certain) is { } read)
        {
            throw Refused($"{what} changes `{TextSelection.Excerpt(read.Syntax.ToString())}`, which is read before it: computed before {before}, it would change it first.", hint);
        }

        var crossings = uses.ConvertAll(u => MovedCode.Between(body, takenAt, u));
        if (crossings.Exists(c => c.HasFlag(Crossing.Repeated)) && ((decidesALoop && moved.IsCondition) || moved.IsImpureCode))
        {
            throw Refused($"{what} runs at every turn of a loop, and computed before {before} it would run once.", hint);
        }

        if (moved.CanFail && crossings.TrueForAll(c => c.HasFlag(Crossing.Conditional)))
        {
            throw Refused($"{what} runs only when the code before it lets it, and computed before {before} it would always run, and could fail.", hint);
        }

        if (maybe is not null)
        {
            var call = Regex.Replace(TextSelection.Excerpt(maybe.Syntax.ToString()), $@"\b{Regex.Escape(generated)}\b", name);
            notes.Add($"`{call}` now runs after the expression is computed: check that it changes nothing the expression reads");
        }
        else if (passedBy.Find(o => moved.On(o) == Effect.Maybe) is { } passed)
        {
            notes.Add($"`{TextSelection.Excerpt(passed.Syntax.ToString())}` is now read after the expression has run: check that it does not change it");
        }

        if (uses.Count > 1 && moved.IsCopy)
        {
            notes.Add($"the expression made {uses.Count} separate copies; {name} is one, shared: check that nothing changes it");
        }

        if (uses.Count > 1 && moved.IsImpureCode)
        {
            notes.Add($"the expression ran {uses.Count} times; {name} runs it once");
        }
    }

    private static async Task<Solution> ParameterAsync(WorkspaceSnapshot snapshot, Document document, SyntaxNode expression, IMethodSymbol method, string name, string what, IntroduceRequest request, MovedCode moved, List<string> notes, CancellationToken cancellationToken)
    {
        var solution = snapshot.Solution;
        var display = method.ToDisplayString(SymbolFormatter.Signature);
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor))
        {
            throw Refused($"{what} is in {(method.MethodKind == MethodKind.LocalFunction ? "a local function" : "a member that takes no new parameter")}.", "Pass an expression of a method's or constructor's own body.");
        }

        var inner = MovedCode.OperationOf(expression, (await document.GetSemanticModelAsync(cancellationToken))!, cancellationToken)!.DescendantsAndSelf()
            .FirstOrDefault(o => o is ILocalReferenceOperation || (o is IParameterReferenceOperation parameter && !SymbolEqualityComparer.Default.Equals(parameter.Parameter.ContainingSymbol, method) && !RefactoringGuards.IsPrimary(parameter.Parameter)));
        if (inner is not null)
        {
            throw Refused($"{what} uses {MovedCode.Name(inner)}, which exists only inside {display}.", "Pass an expression that uses only parameters and members, or introduce a variable (kind=variable).");
        }

        var callers = request.Overload ? [] : await CallersAsync(snapshot, method, display, notes, cancellationToken);
        var group = request.AllOccurrences ? "Introduce parameter for all occurrences of" : "Introduce parameter for '";
        var mode = request.Overload ? "into new overload" : "and update call sites directly";
        var alone = RefactoringGuards.WithoutSiblings(solution, document.Project);
        var changed = await RunAsync(
            "IntroduceParameterCodeRefactoringProvider",
            alone.GetDocument(document.Id)!,
            expression.Span,
            a => a.Group.StartsWith(group, StringComparison.Ordinal) && a.Title == mode,
            offered => offered.Contains("into new overload") && !request.Overload
                ? Refused($"The callers of {display} cannot write {what}: it uses the members of its own object.", UseOverload)
                : Refused($"Roslyn cannot make {what} a parameter of {display}.", "Pass an expression that uses only parameters and members, no locals."),
            what,
            cancellationToken);

        // The method that has the parameter: the one with the original's name and one parameter more.
        var changedDocument = changed.GetDocument(document.Id)!;
        var root = (await changedDocument.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await changedDocument.GetSemanticModelAsync(cancellationToken))!;
        var known = method.ContainingType.GetMembers(method.Name).Select(SymbolFormatter.Id).ToHashSet(StringComparer.Ordinal);
        var names = method.Parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var target = root.DescendantNodes()
            .Where(n => n is CS.BaseMethodDeclarationSyntax or VB.MethodBaseSyntax)
            .Select(n => model.GetDeclaredSymbol(n, cancellationToken)).OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.Name == method.Name && m.Parameters.Length == method.Parameters.Length + 1 && !known.Contains(SymbolFormatter.Id(m)));
        if (target?.Parameters.SingleOrDefault(p => !names.Contains(p.Name)) is not { } parameter)
        {
            throw new FarolException(ErrorCodes.Conflict, $"{display} with one more parameter clashes with an overload it already has. Nothing was written.", "Change the code by hand.");
        }

        var syntax = await target.DeclaringSyntaxReferences[0].GetSyntaxAsync(cancellationToken);
        var whole = syntax is VB.MethodBaseSyntax ? syntax.Parent! : syntax;
        var uses = whole.DescendantNodes().Where(n => n is CS.IdentifierNameSyntax or VB.IdentifierNameSyntax)
            .Where(n => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(n, cancellationToken).Symbol, parameter)).ToList();
        if (uses.Count > 0 && MovedCode.BodyOf(uses[0], model, cancellationToken) is { } body)
        {
            CheckMove(moved, body, whole.SpanStart, uses, MovedCode.DecidesALoop(expression), what, $"the call of {display}", "Introduce a variable instead (kind=variable), or change the code by hand.", parameter.Name, name, notes);
        }

        if (!request.Overload)
        {
            await CheckArgumentsAsync(document, expression, changed, callers, target, parameter, what, cancellationToken);
            if (await RefactoringGuards.NewErrorsAsync(solution, await RefactoringGuards.WithTextsAsync(solution, alone, changed, cancellationToken), callers, cancellationToken) is { Count: > 0 } errors)
            {
                throw Refused($"The callers of {display} cannot pass {what}: {RefactoringGuards.Describe(errors)}.", UseOverload);
            }

            if (method.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal)
            {
                notes.Add($"{display} is {(method.DeclaredAccessibility == Accessibility.Public ? "public" : "protected")}: code outside this solution that calls it no longer compiles");
            }
        }

        notes.Add($"the expression now runs before the call{(request.Overload ? ", in the old signature" : ", in the caller")}: check that nothing it reads changes in between");
        var named = parameter.Name == name ? changed : await Renamer.RenameSymbolAsync(changed, parameter, new SymbolRenameOptions(), name, cancellationToken);
        named = await WithTriviaAsync(document, expression, request.AllOccurrences, named, method.Parameters.Length + 1, name, cancellationToken);
        return await RefactoringGuards.WithTextsAsync(solution, alone, named, cancellationToken);
    }

    /// <summary>
    /// Roslyn writes the parameter's name without what stood around the expression: the indentation of an argument on its
    /// own line, a comment before it. Each use gets it back.
    /// </summary>
    private static async Task<Solution> WithTriviaAsync(Document original, SyntaxNode expression, bool all, Solution changed, int parameters, string name, CancellationToken cancellationToken)
    {
        List<SyntaxNode> replaced = all ? [.. MemberSyntax(expression).DescendantNodes().Where(n => n.RawKind == expression.RawKind && n.IsEquivalentTo(expression, topLevel: false))] : [expression];
        var document = changed.GetDocument(original.Id)!;
        var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        var uses = root.DescendantNodes().Where(n => n is CS.IdentifierNameSyntax or VB.IdentifierNameSyntax && n.GetFirstToken().ValueText == name)
            .Where(n => model.GetSymbolInfo(n, cancellationToken).Symbol is IParameterSymbol { ContainingSymbol: IMethodSymbol owner } used && used.Name == name && owner.Parameters.Length == parameters)
            .ToList();

        // Not every use stands for an occurrence (a local whose value was the expression goes too): the tokens around tell.
        var trivia = new Dictionary<SyntaxNode, SyntaxNode>();
        foreach (var use in uses)
        {
            if (replaced.FirstOrDefault(r => Around(r) == Around(use)) is { } occurrence)
            {
                replaced.Remove(occurrence);
                trivia[use] = occurrence;
            }
        }

        return document.WithSyntaxRoot(root.ReplaceNodes(trivia.Keys, (use, _) =>
            use.WithLeadingTrivia(trivia[use].GetLeadingTrivia()).WithTrailingTrivia(trivia[use].GetTrailingTrivia()))).Project.Solution;

        static (string Before, string After) Around(SyntaxNode node) => (node.GetFirstToken().GetPreviousToken().Text, node.GetLastToken().GetNextToken().Text);
    }

    /// <summary>The documents that call the method. A use the new parameter would break refuses the change.</summary>
    private static async Task<List<DocumentId>> CallersAsync(WorkspaceSnapshot snapshot, IMethodSymbol method, string display, List<string> notes, CancellationToken cancellationToken)
    {
        var solution = snapshot.Solution;
        var bound = method.ContainingType.TypeKind == TypeKind.Interface ? "is an interface member its types may implement"
            : method.OverriddenMethod is { } overridden ? $"overrides {SymbolFormatter.Display(overridden.OriginalDefinition)}"
            : ChangeSignatureRefactoring.Implemented(method) is { } implemented ? $"implements {SymbolFormatter.Display(implemented.OriginalDefinition)}"
            : (await SymbolFinder.FindOverridesAsync(method, solution, cancellationToken: cancellationToken)).FirstOrDefault() is { } derived ? $"is overridden by {SymbolFormatter.Display(derived)}"
            : null;
        if (bound is not null)
        {
            throw Refused($"{display} {bound}, so its parameters cannot change alone.", UseOverload);
        }

        if ((await MarkupIndex.GetAsync(snapshot, cancellationToken)).ReferencesTo(SymbolFormatter.Id(method)) is [var named, ..])
        {
            throw Refused($"{display} is named in markup, at {Path.GetFileName(named.FilePath)}:{named.Line}, which passes no new argument.", UseOverload);
        }

        var callers = new List<DocumentId>();
        var generatedUses = new GeneratedUses();
        foreach (var location in (await SymbolFinder.FindReferencesAsync(method, solution, cancellationToken)).SelectMany(r => r.Locations).Where(l => !generatedUses.Take(l.Document, l.Location.SourceSpan.Start)))
        {
            if (location.Document.Project.Language != method.Language)
            {
                throw Refused(
                    $"{display} is called from the other language, at {Path.GetFileName(location.Document.FilePath)}:{location.Location.GetLineSpan().StartLinePosition.Line + 1}: the expression is written in {(method.Language == LanguageNames.CSharp ? "C#" : "Visual Basic")}.",
                    UseOverload);
            }

            callers.Add(location.Document.Id);
        }

        generatedUses.AddNoteTo(notes);
        return [.. callers.Distinct()];
    }

    /// <summary>
    /// The expression pasted at each call must mean what it meant in the method: the same members, on the same object,
    /// and operators on the same types.
    /// </summary>
    private static async Task CheckArgumentsAsync(Document original, SyntaxNode expression, Solution changed, List<DocumentId> callers, IMethodSymbol target, IParameterSymbol parameter, string what, CancellationToken cancellationToken)
    {
        var originalModel = (await original.GetSemanticModelAsync(cancellationToken))!;
        var meaning = RefactoringGuards.Meaning(expression, originalModel, cancellationToken);
        var readParameters = MovedCode.OperationOf(expression, originalModel, cancellationToken)!.DescendantsAndSelf().OfType<IParameterReferenceOperation>().Select(p => p.Parameter.Name).ToHashSet(StringComparer.Ordinal);
        var ownObject = MovedCode.OperationOf(expression, originalModel, cancellationToken)!.DescendantsAndSelf().Any(o => o is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } || (o is IParameterReferenceOperation p && RefactoringGuards.IsPrimary(p.Parameter)));
        var id = SymbolFormatter.Id(target);
        foreach (var caller in callers.Append(original.Id).Distinct())
        {
            if (changed.GetDocument(caller) is not { } document)
            {
                continue; // The same file in another target framework, which the compiler checks with the new text.
            }

            var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
            var model = (await document.GetSemanticModelAsync(cancellationToken))!;
            foreach (var node in root.DescendantNodes().Where(n => n is CS.InvocationExpressionSyntax or CS.BaseObjectCreationExpressionSyntax or CS.ConstructorInitializerSyntax or VB.InvocationExpressionSyntax or VB.ObjectCreationExpressionSyntax))
            {
                var (called, receiver, arguments) = model.GetOperation(node, cancellationToken) switch
                {
                    IInvocationOperation invocation => (invocation.TargetMethod, invocation.Instance, invocation.Arguments),
                    IObjectCreationOperation creation => (creation.Constructor, null, creation.Arguments),
                    _ => (null, null, []),
                };
                if (called is null || SymbolFormatter.Id(called.OriginalDefinition) != id || arguments.FirstOrDefault(a => a.Parameter?.Ordinal == parameter.Ordinal) is not { } argument)
                {
                    continue;
                }

                var where = $"{Path.GetFileName(document.FilePath)}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
                if (ownObject && receiver is not (null or IInstanceReferenceOperation))
                {
                    throw Refused($"The call at {where} is on another object, and {what} uses the members of the method's own: the caller would pass its own instead.", UseOverload);
                }

                if (arguments.FirstOrDefault(a => a.Parameter is { } p && p.Ordinal != parameter.Ordinal && readParameters.Contains(p.Name) && Runs(a.Value)) is { } twice)
                {
                    throw Refused($"The call at {where} passes `{TextSelection.Excerpt(twice.Value.Syntax.ToString())}`, which {what} reads too: it would run twice.", "Pass overload=true, or put the argument in a local first.");
                }

                var pasted = RefactoringGuards.Meaning(argument.Value.Syntax, model, cancellationToken);
                if (meaning.Any(m => pasted.GetValueOrDefault(m.Key) < m.Value))
                {
                    throw Refused($"At {where}, {what} would mean something else: `{TextSelection.Excerpt(argument.Value.Syntax.ToString())}` uses other members, or operators on other types.", UseOverload);
                }
            }
        }
    }

    // Running it twice is not running it once: it changes something, or makes a new object each time.
    private static bool Runs(IOperation argument) =>
        new MovedCode(argument).IsImpureCode || argument.DescendantsAndSelf().Any(o => !o.IsImplicit && o is (IObjectCreationOperation or IArrayCreationOperation));
}
