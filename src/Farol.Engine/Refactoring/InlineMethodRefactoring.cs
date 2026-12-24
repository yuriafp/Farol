using System.Text;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Engine.CodeActions;
using Farol.Engine.Markup;
using Farol.Engine.Navigation;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharpKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind;
using CSharpSyntaxFactory = Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;
using VisualBasicKind = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;
using VisualBasicSyntaxFactory = Microsoft.CodeAnalysis.VisualBasic.SyntaxFactory;

namespace Farol.Engine.Refactoring;

/// <summary>
/// Inline method: Roslyn's provider, one call at a time, then the method's removal. The provider only takes private
/// methods, so a method of another accessibility is made private in memory first, which reaches its calls within its own
/// type; and it moves the body as it is written, so Farol refuses a call where the moved code would mean something else.
/// </summary>
public static class InlineMethodRefactoring
{
    private const string Provider = "InlineMethodRefactoringProvider";
    private const int MaxCalls = 500;

    private sealed record Use(DocumentId Document, TextSpan Span, string Path, int Line, bool Generated);

    /// <param name="snapshot">The solution the change is computed on.</param>
    /// <param name="candidate">The method.</param>
    /// <param name="callSite">One call, as path:line or path:text; null inlines every call and removes the method.</param>
    /// <param name="resolvePath">Resolves the path of <paramref name="callSite"/>.</param>
    /// <param name="root">The root paths are shown relative to.</param>
    /// <param name="cancellationToken">Cancels the computation.</param>
    public static async Task<RefactoringResult> ComputeAsync(WorkspaceSnapshot snapshot, SymbolCandidate candidate, string? callSite, Func<string, string> resolvePath, string root, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(resolvePath);

        var solution = snapshot.Solution;
        var method = Target(candidate.Symbol);
        var display = method.ToDisplayString(SymbolFormatter.Signature);
        var declaration = await Declaration(method).GetSyntaxAsync(cancellationToken);
        CheckBody(method, declaration, display);
        var code = await CodeOfAsync(solution, declaration, display, cancellationToken);

        var (uses, comments) = await UsesAsync(solution, candidate, declaration, display, root, cancellationToken);
        Use? chosen = null;
        if (callSite is not null)
        {
            chosen = await ChooseAsync(snapshot, uses, callSite.Trim(), resolvePath, display, root, cancellationToken);
            uses = [chosen];
        }
        else
        {
            CheckRemovable(await MarkupIndex.GetAsync(snapshot, cancellationToken), candidate.Id, uses, display, root);
        }

        var notes = new List<string>();
        foreach (var use in uses)
        {
            await CheckUseAsync(solution, use, method, code, display, notes, cancellationToken);
        }

        var declaring = solution.GetDocument(declaration.SyntaxTree)!;
        var body = RefactoringGuards.Meaning(code.Syntax, (await declaring.GetSemanticModelAsync(cancellationToken))!, cancellationToken);
        var alone = RefactoringGuards.WithoutSiblings(solution, declaring.Project);
        var changed = await PrepareAsync(alone, declaring, declaration, uses, cancellationToken);
        for (var count = 0; count < uses.Count; count++)
        {
            changed = await InlineNextAsync(changed, uses, count, candidate.Id, body, display, cancellationToken);
        }

        var inlined = await FinishAsync(changed, declaring.Id, declaration, remove: chosen is null, cancellationToken);
        changed = await RefactoringGuards.WithTextsAsync(solution, alone, inlined, cancellationToken);
        if (await RefactoringGuards.NewErrorsAsync(solution, changed, uses.Select(u => u.Document), cancellationToken) is { Count: > 0 } errors)
        {
            throw Refused($"Inlining {display} does not compile: {RefactoringGuards.Describe(errors)}.", "Inline the calls that can be with callSite, or change the code by hand.");
        }

        if (chosen is null && method.DeclaredAccessibility != Accessibility.Private)
        {
            notes.Add($"{display} was {method.DeclaredAccessibility.ToString().ToLowerInvariant()}: code outside this solution that calls it no longer compiles");
        }

        if (chosen is null && comments.Count > 0)
        {
            notes.Add($"documentation comments still name it: {string.Join(", ", comments.Take(5))}");
        }

        if (declaration.DescendantTrivia().Any(t => IsComment(t) && Body(declaration)?.Span.Contains(t.Span) == true))
        {
            notes.Add("the comments of its body are not carried to the calls");
        }

        var encoding = (await declaring.GetTextAsync(cancellationToken)).Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var changes = await CodeActionEditor.ComputeAsync(snapshot, changed, encoding, cancellationToken);
        var title = chosen is null
            ? $"inline {display} into its {uses.Count} call{(uses.Count == 1 ? string.Empty : "s")} and remove it"
            : $"inline {display} at {Location(chosen, root)}";
        return new RefactoringResult(title, changes, [], notes);
    }

