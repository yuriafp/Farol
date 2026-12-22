using System.Text;
using Farol.Core.Paths;
using Farol.Engine.CodeActions;
using Farol.Engine.Refactoring;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Farol.Engine.Legacy;

/// <summary>
/// Applies the catalog's replacements where no diagnostic would be needed to show a difference (spec 006, slice 8): a
/// new object used as another type, as the receiver of a member the new type has, or through a var local that only does
/// those. Everything else that names the old type stays, and is listed with its reason.
/// </summary>
public static class ApiReplacer
{
    private const int MaxPlaces = 6;

    /// <summary>One place that names an entry's old type. Text replaces Span; without it, Reason says why the use stays. Escapes: the object goes on as another type.</summary>
    private sealed record Use(ApiReplacement Entry, TextSpan Span, int Line, string? Text, string? Reason, bool Escapes = false);

    public static async Task<RefactoringResult> ComputeAsync(WorkspaceSnapshot snapshot, IReadOnlyCollection<ApiReplacement> entries, Func<Document, bool> scope, string root, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(scope);
        var solution = snapshot.Solution;
        var files = solution.Projects.Where(p => snapshot.Projects.Get(p.Id) is not null).SelectMany(p => p.Documents)
            .Where(d => d.FilePath is not null && !ApiUsageScanner.IsGenerated(d.FilePath))
            .GroupBy(d => d.FilePath!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Any(scope)).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
        var changed = solution;
        var replaced = new List<(ApiReplacement Entry, string Place)>();
        var left = new List<(ApiReplacement Entry, string Reason, string Place)>();
        Dictionary<string, string>? tested = null;
        var escaped = 0;
        foreach (var file in files)
        {
            var text = await file.First().GetTextAsync(cancellationToken);
            var content = text.ToString();
            var named = entries.Where(e => content.Contains(e.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 0)
            {
                continue;
            }

            var documents = file.ToList();
            var uses = await UsesAsync(documents, named, cancellationToken);
            if (uses.Exists(u => u.Escapes))
            {
                // Where the object goes is not followed: any place that asks for the type may get it.
                tested ??= await TestedAsync(solution, cancellationToken);
                uses = [.. uses.Select(u => u.Escapes && tested.TryGetValue(u.Entry.NewType, out var place)
                    ? u with { Span = new TextSpan(u.Span.Start, 0), Text = null, Reason = $"goes on as another type, and the code asks for the exact type at {DisplayPath.Places(root, [place], 1)}" }
                    : u)];
            }

            var (accepted, refused) = await VerifyAsync(solution, documents, text, uses, cancellationToken);
            if (accepted.Count > 0)
            {
                var newText = text.WithChanges(accepted.Select(u => new TextChange(u.Span, u.Text!)));
                changed = documents.Aggregate(changed, (current, document) => current.WithDocumentText(document.Id, newText));
            }

            escaped += accepted.Count(u => u.Escapes);
            replaced.AddRange(accepted.Select(u => (u.Entry, $"{file.Key}:{u.Line}")));
            left.AddRange(refused.OrderBy(u => u.Span.Start).DistinctBy(u => (u.Entry, u.Line, u.Reason)).Select(u => (u.Entry, u.Reason!, $"{file.Key}:{u.Line}")));
        }

        var notes = replaced.GroupBy(r => r.Entry).Select(g => $"{g.Key} ({g.Key.Diagnostic}), {g.Count()} use(s): {DisplayPath.Places(root, g.Select(r => r.Place), MaxPlaces)}")
            .Concat(left.GroupBy(l => (l.Entry, l.Reason)).Select(g => $"left {g.Key.Entry.Id}, {g.Count()} use(s): {g.Key.Reason}: {DisplayPath.Places(root, g.Select(l => l.Place), MaxPlaces)}"))
            .ToList();
        if (escaped > 0)
        {
            notes.Add($"{escaped} of the new objects go on as a base type: no cast, type test or GetType() of that family is in the code. Farol did not look for text made from them (ToString(), interpolation, a log), where the type's name changes");
        }

        if (notes.Count == 0)
        {
            notes.Add($"no use of {string.Join(", ", entries.Select(e => e.Id))}");
        }

        var changes = await CodeActionEditor.ComputeAsync(snapshot, changed, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
        return new RefactoringResult($"replace {replaced.Count} use(s) of obsolete types", changes, [], notes);
    }

    // For each new type, a place that would tell the new object from an old one: a cast to one of the types it replaces, a
    // type test, a type argument, an alias, or GetType() on a value of its family. On .NET Framework,
    // Create() gives one of the old types, so a test for a sibling can start to match: the whole family counts.
    private static async Task<Dictionary<string, string>> TestedAsync(Solution solution, CancellationToken cancellationToken)
    {
        var tested = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8), CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(solution.Projects.SelectMany(p => p.Documents), options, async (document, ct) =>
        {
            var content = (await document.GetTextAsync(ct)).ToString();
            var ids = ApiReplacements.All.Where(e => content.Contains(e.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var asks = content.Contains("GetType", StringComparison.OrdinalIgnoreCase);
            if ((ids.Count == 0 && !asks) || await document.GetSyntaxRootAsync(ct) is not { } root || await document.GetSemanticModelAsync(ct) is not { } model)
            {
                return;
            }

            string Place(SyntaxNode node) => $"{document.FilePath}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
            foreach (var name in root.DescendantNodes().Where(n => n is CS.SimpleNameSyntax or VB.SimpleNameSyntax))
            {
                var word = name is CS.SimpleNameSyntax cs ? cs.Identifier.ValueText : ((VB.SimpleNameSyntax)name).Identifier.ValueText;
                if (ids.Find(e => e.Id.Equals(word, StringComparison.OrdinalIgnoreCase)) is { } entry && AsksForType(Full(name))
                    && model.GetSymbolInfo(name, ct).Symbol is INamedTypeSymbol type && type.ToDisplayString() == entry.OldType)
                {
                    tested.TryAdd(entry.NewType, Place(name));
                }
                else if (asks && word.Equals("GetType", StringComparison.OrdinalIgnoreCase)
                    && Receiver(name) is { } receiver && model.GetTypeInfo(receiver, ct).Type is { } asked)
                {
                    foreach (var family in ApiReplacements.All.Where(e => Covers(asked, e, model.Compilation)).Select(e => e.NewType).Distinct())
                    {
                        tested.TryAdd(family, Place(name));
                    }
                }
            }
        });
        return new Dictionary<string, string>(tested, StringComparer.Ordinal);
    }

    private static bool Covers(ITypeSymbol asked, ApiReplacement entry, Compilation compilation) =>
        compilation.GetTypeByMetadataName(entry.OldType) is { } old && IsFamily(asked, old);

    // The types an object may go on as: those TestedAsync can look for. object, IDisposable and the like stand for too much.
    private static bool IsFamily(ITypeSymbol? type, INamedTypeSymbol old)
    {
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Interface, Name: "ICryptoTransform" })
        {
            return old.AllInterfaces.Contains(type, SymbolEqualityComparer.Default);
        }

        for (var current = old; current is { SpecialType: not SpecialType.System_Object }; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, type))
            {
                return true;
            }
        }