    private static FarolException Refused(string message, string hint) => new(ErrorCodes.InvalidArgument, message, hint);

    private static string Location(Use use, string root) => DisplayPath.Location(root, use.Path, use.Line);

    private static SyntaxReference Declaration(IMethodSymbol method) => method.DeclaringSyntaxReferences[0];

    private static IMethodSymbol Target(ISymbol symbol)
    {
        if (symbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
        {
            throw Refused($"Farol inlines ordinary methods; {SymbolFormatter.Display(symbol)} is not one.", "Pass a method, e.g. OrderCalculator.GetTotal.");
        }

        method = (method.ReducedFrom ?? method).OriginalDefinition;
        var display = SymbolFormatter.Display(method);
        if (!method.Locations.Any(l => l.IsInSource))
        {
            throw Refused($"{display} is declared in {method.ContainingAssembly?.Name ?? "a referenced assembly"}, not in the workspace's source.", "Pass a method declared in the solution.");
        }

        var reason =
            method.IsAbstract ? "is abstract: it has no body"
            : method.IsExtern ? "is extern: its body is not in the source"
            : method.PartialDefinitionPart is not null || method.PartialImplementationPart is not null || method.IsPartialDefinition ? "is partial"
            : method.IsOverride ? "overrides a method, so calls through the base type reach it too"
            : method.IsVirtual ? "is virtual, so a call may reach an override instead"
            : method.ContainingType.TypeKind == TypeKind.Interface ? "is an interface member"
            : ChangeSignatureRefactoring.Implemented(method) is { } implemented ? $"implements {SymbolFormatter.Display(implemented.OriginalDefinition)}, so calls through the interface reach it too"
            : null;
        return reason is null ? method : throw Refused($"{display} {reason}.", "Inline a method whose calls all reach its own body.");
    }

    private static SyntaxNode? Body(SyntaxNode declaration) => declaration switch
    {
        CS.MethodDeclarationSyntax cs => (SyntaxNode?)cs.Body ?? cs.ExpressionBody,
        VB.MethodStatementSyntax { Parent: VB.MethodBlockSyntax block } => block,
        _ => null,
    };

    private static void CheckBody(IMethodSymbol method, SyntaxNode declaration, string display)
    {
        if (Body(declaration) is not { } body)
        {
            throw Refused($"{display} has no body to inline.", "Pass a method with a body.");
        }

        if (body.DescendantTrivia(descendIntoTrivia: false).Any(t => t.IsDirective && t.GetStructure() is CS.BranchingDirectiveTriviaSyntax or CS.EndIfDirectiveTriviaSyntax or VB.IfDirectiveTriviaSyntax or VB.ElseDirectiveTriviaSyntax or VB.EndIfDirectiveTriviaSyntax))
        {
            throw Refused($"The body of {display} has a conditional directive (#if): inlined, it would keep only the branch one target framework compiles.", "Remove the directive first, or keep the method.");
        }

        var statements = declaration switch
        {
            CS.MethodDeclarationSyntax { Body: { } block } => block.Statements.Count,
            VB.MethodStatementSyntax { Parent: VB.MethodBlockSyntax block } => block.Statements.Count,
            _ => 1,
        };
        if (statements != 1)
        {
            throw Refused($"The body of {display} has {statements} statements: Roslyn inlines a body of one expression or one statement.", "Inline it by hand, or reduce the body to one expression first.");
        }

        if (declaration is VB.MethodStatementSyntax { HandlesClause: not null })
        {
            throw Refused($"{display} handles an event (Handles), so more than its calls reaches it.", "Keep the method.");
        }

        if (method.GetAttributes().Any(a => a.AttributeClass?.Name == "ConditionalAttribute"))
        {
            throw Refused($"{display} is [Conditional]: its calls are compiled only under a symbol, which inlined code would not be.", "Keep the method.");
        }
    }

    /// <summary>The method's calls, and where documentation comments name it. Anything else that uses it refuses the change.</summary>
    private static async Task<(List<Use> Uses, List<string> Comments)> UsesAsync(Solution solution, SymbolCandidate candidate, SyntaxNode declaration, string display, string root, CancellationToken cancellationToken)
    {
        var uses = new List<Use>();
        var comments = new List<string>();
        var seen = new HashSet<(string, TextSpan)>();

        // A search cascades to the other target frameworks of the project, whose documents are the same files: the
        // calls come from the project the method was read from, and a sibling's own are in code it alone compiles.
        var project = solution.GetDocument(declaration.SyntaxTree)!.Project;
        var locations = new List<ReferenceLocation>();
        foreach (var variant in candidate.Variants)
        {
            var (found, _) = await ReferenceFinder.SearchAsync(variant.Symbol, solution, cancellationToken);
            locations.AddRange(found.Where(r => SymbolFormatter.Id(r.Definition.OriginalDefinition) == candidate.Id).SelectMany(r => r.Locations));
        }

        foreach (var location in locations.OrderBy(l => l.Document.Project.Id == project.Id ? 0 : 1).ThenBy(l => l.Document.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Location.SourceSpan.Start))
        {
            var span = location.Location.SourceSpan;
            var path = location.Document.FilePath ?? location.Document.Name;
            var use = new Use(location.Document.Id, span, path, location.Location.GetLineSpan().StartLinePosition.Line + 1, location.Document is SourceGeneratedDocument);
            if (!seen.Add((path.ToUpperInvariant(), span)))
            {
                continue;
            }

            var node = (await location.Document.GetSyntaxRootAsync(cancellationToken))!.FindNode(span, findInsideTrivia: true, getInnermostNodeForTie: true);
            if (node.IsPartOfStructuredTrivia())
            {
                comments.Add(Location(use, root));
            }
            else if (location.Document.Project.Id != project.Id && string.Equals(location.Document.Project.FilePath, project.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                throw Refused($"{display} is used at {Location(use, root)}, in code that only another target framework compiles.", "Change that code by hand first.");
            }
            else if (location.Document.FilePath == declaration.SyntaxTree.FilePath && (Body(declaration)?.Span.Contains(span) ?? false))
            {
                throw Refused($"{display} calls itself, at {Location(use, root)}: a recursive method cannot be inlined.", "Keep the method.");
            }
            else
            {
                uses.Add(use);
            }
        }

        return (uses, comments);
    }

    private static void CheckRemovable(MarkupIndex markup, string id, List<Use> uses, string display, string root)
    {
        if (markup.ReferencesTo(id) is [var named, ..])
        {
            throw Refused($"{display} is named in markup, at {DisplayPath.Location(root, named.FilePath, named.Line)}, so it cannot be removed.", "Pass callSite to inline one call and keep the method.");
        }

        if (uses.Count == 0)
        {
            throw Refused($"Nothing in the solution calls {display}, so there is nothing to inline.", "If it is not used from outside, delete it.");
        }

        if (uses.FirstOrDefault(u => u.Generated) is { } written)
        {
            throw Refused($"{display} is called at {Location(written, root)}, in code a source generator writes, so it cannot be removed.", "Pass callSite to inline one call and keep the method.");
        }

        if (uses.Count > MaxCalls)
        {
            throw Refused($"{display} has {uses.Count} calls: Farol inlines up to {MaxCalls} at once.", "Pass callSite to inline one call and keep the method.");
        }
    }

    /// <summary>The one call a path:line or path:text reference means.</summary>
    private static async Task<Use> ChooseAsync(WorkspaceSnapshot snapshot, List<Use> uses, string callSite, Func<string, string> resolvePath, string display, string root, CancellationToken cancellationToken)
    {
        if (SymbolLocator.Position(callSite) is not { } position)
        {
            throw Refused($"callSite '{callSite}' is not a position.", "Pass path:line, or path:text with the call as the file writes it (path/File.cs:GetTotal(5)).");
        }

        var fullPath = resolvePath(position.Path);
        var document = snapshot.Solution.GetDocument(SourceDocuments.Find(snapshot, fullPath, position.Path)[0])!;
        var source = await document.GetTextAsync(cancellationToken);
        var inFile = uses.Where(u => string.Equals(u.Path, document.FilePath, StringComparison.OrdinalIgnoreCase)).ToList();
        List<Use> matches;
        if (position.Text is { } text)
        {
            var span = TextSelection.Find(source, text, startLine: null, document.Project.Language, position.Path, TextSelectionHints.Symbol);
            matches = [.. inFile.Where(u => span.Contains(u.Span))];
        }
        else
        {
            matches = [.. inFile.Where(u => u.Line == position.Line)];
            if (matches.Count > 1 && position.Column is { } column)
            {
                matches = [.. matches.Where(u => source.Lines.GetLinePosition(u.Span.Start).Character + 1 <= column && column <= source.Lines.GetLinePosition(u.Span.End).Character + 1)];
            }
        }

        return matches switch
        {
            [var one] => one,
            [] => throw Refused(
                $"There is no call of {display} at {callSite}.",
                uses.Count == 0 ? "Nothing in the solution calls it." : $"Its calls: {string.Join(", ", uses.Take(5).Select(u => Location(u, root)))}{(uses.Count > 5 ? $" and {uses.Count - 5} more" : string.Empty)}."),
            _ => throw Refused($"{callSite} has {matches.Count} calls of {display}.", "Pass path:text with one of the calls, or path:line:column."),
        };
    }

    private static SyntaxNode? Call(SyntaxNode name)
    {
        // The invocation whose target the name is: Total(1), this.Total(1), Order.Total(1).
        var target = name.Parent is CS.MemberAccessExpressionSyntax cs && cs.Name == name ? cs
            : name.Parent is VB.MemberAccessExpressionSyntax vb && vb.Name == name ? vb
            : name.Parent is CS.MemberBindingExpressionSyntax binding ? binding
            : name;
        return target.Parent switch
        {
            CS.InvocationExpressionSyntax invocation when invocation.Expression == target => invocation,
            VB.InvocationExpressionSyntax invocation when invocation.Expression == target => invocation,
            _ => null,
        };
    }

    private static async Task CheckUseAsync(Solution solution, Use use, IMethodSymbol method, IOperation code, string display, List<string> notes, CancellationToken cancellationToken)
    {
        var document = solution.GetDocument(use.Document)!;
        var where = $"{Path.GetFileName(use.Path)}:{use.Line}";
        if (document.Project.Language != method.Language)
        {
            throw Refused($"{display} is called from the other language, at {where}: Roslyn inlines within one language.", "Pass callSite to inline a call in the method's own language and keep the method.");
        }

        var syntax = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        var name = syntax.FindNode(use.Span, getInnermostNodeForTie: true);
        if (Call(name) is not { } call || model.GetOperation(call, cancellationToken) is not IInvocationOperation invocation)
        {
            throw Refused(
                $"{display} is used at {where} without being called there{(method.Language == LanguageNames.VisualBasic ? " with parentheses" : string.Empty)} (as a delegate, or in nameof).",
                "Pass callSite to inline one call and keep the method, or change that use first.");
        }

        var caller = model.GetEnclosingSymbol(use.Span.Start, cancellationToken)?.ContainingType;
        while (caller is not null && !SymbolEqualityComparer.Default.Equals(caller.OriginalDefinition, method.ContainingType.OriginalDefinition))
        {
            caller = caller.ContainingType;
        }

        if (caller is null)
        {
            throw Refused($"{display} is called from another type, at {where}: Roslyn inlines a method only within the type that declares it.", "Pass callSite to inline a call within the type and keep the method.");
        }

        var receiver = call switch
        {
            CS.InvocationExpressionSyntax { Expression: CS.MemberAccessExpressionSyntax access } => access.Expression,
            VB.InvocationExpressionSyntax { Expression: VB.MemberAccessExpressionSyntax access } => (SyntaxNode?)access.Expression ?? access,
            CS.InvocationExpressionSyntax { Expression: CS.MemberBindingExpressionSyntax binding } => binding,
            _ => null,
        };
        if (receiver is not (null or CS.ThisExpressionSyntax or VB.MeExpressionSyntax)
            && model.GetSymbolInfo(receiver, cancellationToken).Symbol is not (INamedTypeSymbol or INamespaceSymbol))
        {
            if (method.IsExtensionMethod)
            {
                throw Refused($"The call at {where} is written as an extension (`{TextSelection.Excerpt(call.ToString())}`), which Roslyn does not inline.", $"Write it as {method.ContainingType.Name}.{method.Name}(...) first.");
            }

            throw Refused($"The call at {where} is on another object (`{TextSelection.Excerpt(call.ToString())}`): Roslyn drops it, and the body would use the caller's own members.", "Inline that call by hand.");
        }

        if (method.IsAsync && call.Parent is not (CS.AwaitExpressionSyntax or VB.AwaitExpressionSyntax))
        {
            throw Refused($"{display} is async and the call at {where} does not await it directly, so the inlined body would run and fail differently.", "Await the call first, or keep the method.");
        }

        CheckArguments(invocation, code, display, where, notes);
    }

    /// <summary>The code of a method that moves to its calls: its expression or statement.</summary>
    private static async Task<IOperation> CodeOfAsync(Solution solution, SyntaxNode declaration, string display, CancellationToken cancellationToken)
    {
        SyntaxNode syntax = declaration switch
        {
            CS.MethodDeclarationSyntax { ExpressionBody: { } arrow } => arrow.Expression,
            CS.MethodDeclarationSyntax { Body: { } block } => block.Statements[0],
            _ => ((VB.MethodBlockSyntax)declaration.Parent!).Statements[0],
        };
        var model = (await solution.GetDocument(declaration.SyntaxTree)!.GetSemanticModelAsync(cancellationToken))!;
        var code = MovedCode.OperationOf(syntax, model, cancellationToken) ?? throw Refused($"The body of {display} is not one expression or statement.", "Inline it by hand.");
        foreach (var operation in code.DescendantsAndSelf())
        {
            // An argument is passed by value: the body works on its copy, and inlined it would work on the caller's own.
            var changed = MovedCode.Targets(operation).Concat(MutatedStruct(operation)).Select(Holder).OfType<IParameterReferenceOperation>().FirstOrDefault(p => p.Parameter.RefKind == RefKind.None && !RefactoringGuards.IsPrimary(p.Parameter));
            if (changed is not null)
            {
                throw Refused($"The body of {display} changes its parameter {changed.Parameter.Name} (`{TextSelection.Excerpt(operation.Syntax.ToString())}`): inlined, it would change the caller's own variable.", "Inline it by hand.");
            }

            if (operation is INameOfOperation name && name.DescendantsAndSelf().Any(o => o is IParameterReferenceOperation p && !RefactoringGuards.IsPrimary(p.Parameter)))
            {
                throw Refused($"The body of {display} takes the name of its parameter (`{TextSelection.Excerpt(operation.Syntax.ToString())}`), which inlined would be the argument's.", "Inline it by hand.");
            }

            if (AsksForCaller(operation switch { IInvocationOperation call => call.Arguments, IObjectCreationOperation creation => creation.Arguments, _ => [] }))
            {
                throw Refused($"The body of {display} has `{TextSelection.Excerpt(operation.Syntax.ToString())}`, which is told its caller (CallerMemberName, CallerArgumentExpression or the like): inlined, it would be told another one.", "Inline it by hand.");
            }
        }

        return code;
    }

    // A call on a struct can change it, unless the struct or the method says it does not.
    private static IEnumerable<IOperation> MutatedStruct(IOperation operation) =>
        operation is IInvocationOperation { Instance: { Type: { IsValueType: true, IsReadOnly: false } } instance, TargetMethod: { IsReadOnly: false, Name: not ("ToString" or "GetHashCode" or "Equals") } } && MovedCode.IsImpure(operation) ? [instance] : [];

    // The variable a target belongs to: `p` of `p.X`, through structs only.
    private static IOperation Holder(IOperation target)
    {
        while (target is IMemberReferenceOperation { Instance: { Type.IsValueType: true } instance })
        {
            target = instance;
        }

        return target;
    }

    private static bool AsksForCaller(IEnumerable<IArgumentOperation> arguments) =>
        arguments.Any(a => a.ArgumentKind == ArgumentKind.DefaultValue && a.Parameter?.GetAttributes().Any(d => d.AttributeClass?.Name.StartsWith("Caller", StringComparison.Ordinal) == true) == true);

    /// <summary>Refuses a call whose arguments would run at another time, another number of times, or read other values.</summary>
    private static void CheckArguments(IInvocationOperation invocation, IOperation code, string display, string where, List<string> notes)
    {
        if (AsksForCaller(invocation.Arguments))
        {
            throw Refused($"{display} is told its caller (CallerMemberName or the like), and at {where} inlining would lose it.", "Inline that call by hand.");
        }

        var arguments = invocation.Arguments
            .Where(a => a.ArgumentKind != ArgumentKind.DefaultValue && a.Parameter is { RefKind: not (RefKind.Ref or RefKind.Out) })
            .OrderBy(a => a.Syntax.SpanStart)
            .Select(a => (
                Moved: new MovedCode(a.Value),
                a.Value,
                Reads: code.DescendantsAndSelf().OfType<IParameterReferenceOperation>().Where(p => p.Parameter.Ordinal == a.Parameter!.Ordinal && !RefactoringGuards.IsPrimary(p.Parameter)).Select(p => p.Syntax).OrderBy(r => r.SpanStart).ToList(),
                Text: $"the argument `{TextSelection.Excerpt(a.Value.Syntax.ToString())}` at {where}"))
            .ToList();
        const string ToLocal = "Put the argument in a local first (dotnet_introduce), then inline.";
        for (var index = 0; index < arguments.Count; index++)
        {
            var (moved, value, reads, passed) = arguments[index];
            if (value is IConversionOperation { IsImplicit: true } conversion
                && (conversion.Conversion.IsUserDefined || (conversion.Conversion.IsNumeric && conversion.Operand.Type?.SpecialType is SpecialType.System_Char or SpecialType.System_Single)))
            {
                throw Refused($"{Capitalized(passed)} is converted from {conversion.Operand.Type?.Name} to {conversion.Type?.Name} on its way in: inlined, the body would use it unconverted.", "Inline that call by hand.");
            }

            var (write, maybe) = moved.ChangedBefore(code, code.Syntax.SpanStart, [.. reads.Select(r => r.Span)]);
            if (write is not null)
            {
                throw Refused($"The body of {display} changes something {passed} reads before it uses it (`{TextSelection.Excerpt(write.Syntax.ToString())}`).", ToLocal);
            }

            var crossings = reads.Select(r => MovedCode.Between(code, code.Syntax.SpanStart - 1, r)).ToList();
            if ((moved.IsFresh || moved.IsCopy) && (reads.Count > 1 || crossings.Any(c => (c & (Crossing.Repeated | Crossing.Deferred)) != Crossing.None)))
            {
                throw Refused($"{Capitalized(passed)} gives a new value each time it runs, and the body uses it more than once.", ToLocal);
            }

            if (moved.IsImpureCode)
            {
                var problem = reads.Count == 0 ? "the body never uses it, so it would not run"
                    : reads.Count > 1 ? "the body uses it more than once"
                    : crossings[0] != Crossing.None ? "the body uses it only sometimes, or many times"
                    : null;
                if (problem is not null)
                {
                    throw Refused($"{Capitalized(passed)} runs code, and {problem}.", ToLocal);
                }

                // What the body reads or runs before the argument used to come after it.
                var before = code.DescendantsAndSelf().Where(o => o.Syntax.Span.End <= reads[0].SpanStart).ToList();
                if (before.Find(o => moved.On(o) == Effect.Certain) is { } read)
                {
                    throw Refused($"{Capitalized(passed)} changes `{TextSelection.Excerpt(read.Syntax.ToString())}`, which the body of {display} reads before it.", ToLocal);
                }

                for (var other = 0; other < arguments.Count; other++)
                {
                    // Two arguments whose uses are in the other order.
                    if (other != index && arguments[other].Reads.Any(r => r.SpanStart > reads[0].SpanStart != other > index))
                    {
                        if (moved.On(arguments[other].Moved) == Effect.Certain || arguments[other].Moved.IsImpureCode)
                        {
                            throw Refused($"{Capitalized(passed)} and the argument `{TextSelection.Excerpt(arguments[other].Value.Syntax.ToString())}` would run in the other order.", ToLocal);
                        }

                        maybe ??= moved.On(arguments[other].Moved) == Effect.Maybe ? value : null;
                    }
                }

                maybe ??= before.Find(o => MovedCode.IsImpure(o) || moved.On(o) == Effect.Maybe);
            }

            if (maybe is not null)
            {
                notes.Add($"{passed} now runs after other code of the body: check that the order does not matter");
            }
        }
    }

    // An argument the body reads several times goes to a local before the whole statement, ahead of what the statement
    // ran before the call.
    private static void CheckHoisted(IInvocationOperation invocation, SyntaxNode call, string display, string where)
    {
        if (MovedCode.InStatement(call) != Crossing.None)
        {
            throw Refused($"The call of {display} at {where} runs only sometimes, or many times, in its statement, and an argument would be computed once before it.", "Inline that call by hand.");
        }

        IOperation whole = invocation;
        while (whole.Parent is { } parent and not IBlockOperation and not IMethodBodyBaseOperation)
        {
            whole = parent;
        }

        foreach (var argument in invocation.Arguments.Where(a => a.ArgumentKind != ArgumentKind.DefaultValue))
        {
            if (new MovedCode(argument.Value).ChangedBefore(whole, whole.Syntax.SpanStart, [call.Span]).Write is { } write)
            {
                throw Refused($"The statement at {where} changes something an argument reads before the call (`{TextSelection.Excerpt(write.Syntax.ToString())}`), and the argument would be computed ahead of it.", "Inline that call by hand.");
            }
        }
    }

    private static string Capitalized(string text) => string.Concat(char.ToUpperInvariant(text[0]).ToString(), text.AsSpan(1));

    private static readonly SyntaxAnnotation MethodMark = new("Farol.InlinedMethod");

    private static string Mark(int use) => $"Farol.InlinedCall{use}";

    /// <summary>Marks the calls and the method, so they are found again after each step, and makes the method private.</summary>
    private static async Task<Solution> PrepareAsync(Solution solution, Document declaring, SyntaxNode declaration, List<Use> uses, CancellationToken cancellationToken)
    {
        foreach (var inDocument in uses.Select((u, i) => (Use: u, Index: i)).GroupBy(u => u.Use.Document).ToList())
        {
            var root = (await solution.GetDocument(inDocument.Key)!.GetSyntaxRootAsync(cancellationToken))!;
            var marks = inDocument.ToDictionary(u => root.FindToken(u.Use.Span.Start), u => new SyntaxAnnotation(Mark(u.Index)));
            solution = solution.WithDocumentSyntaxRoot(inDocument.Key, root.ReplaceTokens(marks.Keys, (original, token) => token.WithAdditionalAnnotations(marks[original])));
        }

        var document = (await solution.GetDocument(declaring.Id)!.GetSyntaxRootAsync(cancellationToken))!;
        var method = document.FindNode(declaration.Span);
        method = method.DescendantNodesAndSelf().First(n => n.RawKind == declaration.RawKind && n.Span == declaration.Span);
        return solution.WithDocumentSyntaxRoot(declaring.Id, document.ReplaceNode(method, Private(method).WithAdditionalAnnotations(MethodMark)));
    }

    private static SyntaxNode Private(SyntaxNode declaration)
    {
        if (declaration is CS.MethodDeclarationSyntax cs)
        {
            var kept = cs.Modifiers.Where(m => (CSharpKind)m.RawKind is not (CSharpKind.PublicKeyword or CSharpKind.InternalKeyword or CSharpKind.ProtectedKeyword or CSharpKind.PrivateKeyword));
            var first = cs.WithoutLeadingTrivia().WithModifiers(CSharpSyntaxFactory.TokenList([CSharpSyntaxFactory.Token(CSharpKind.PrivateKeyword).WithTrailingTrivia(CSharpSyntaxFactory.Space), .. kept]));
            return first.WithLeadingTrivia(cs.GetLeadingTrivia());
        }

        var vb = (VB.MethodStatementSyntax)declaration;
        var others = vb.Modifiers.Where(m => !m.IsKind(VisualBasicKind.PublicKeyword) && !m.IsKind(VisualBasicKind.FriendKeyword) && !m.IsKind(VisualBasicKind.ProtectedKeyword) && !m.IsKind(VisualBasicKind.PrivateKeyword));
        return vb.WithoutLeadingTrivia()
            .WithModifiers(VisualBasicSyntaxFactory.TokenList([VisualBasicSyntaxFactory.Token(VisualBasicKind.PrivateKeyword).WithTrailingTrivia(VisualBasicSyntaxFactory.Space), .. others]))
            .WithLeadingTrivia(vb.GetLeadingTrivia());
    }

    private static async Task<Solution> InlineNextAsync(Solution solution, List<Use> uses, int index, string id, Dictionary<string, int> body, string display, CancellationToken cancellationToken)
    {
        var use = uses[index];
        var where = $"{Path.GetFileName(use.Path)}:{use.Line}";
        var document = solution.GetDocument(use.Document)!;
        var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        var call = root.GetAnnotatedTokens(Mark(index)).FirstOrDefault().Parent is { } name ? Call(name) : null;
        if (call is null || model.GetOperation(call, cancellationToken) is not IInvocationOperation invocation)
        {
            throw Refused($"The call of {display} at {where} is lost once another call is inlined.", "Pass callSite to inline one call at a time.");
        }

        var expected = Expected(root, model, call, invocation, body, cancellationToken);
        Solution? changed;
        try
        {
            var actions = await RefactoringGuards.ActionsAsync(Provider, document, call.Span, cancellationToken);
            var keep = actions.Select(a => a.Action).FirstOrDefault(a => a.Title.StartsWith("Inline and keep", StringComparison.Ordinal));
            changed = keep is null ? null : await RefactoringGuards.ChangedAsync(keep, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A provider that throws means this call cannot be inlined; its message says why.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            throw Refused($"Roslyn fails to inline {display} at {where}: {ex.Message}", "Inline that call by hand.");
        }

        if (changed is null)
        {
            throw Refused($"Roslyn offers no inline of {display} at {where}.", "Inline that call by hand, or pass callSite to inline another one and keep the method.");
        }

        var after = changed.GetDocument(use.Document)!;
        if (Declarators((await after.GetSyntaxRootAsync(cancellationToken))!) > Declarators(root))
        {
            CheckHoisted(invocation, call, display, where);
        }

        var meaning = RefactoringGuards.Meaning((await after.GetSyntaxRootAsync(cancellationToken))!, (await after.GetSemanticModelAsync(cancellationToken))!, cancellationToken);
        if (expected.FirstOrDefault(e => !e.Key.EndsWith($" {id}", StringComparison.Ordinal) && meaning.GetValueOrDefault(e.Key) < e.Value) is { Key: { } lost })
        {
            throw Refused(
                $"Inlined at {where}, the body of {display} would compile but mean something else: {Explain(lost)}.",
                "A name there hides one the body uses, or an argument has another type than its parameter. Inline that call by hand.");
        }

        return changed;
    }

    private static int Declarators(SyntaxNode root) => root.DescendantNodes().Count(n => n is CS.VariableDeclaratorSyntax or VB.ModifiedIdentifierSyntax);

    private static string Explain(string key) =>
        key.StartsWith("operator ", StringComparison.Ordinal)
            ? $"an operator would no longer work on {key[(key.IndexOf(" on ", StringComparison.Ordinal) + 4)..].Replace(" gives ", " and give ", StringComparison.Ordinal).Replace("global::", string.Empty, StringComparison.Ordinal)}"
            : $"it would no longer use {key[(key.IndexOf(' ', StringComparison.Ordinal) + 1)..]}";

    // The document's meaning without the call, plus the body's, plus the arguments the body reads.
    private static Dictionary<string, int> Expected(SyntaxNode root, SemanticModel model, SyntaxNode call, IInvocationOperation invocation, Dictionary<string, int> body, CancellationToken cancellationToken)
    {
        var expected = RefactoringGuards.Meaning(root, model, cancellationToken);
        Add(RefactoringGuards.Meaning(call, model, cancellationToken), -1);
        Add(body, 1);
        foreach (var argument in invocation.Arguments.Where(a => a.ArgumentKind != ArgumentKind.DefaultValue && a.Parameter is { } p && IsRead(invocation.TargetMethod, p, cancellationToken)))
        {
            Add(RefactoringGuards.Meaning(argument.Value.Syntax, model, cancellationToken), 1);
        }

        return expected;

        void Add(Dictionary<string, int> meaning, int sign)
        {
            foreach (var (key, count) in meaning)
            {
                expected[key] = expected.GetValueOrDefault(key) + (sign * count);
            }
        }
    }

    private static bool IsRead(IMethodSymbol method, IParameterSymbol parameter, CancellationToken cancellationToken)
    {
        var comparison = method.Language == LanguageNames.VisualBasic ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Body(Declaration(method.OriginalDefinition).GetSyntax(cancellationToken)) is { } body
            && body.DescendantNodes().Any(n => n switch
            {
                CS.IdentifierNameSyntax cs => string.Equals(cs.Identifier.ValueText, parameter.Name, comparison),
                VB.IdentifierNameSyntax vb => string.Equals(vb.Identifier.ValueText, parameter.Name, comparison),
                _ => false,
            });
    }

    /// <summary>Removes the method, or gives it back its own declaration.</summary>
    private static async Task<Solution> FinishAsync(Solution solution, DocumentId id, SyntaxNode original, bool remove, CancellationToken cancellationToken)
    {
        var root = (await solution.GetDocument(id)!.GetSyntaxRootAsync(cancellationToken))!;
        var method = root.GetAnnotatedNodes(MethodMark).Single();
        if (!remove)
        {
            // Its own body holds no call of it, so nothing but its modifiers changed.
            return solution.WithDocumentSyntaxRoot(id, root.ReplaceNode(method, original));
        }

        var member = method is VB.MethodStatementSyntax ? method.Parent! : method;
        var first = member.Parent?.ChildNodes().FirstOrDefault(n => n is CS.MemberDeclarationSyntax or VB.MethodBlockBaseSyntax or VB.DeclarationStatementSyntax) == member;
        var next = member.Parent?.ChildNodes().SkipWhile(n => n != member).Skip(1).FirstOrDefault();
        if (first && next is not null && next.GetLeadingTrivia() is [var blank, ..] && blank.RawKind is (int)CSharpKind.EndOfLineTrivia or (int)VisualBasicKind.EndOfLineTrivia)
        {
            // The blank line between the removed method and the next member would open the type.
            root = root.TrackNodes(member, next);
            root = root.ReplaceNode(root.GetCurrentNode(next)!, next.WithLeadingTrivia(next.GetLeadingTrivia().Skip(1)));
            member = root.GetCurrentNode(member)!;
        }

        return solution.WithDocumentSyntaxRoot(id, root.RemoveNode(member, SyntaxRemoveOptions.KeepDirectives)!);
    }

    private static bool IsComment(SyntaxTrivia trivia) =>
        trivia.Language == LanguageNames.CSharp
            ? trivia.RawKind is (int)CSharpKind.SingleLineCommentTrivia or (int)CSharpKind.MultiLineCommentTrivia
            : trivia.RawKind == (int)VisualBasicKind.CommentTrivia;
}