        return false;
    }

    // Why a conversion ends what Farol can follow, or null.
    private static string? GoesOn(IConversionOperation conversion, INamedTypeSymbol old, ref bool escapes)
    {
        if (conversion.Parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or BinaryOperatorKind.ObjectValueEquals or BinaryOperatorKind.ObjectValueNotEquals } compared
            && (IsNull(compared.LeftOperand) || IsNull(compared.RightOperand)))
        {
            return null;
        }

        escapes = true;
        return conversion.Type?.TypeKind == TypeKind.Dynamic ? Dynamic
            : Tests(conversion) ? "its variable is tested for its type"
            : IsFamily(conversion.Type, old) ? null
            : $"goes on as {conversion.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}, where Farol cannot tell what asks for its type";
    }

    private static bool IsNull(IOperation operand) => operand.ConstantValue is { HasValue: true, Value: null } || (operand is IConversionOperation conversion && IsNull(conversion.Operand));

    private static bool InExpressionTree(IOperation operation)
    {
        for (var current = operation; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation && current.Parent?.Type is { Name: "Expression" } type && type.ContainingNamespace.ToDisplayString() == "System.Linq.Expressions")
            {
                return true;
            }
        }

        return false;
    }

    private static SyntaxNode? Receiver(SyntaxNode name) => name.Parent switch
    {
        CS.MemberAccessExpressionSyntax access when access.Name == name => access.Expression,
        CS.MemberBindingExpressionSyntax => name.Ancestors().OfType<CS.ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
        VB.MemberAccessExpressionSyntax access when access.Name == name => access.Expression ?? name.Ancestors().OfType<VB.ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
        _ => null,
    };

    // A name of the old type that is neither a creation, a declaration, a base type nor nameof.
    private static bool AsksForType(SyntaxNode name) => name.Parent is
        CS.BinaryExpressionSyntax or CS.CastExpressionSyntax or CS.PatternSyntax or CS.TypeOfExpressionSyntax or CS.CaseSwitchLabelSyntax or CS.TypeArgumentListSyntax
        or CS.UsingDirectiveSyntax { Alias: not null } or CS.SwitchExpressionArmSyntax
        or VB.TypeOfExpressionSyntax or VB.CastExpressionSyntax or VB.GetTypeExpressionSyntax or VB.TypeArgumentListSyntax or VB.ImportAliasClauseSyntax
        || (name.Parent is VB.SimpleImportsClauseSyntax { Alias: not null });

    private static SyntaxNode Full(SyntaxNode name)
    {
        while (name.Parent is CS.QualifiedNameSyntax or CS.AliasQualifiedNameSyntax or VB.QualifiedNameSyntax && name.Span.End == name.Parent.Span.End)
        {
            name = name.Parent;
        }

        return name;
    }

    private static async Task<List<Use>> UsesAsync(List<Document> documents, List<ApiReplacement> entries, CancellationToken cancellationToken)
    {
        var uses = new Dictionary<TextSpan, Use>();
        foreach (var document in documents)
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken);
            var model = await document.GetSemanticModelAsync(cancellationToken);
            if (root is null || model is null || ApiUsageScanner.IsGenerated(document.FilePath, root))
            {
                continue;
            }

            foreach (var name in root.DescendantNodes().Where(n => n is CS.SimpleNameSyntax or VB.SimpleNameSyntax))
            {
                var word = name is CS.SimpleNameSyntax cs ? cs.Identifier.ValueText : ((VB.SimpleNameSyntax)name).Identifier.ValueText;
                if (entries.Find(e => e.Id.Equals(word, StringComparison.OrdinalIgnoreCase)) is not { } entry)
                {
                    continue;
                }

                var symbol = model.GetSymbolInfo(name, cancellationToken).Symbol;
                if ((symbol as INamedTypeSymbol ?? (symbol as IMethodSymbol)?.ContainingType) is not { } type || type.ToDisplayString() != entry.OldType)
                {
                    continue;
                }

                var use = UseOf(name, type, entry, model, cancellationToken);

                // A file of several target frameworks is one text: a use stays when one of them says so.
                if (!uses.TryGetValue(use.Span, out var known) || known.Reason is null)
                {
                    uses[use.Span] = use;
                }
            }
        }

        return [.. uses.Values.OrderBy(u => u.Span.Start)];
    }

    private static Use UseOf(SyntaxNode name, INamedTypeSymbol old, ApiReplacement entry, SemanticModel model, CancellationToken cancellationToken)
    {
        var full = Full(name);

        var line = name.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        Use Left(string reason) => new(entry, name.Span, line, null, reason);
        var created = full.Parent is CS.ObjectCreationExpressionSyntax or VB.ObjectCreationExpressionSyntax;
        if (!created)
        {
            return Left(Named(full, entry));
        }

        var creation = full.Parent!;
        var inner = creation.ToString();
        if (inner.Contains("//", StringComparison.Ordinal) || inner.Contains("/*", StringComparison.Ordinal) || inner.Contains('\'', StringComparison.Ordinal))
        {
            return Left("a comment stands inside the expression");
        }

        if (model.GetOperation(creation, cancellationToken) is not IObjectCreationOperation operation)
        {
            return Left("Farol cannot read the expression");
        }

        if (operation.Arguments.Length > 0 || operation.Initializer is not null)
        {
            return Left(operation.Initializer is null ? "created with arguments, which Create() does not take" : "created with an initializer, which Create() cannot have");
        }

        if (InExpressionTree(operation))
        {
            return Left("in an expression tree, which would then hold a call instead of a creation");
        }

        if (model.Compilation.GetTypeByMetadataName(entry.NewType) is not { } replacement)
        {
            return Left($"{entry.NewName} does not exist in one of the project's target frameworks");
        }

        var qualifier = full.ToString()[..(name.SpanStart - full.SpanStart)];
        var escapes = false;
        if (creation.Parent is VB.AsNewClauseSyntax clause)
        {
            // Dim hash As New SHA256Managed() → Dim hash As SHA256 = SHA256.Create(), for one local.
            if (operation.Parent is not IVariableInitializerOperation initializer || Declared(initializer)?.Symbol is not { } local)
            {
                return Left($"declared {entry.Id}: declare it As {entry.NewName} = {entry.NewName}.Create()");
            }

            foreach (var reference in References(operation, local))
            {
                if (Refusal(reference, old, replacement, entry, ref escapes) is { } used)
                {
                    return Left(used);
                }
            }

            return new Use(entry, clause.Span, line, $"As {qualifier}{entry.NewName} = {qualifier}{entry.NewName}.Create()", null, escapes);
        }

        return Refusal(operation, old, replacement, entry, ref escapes) is { } reason
            ? Left(reason)
            : new Use(entry, creation.Span, line, $"{qualifier}{entry.NewName}.Create()", null, escapes);
    }

    // Why the new object must keep its type, or null.
    private static string? Refusal(IObjectCreationOperation creation, INamedTypeSymbol old, INamedTypeSymbol replacement, ApiReplacement entry, ref bool escapes)
    {
        switch (creation.Parent)
        {
            case IVariableInitializerOperation initializer when Declared(initializer) is { } declarator:
                if (!IsInferred(declarator.Syntax))
                {
                    return $"a variable declared {entry.Id}: declare it {entry.NewName}, then call again";
                }

                foreach (var reference in References(creation, declarator.Symbol))
                {
                    if (Refusal(reference, old, replacement, entry, ref escapes) is { } reason)
                    {
                        return reason;
                    }
                }

                return null;
            case IConversionOperation { Parent: IVariableInitializerOperation initializer } conversion when !IsOld(conversion.Type, old) && Declared(initializer) is { } declarator:
                if (GoesOn(conversion, old, ref escapes) is { } where)
                {
                    return where;
                }

                // HashAlgorithm h = new SHA256Managed(): the local may still be asked what it is.
                return References(creation, declarator.Symbol).Any(r => Tests(r) || r.Parent is IInterpolationOperation
                    || (r.Parent is IInvocationOperation call && call.Instance == r && AsksForType(call.TargetMethod))
                    || (r.Parent is IConversionOperation again && GoesOnFrom(again, old)))
                    ? "its variable is tested for its type"
                    : null;
            default:
                return Refusal((IOperation)creation, old, replacement, entry, ref escapes);
        }
    }

    private static bool GoesOnFrom(IConversionOperation conversion, INamedTypeSymbol old)
    {
        var escapes = false;
        return GoesOn(conversion, old, ref escapes) is not null;
    }

    private const string Dynamic = "converted to dynamic, whose calls are chosen by the exact type at run time";

    private static string? Refusal(IOperation value, INamedTypeSymbol old, INamedTypeSymbol replacement, ApiReplacement entry, ref bool escapes)
    {
        if (Tests(value))
        {
            return "its variable is tested for its type";
        }

        switch (value.Parent)
        {
            case IConversionOperation conversion when !IsOld(conversion.Type, old):
                return GoesOn(conversion, old, ref escapes);
            case INameOfOperation:
                return null;
            case IInvocationOperation call when call.Instance == value:
                return Has(replacement, call.TargetMethod, entry);
            case IPropertyReferenceOperation property when property.Instance == value:
                return Has(replacement, property.Property, entry);
            case IConditionalAccessOperation access when access.Operation == value:
                return access.WhenNotNull.DescendantsAndSelf().OfType<IConditionalAccessInstanceOperation>()
                    .Select(i => i.Parent switch
                    {
                        IInvocationOperation call => Has(replacement, call.TargetMethod, entry),
                        IPropertyReferenceOperation property => Has(replacement, property.Property, entry),
                        _ => $"used as {entry.Id}",
                    }).FirstOrDefault(r => r is not null);
            case IArgumentOperation:
                return $"passed to a method that takes {entry.Id}";
            default:
                return $"used where the type must be {entry.Id}";
        }
    }

    // The local an initializer gives its value to. In VB the initializer is of the declaration, not of its one declarator.
    private static IVariableDeclaratorOperation? Declared(IVariableInitializerOperation initializer) => initializer.Parent switch
    {
        IVariableDeclaratorOperation declarator => declarator,
        IVariableDeclarationOperation { Declarators: [var only] } => only,
        _ => null,
    };

    private static bool Tests(IOperation value) => value.Parent is IIsTypeOperation or IIsPatternOperation or ISwitchOperation or ISwitchExpressionOperation;

    private static bool AsksForType(IMethodSymbol method) => method.Name is "GetType" or "ToString" && method.Parameters.IsEmpty;

    private static bool IsOld(ITypeSymbol? type, INamedTypeSymbol old) => type is null || SymbolEqualityComparer.Default.Equals(type, old);

    private static IEnumerable<IOperation> References(IOperation within, ILocalSymbol local)
    {
        var top = within;
        while (top.Parent is not null)
        {
            top = top.Parent;
        }

        return top.DescendantsAndSelf().OfType<ILocalReferenceOperation>().Where(r => !r.IsDeclaration && SymbolEqualityComparer.Default.Equals(r.Local, local));
    }

    // Whether the new type, or a base of it, has the member with the same parameters and type.
    private static string? Has(INamedTypeSymbol type, ISymbol member, ApiReplacement entry)
    {
        if (member is IMethodSymbol method && AsksForType(method))
        {
            return "its variable is tested for its type";
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers(member.Name).Any(m => m.Kind == member.Kind && !m.IsStatic && m.DeclaredAccessibility == Accessibility.Public && Shape(m) == Shape(member)))
            {
                return null;
            }
        }

        return $"uses {member.Name}, which {entry.NewName} does not have";
    }

    private static string Shape(ISymbol member) => member switch
    {
        IMethodSymbol method => $"{method.ReturnType.ToDisplayString()}({string.Join(',', method.Parameters.Select(p => $"{p.RefKind} {p.Type.ToDisplayString()}"))})",
        IPropertySymbol property => $"{property.Type.ToDisplayString()}[{string.Join(',', property.Parameters.Select(p => p.Type.ToDisplayString()))}]",
        _ => member.ToDisplayString(),
    };

    private static bool IsInferred(SyntaxNode declarator) => declarator switch
    {
        CS.VariableDeclaratorSyntax { Parent: CS.VariableDeclarationSyntax declaration } => declaration.Type.IsVar,
        VB.VariableDeclaratorSyntax vb => vb.AsClause is null,
        VB.ModifiedIdentifierSyntax { Parent: VB.VariableDeclaratorSyntax vb } => vb.AsClause is null,
        _ => false,
    };

    // Why a name of the old type that creates nothing stays.
    private static string Named(SyntaxNode name, ApiReplacement entry) => name.Parent switch
    {
        CS.BinaryExpressionSyntax or CS.CastExpressionSyntax or CS.PatternSyntax or CS.TypeOfExpressionSyntax or CS.CaseSwitchLabelSyntax
            or VB.TypeOfExpressionSyntax or VB.CastExpressionSyntax or VB.GetTypeExpressionSyntax => "a type test or cast, which a replaced object would no longer match",
        CS.VariableDeclarationSyntax or CS.ParameterSyntax or CS.PropertyDeclarationSyntax or CS.MethodDeclarationSyntax
            or VB.SimpleAsClauseSyntax or VB.ObjectCreationExpressionSyntax => $"declared {entry.Id}: declare it {entry.NewName}, then call again",
        CS.UsingDirectiveSyntax or VB.ImportsClauseSyntax => "an alias, whose uses Farol does not follow",
        CS.SimpleBaseTypeSyntax or VB.InheritsStatementSyntax => "a type that derives from it",
        _ => "names the type",
    };

    // Applies the uses together, or one by one when together they do not hold, and keeps those that add no diagnostic and
    // leave every other call of the file calling the same method.
    private static async Task<(List<Use> Accepted, List<Use> Refused)> VerifyAsync(Solution solution, List<Document> documents, SourceText text, List<Use> uses, CancellationToken cancellationToken)
    {
        var refused = uses.Where(u => u.Text is null).ToList();
        var wanted = uses.Where(u => u.Text is not null).ToList();
        if (wanted.Count == 0 || await ProblemAsync(solution, documents, text, wanted, cancellationToken) is null)
        {
            return (wanted, refused);
        }

        var accepted = new List<Use>();
        foreach (var use in wanted)
        {
            if (await ProblemAsync(solution, documents, text, [.. accepted, use], cancellationToken) is { } problem)
            {
                refused.Add(use with { Text = null, Reason = problem });
            }
            else
            {
                accepted.Add(use);
            }
        }

        return (accepted, refused);
    }

    private static async Task<string?> ProblemAsync(Solution solution, List<Document> documents, SourceText text, List<Use> uses, CancellationToken cancellationToken)
    {
        var newText = text.WithChanges(uses.Select(u => new TextChange(u.Span, u.Text!)));
        var changed = documents.Aggregate(solution, (current, document) => current.WithDocumentText(document.Id, newText));
        var inserted = new Dictionary<TextSpan, Use>();
        var shift = 0;
        foreach (var use in uses)
        {
            inserted[new TextSpan(use.Span.Start + shift, use.Text!.Length)] = use;
            shift += use.Text.Length - use.Span.Length;
        }

        foreach (var document in documents)
        {
            var before = await document.GetSemanticModelAsync(cancellationToken);
            var after = await changed.GetDocument(document.Id)!.GetSemanticModelAsync(cancellationToken);
            if (before is null || after is null)
            {
                return "Farol cannot read the file";
            }

            var known = Diagnostics(before, cancellationToken).GroupBy(d => d).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            if (Diagnostics(after, cancellationToken).GroupBy(d => d).FirstOrDefault(g => g.Count() > known.GetValueOrDefault(g.Key)) is { } added)
            {
                return $"the file would then have {added.Key}";
            }

            var newRoot = await after.SyntaxTree.GetRootAsync(cancellationToken);
            foreach (var (span, use) in inserted)
            {
                // Nothing to bind in a target framework whose #if leaves the use out.
                if (Calls(newRoot).FirstOrDefault(n => span.Contains(n.Span)) is { } create
                    && (after.GetSymbolInfo(create, cancellationToken).Symbol as IMethodSymbol)?.ContainingType.ToDisplayString() != use.Entry.NewType)
                {
                    return $"{use.Entry.NewName} means another type there";
                }
            }

            var oldCalls = Calls(await before.SyntaxTree.GetRootAsync(cancellationToken)).Where(n => !uses.Exists(u => u.Span.Contains(n.Span))).ToList();
            var newCalls = Calls(newRoot).Where(n => !inserted.Keys.Any(s => s.Contains(n.Span))).ToList();
            if (oldCalls.Count != newCalls.Count || oldCalls.Zip(newCalls).Any(p => Called(before, p.First, uses, cancellationToken) != Called(after, p.Second, uses, cancellationToken)))
            {
                return "another call would then run another overload";
            }
        }

        return null;
    }

    private static IEnumerable<SyntaxNode> Calls(SyntaxNode root) => root.DescendantNodes().Where(n =>
        n is CS.InvocationExpressionSyntax or CS.BaseObjectCreationExpressionSyntax or CS.ConstructorInitializerSyntax or CS.ElementAccessExpressionSyntax
            or VB.InvocationExpressionSyntax or VB.ObjectCreationExpressionSyntax);

    // The method a call runs, type arguments included. A member of the old type is written as the new type's.
    private static string? Called(SemanticModel model, SyntaxNode call, List<Use> uses, CancellationToken cancellationToken)
    {
        var symbol = model.GetSymbolInfo(call, cancellationToken).Symbol;
        if (symbol is null)
        {
            return null;
        }

        for (var type = symbol.ContainingType; type is not null && symbol.Kind != SymbolKind.NamedType && !symbol.IsStatic; type = type.BaseType)
        {
            if (uses.Exists(u => u.Entry.OldType == type.ToDisplayString() || u.Entry.NewType == type.ToDisplayString()) || type.ToDisplayString() == "System.Security.Cryptography.HashAlgorithm"
                || type.ToDisplayString() == "System.Security.Cryptography.SymmetricAlgorithm")
            {
                return $"{symbol.Name} {Shape(symbol)}";
            }
        }

        return symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
    }

    private static IEnumerable<string> Diagnostics(SemanticModel model, CancellationToken cancellationToken) =>
        model.GetDiagnostics(cancellationToken: cancellationToken).Where(d => d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error && !d.IsSuppressed)
            .Select(d => $"{d.Id} {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");
}
