using System.Text;
using System.Text.RegularExpressions;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.CodeActions;
using Farol.Engine.Navigation;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharpFacts = Microsoft.CodeAnalysis.CSharp.SyntaxFacts;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;
using VisualBasicFacts = Microsoft.CodeAnalysis.VisualBasic.SyntaxFacts;

namespace Farol.Engine.Refactoring;

/// <summary>
/// Extract interface and pull members up (spec 006, slice 6): Roslyn's own providers, with the answers to their dialogs
/// given by <see cref="RoslynHost"/>. Farol writes the new file in the style of the type's own, lists it in a classic
/// project, and refuses a result that does not compile or whose code names other members than before.
/// </summary>
public static class HierarchyRefactoring
{
    /// <summary>Splits a comma-separated list of members, leaving alone the commas inside a signature.</summary>
    public static IReadOnlyList<string> Split(string? members)
    {
        var names = new List<string>();
        var name = new StringBuilder();
        var depth = 0;
        foreach (var c in members ?? string.Empty)
        {
            depth += c is '(' or '<' or '[' or '{' ? 1 : c is ')' or '>' or ']' or '}' ? -1 : 0;
            if (c == ',' && depth == 0)
            {
                names.Add(name.ToString());
                name.Clear();
            }
            else
            {
                name.Append(c);
            }
        }

        names.Add(name.ToString());
        return [.. names.Select(n => n.Trim()).Where(n => n.Length > 0)];
    }

    /// <summary>The members of a type a list names, by name (every overload), <c>Type.Name</c>, or documentation comment ID.</summary>
    public static IReadOnlyList<ISymbol> MembersOf(INamedTypeSymbol type, IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(names);
        var comparison = type.Language == LanguageNames.VisualBasic ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var own = type.GetMembers().Where(IsMember).ToList();
        var found = new List<ISymbol>();
        foreach (var name in names)
        {
            var id = SymbolFormatter.NormalizeId(name);
            var matches = own.Where(m => string.Equals(SymbolFormatter.Id(m), id, comparison)).ToList();
            if (matches.Count == 0 && name.IndexOf('(', StringComparison.Ordinal) is > 0 and var open)
            {
                var bare = name[..open];
                matches = own.FindAll(m => string.Equals(m.Name, bare[(bare.LastIndexOf('.') + 1)..], comparison) && m is IMethodSymbol method && Takes(method, name[open..]));
            }
            else if (matches.Count == 0)
            {
                var dot = name.LastIndexOf('.');
                var bare = name[(dot + 1)..];
                var isOwn = dot < 0 || string.Equals(name[..dot], type.Name, comparison) || type.ToDisplayString().EndsWith(name[..dot], comparison);
                matches = isOwn ? own.FindAll(m => string.Equals(m is IPropertySymbol { IsIndexer: true } ? "this[]" : m.Name, bare, comparison)) : [];
            }

            if (matches.Count == 0)
            {
                throw Refused($"{SymbolFormatter.Display(type)} declares no member '{name}'.", $"Its members: {string.Join(", ", own.Select(m => m.Name).Distinct().Take(20))}.");
            }

            found.AddRange(matches);
        }

        return [.. found.Distinct(SymbolEqualityComparer.Default)];
    }

    // Whether a method's parameters are those of a written list, each type by its short or its full name.
    private static bool Takes(IMethodSymbol method, string list)
    {
        var types = Split(list.Trim().TrimStart('(').TrimEnd(')'));
        return types.Count == method.Parameters.Length && method.Parameters.Zip(types).All(p =>
        {
            var written = Compact(p.Second);
            return new[] { SymbolDisplayFormat.MinimallyQualifiedFormat, SymbolDisplayFormat.CSharpErrorMessageFormat, SymbolDisplayFormat.VisualBasicErrorMessageFormat }
                .Any(f => string.Equals(Compact(p.First.Type.ToDisplayString(f)), written, StringComparison.OrdinalIgnoreCase));
        });

        static string Compact(string type) => type.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("?", string.Empty, StringComparison.Ordinal);
    }

    private static bool IsMember(ISymbol member) =>
        !member.IsImplicitlyDeclared && member is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IEventSymbol or IFieldSymbol { AssociatedSymbol: null };

    public static async Task<RefactoringResult> ExtractInterfaceAsync(
        WorkspaceSnapshot snapshot, ISymbol symbol, string name, IReadOnlyList<string> members, string root, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(members);
        var type = TypeOf(symbol, "dotnet_extract_interface takes");
        if (type.IsStatic || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            throw Refused($"{SymbolFormatter.Display(type)} cannot implement an interface Farol extracts: it takes classes, records and structs that are not static.", "Pass a class or a struct.");
        }

        var (document, declaration) = await DeclarationAsync(snapshot.Solution, type, cancellationToken);
        CheckNewType(type, document, name, root);
        IReadOnlyList<ISymbol>? chosen = members.Count == 0 ? null : MembersOf(type, members);
        var conditional = type.GetMembers().Where(m => IsMember(m) && IsConditional(m, type)).Select(SymbolFormatter.Id).ToHashSet(StringComparer.Ordinal);
        if (chosen?.FirstOrDefault(c => conditional.Contains(SymbolFormatter.Id(c))) is { } sometimes)
        {
            throw Conditional(sometimes);
        }

        var notes = new List<string>();
        var before = RefactoringGuards.WithoutSiblings(snapshot.Solution, document.Project);
        if (await NullableAsync(document, declaration, cancellationToken) is { } annotated && before.GetProject(document.Project.Id)!.CompilationOptions is CSharpCompilationOptions options)
        {
            // Roslyn writes the interface for the project's own setting, which drops the annotations of a file that differs.
            before = before.WithProjectCompilationOptions(document.Project.Id, options.WithNullableContextOptions(annotated ? NullableContextOptions.Enable : NullableContextOptions.Disable));
        }

        var after = await RunAsync(before.GetDocument(document.Id)!, declaration, "ExtractInterface", "Extract interface", (answer, asked) =>
        {
            var extractable = asked.OfType<IEnumerable<ISymbol>>().FirstOrDefault()?.ToList() ?? throw new MissingMemberException("extract interface no longer lists the members it can take.");

            // Roslyn also offers static members, which only modern C# can declare in an interface, and what the
            // compiler writes in a record.
            extractable.RemoveAll(e => e.IsStatic || e.IsImplicitlyDeclared);
            if (chosen is null && extractable.FindAll(e => conditional.Contains(SymbolFormatter.Id(e))) is { Count: > 0 } left)
            {
                extractable.RemoveAll(left.Contains);
                notes.Add($"left out, as an #if decides whether they exist: {string.Join(", ", left.Select(l => l.Name).Distinct())}");
            }

            var picked = chosen is null ? extractable.FindAll(e => e is not IMethodSymbol { IsOverride: true, Name: "ToString" or "Equals" or "GetHashCode" }) : extractable.FindAll(e => chosen.Any(c => SymbolFormatter.Id(c) == SymbolFormatter.Id(e)));
            if (chosen?.FirstOrDefault(c => !picked.Any(p => SymbolFormatter.Id(p) == SymbolFormatter.Id(c))) is { } unfit)
            {
                throw Refused($"{SymbolFormatter.Display(unfit)} cannot be in an interface: only public instance methods, properties and events can.", "Leave it out of members.");
            }

            if (picked.Count == 0)
            {
                throw Refused($"{SymbolFormatter.Display(type)} has no public instance member of its own that an interface could hold.", "Pass another type.");
            }

            var location = RoslynHost.TypeOf(answer, "Microsoft.CodeAnalysis.ExtractInterface.ExtractInterfaceOptionsResult+ExtractLocation");
            return RoslynHost.New(answer, false, RoslynHost.ArrayOf(typeof(ISymbol), picked), name, FileName(name, document), Enum.Parse(location, "NewFile"));
        }, $"{SymbolFormatter.Display(type)} has no public instance member an interface could hold.", cancellationToken);

        return await FinishAsync(snapshot, document, before, after, name, $"extract interface {name} from {SymbolFormatter.Display(type)}", new Pull(type, [], null, false), notes, keepTrailing: false, root, cancellationToken);
    }

    public static async Task<RefactoringResult> PullUpAsync(
        WorkspaceSnapshot snapshot, IReadOnlyList<ISymbol> members, string? to, string? newBaseClass, bool asAbstract, string root, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(members);
        var type = TypeOf(members[0].ContainingType ?? members[0], "dotnet_pull_members_up takes members of");
        if (type.Language != LanguageNames.CSharp)
        {
            throw Refused($"{SymbolFormatter.Display(type)} is Visual Basic: Roslyn pulls members up in C# only.", "Move the members by hand, then run dotnet_check.");
        }

        if (members.FirstOrDefault(m => !IsMember(m) || m is IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 } or IPropertySymbol { ExplicitInterfaceImplementations.Length: > 0 }) is { } other)
        {
            throw Refused($"{SymbolFormatter.Display(other)} cannot be pulled up: Farol pulls methods, properties, events and fields the type declares itself.", "Leave it out of members.");
        }

        if (members.FirstOrDefault(m => IsConditional(m, type)) is { } sometimes)
        {
            throw Conditional(sometimes);
        }

        if (to is not null && newBaseClass is not null)
        {
            throw Refused("Pass to or newBaseClass, not both.", "to is a base class or interface the type has; newBaseClass is the name of one to create.");
        }

        var (document, _) = await DeclarationAsync(snapshot.Solution, type, cancellationToken);
        var trigger = await members[0].DeclaringSyntaxReferences[0].GetSyntaxAsync(cancellationToken);
        document = snapshot.Solution.GetDocument(trigger.SyntaxTree) ?? document;
        var before = RefactoringGuards.WithoutSiblings(snapshot.Solution, document.Project);
        if (asAbstract && members.FirstOrDefault(m => m is IFieldSymbol || m.IsStatic || m.DeclaredAccessibility == Accessibility.Private) is { } concrete)
        {
            throw Refused($"{SymbolFormatter.Display(concrete)} cannot be abstract: it is {(concrete is IFieldSymbol ? "a field" : concrete.IsStatic ? "static" : "private")}.", "Pull it without abstract, or leave it out.");
        }

        if (asAbstract && members.FirstOrDefault(m => m.IsVirtual) is { } open)
        {
            throw Refused($"{SymbolFormatter.Display(open)} is virtual, and Roslyn would write it as abstract and virtual, which does not compile.", "Remove virtual from it first: once it overrides the base's, the types below can still override it.");
        }

        var overloaded = type.GetMembers().OfType<IMethodSymbol>().GroupBy(m => m.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var names = string.Join(", ", members.Select(m => overloaded.Contains(m.Name) ? m.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)[(type.Name.Length + 1)..] : m.Name));
        Solution after;
        string title;
        INamedTypeSymbol? destination = null;
        if (newBaseClass is not null)
        {
            if (type.TypeKind != TypeKind.Class || type.IsStatic || type.IsRecord)
            {
                throw Refused($"{SymbolFormatter.Display(type)} cannot get a base class: only a class that is neither static nor a record can.", "Pull its members to an interface it implements (to).");
            }

            if (type.BaseType is { SpecialType: not SpecialType.System_Object } existing)
            {
                throw Refused($"{SymbolFormatter.Display(type)} already has the base class {existing.ToDisplayString()}, and Roslyn puts no class between them.", $"Pass to={existing.Name} to pull the members there.");
            }

            CheckNewType(type, document, newBaseClass, root);
            title = $"pull {names} of {SymbolFormatter.Display(type)} up to a new base class {newBaseClass}";
            after = await RunAsync(before.GetDocument(document.Id)!, trigger, "ExtractClass", "Extract base class", (answer, _) =>
            {
                var result = RoslynHost.TypeOf(answer, "Microsoft.CodeAnalysis.ExtractClass.ExtractClassMemberAnalysisResult");
                return RoslynHost.New(answer, FileName(newBaseClass, document), newBaseClass, false, RoslynHost.ArrayOf(result, members.Select(m => RoslynHost.New(result, m, asAbstract))));
            }, $"Roslyn offers no base class for {names} of {SymbolFormatter.Display(type)}.", cancellationToken);
        }
        else
        {
            destination = Destination(type, to, snapshot.Solution, root);
            var isInterface = destination.TypeKind == TypeKind.Interface;

            // Roslyn merges what it writes in a file's target frameworks, and leaves a using that only one of them needs.
            before = RefactoringGuards.WithoutSiblings(before, before.GetDocument(destination.DeclaringSyntaxReferences.Select(d => snapshot.Solution.GetDocument(d.SyntaxTree)).OfType<Document>().First().Id)?.Project ?? document.Project);
            if (isInterface && members.FirstOrDefault(m => m is IFieldSymbol || m.IsStatic || m.DeclaredAccessibility != Accessibility.Public) is { } hidden)
            {
                throw Refused($"{SymbolFormatter.Display(hidden)} cannot be in {destination.ToDisplayString()}: only public instance methods, properties and events can.", "Leave it out, or make it public first.");
            }

            if (members.FirstOrDefault(m => destination.GetMembers(m.Name).Any(d => SameSignature(d, m))) is { } known)
            {
                throw Refused($"{SymbolFormatter.Display(destination)} already declares {known.ToDisplayString(SymbolFormatter.Member)}.", "Leave it out of members.");
            }

            title = $"pull {names} of {SymbolFormatter.Display(type)} up to {SymbolFormatter.Display(destination)}";
            after = await RunAsync(before.GetDocument(document.Id)!, trigger, "PullMemberUp", "Pull members up", (answer, _) =>
            {
                var result = RoslynHost.TypeOf(answer, "Microsoft.CodeAnalysis.PullMemberUp.MemberAnalysisResult");
                var makeAbstract = asAbstract && !isInterface;
                return RoslynHost.New(answer, destination, RoslynHost.ArrayOf(result, members.Select(m => RoslynHost.New(result, m, false, false, makeAbstract, makeAbstract && !destination.IsAbstract))));
            }, $"Roslyn offers no way to pull {names} of {SymbolFormatter.Display(type)} up.", cancellationToken);
        }

        var notes = new List<string>();
        if (destination is { TypeKind: TypeKind.Class, IsAbstract: false } && asAbstract)
        {
            notes.Add($"{destination.Name} becomes abstract: nothing can create one any more");
        }

        if (destination?.TypeKind != TypeKind.Interface && !asAbstract)
        {
            if (type.IsRecord && members.Any(m => m is IFieldSymbol or IPropertySymbol && !m.IsStatic && m.DeclaredAccessibility == Accessibility.Public))
            {
                notes.Add($"{type.Name} is a record: its ToString writes the base's members first, so their order changes");
            }

            await NoteInitializersAsync(snapshot.Solution, members, notes, cancellationToken);
        }

        return await FinishAsync(snapshot, document, before, after, newBaseClass, title, new Pull(type, members, destination, asAbstract && destination is { TypeKind: TypeKind.Class, IsAbstract: false }), notes, keepTrailing: true, root, cancellationToken);
    }

    // What a change is checked against: the type, the members that leave it, and the base they go to when it exists.
    private sealed record Pull(INamedTypeSymbol Type, IReadOnlyList<ISymbol> Members, INamedTypeSymbol? Destination, bool BecomesAbstract);

    private static FarolException Conditional(ISymbol member) => Refused(
        $"{SymbolFormatter.Display(member)} is inside an #if of its type: where the condition is false, the code would not compile.", "Leave it out of members, or move it by hand with its #if.");

    // Whether an #if that does not hold the whole type decides whether the member exists.
    private static bool IsConditional(ISymbol member, INamedTypeSymbol type) =>
        member.DeclaringSyntaxReferences.Any(m => type.DeclaringSyntaxReferences.FirstOrDefault(t => t.SyntaxTree == m.SyntaxTree && t.Span.Contains(m.Span)) is { } holder
            && Open(m.SyntaxTree, m.Span.Start) > Open(m.SyntaxTree, holder.Span.Start));

    private static int Open(SyntaxTree tree, int position)
    {
        var open = 0;
        foreach (var line in tree.GetText().Lines.TakeWhile(l => l.Start < position))
        {
            var text = line.ToString().TrimStart();
            if (text.StartsWith('#'))
            {
                var directive = text[1..].Replace(" ", string.Empty, StringComparison.Ordinal);
                open += directive.StartsWith("endif", StringComparison.OrdinalIgnoreCase) ? -1 : directive.StartsWith("if", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            }
        }

        return open;
    }

    // Whether the file annotates nullable references, when that is not the project's own setting; otherwise null.
    private static async Task<bool?> NullableAsync(Document document, SyntaxNode declaration, CancellationToken cancellationToken)
    {
        if (document.Project.CompilationOptions is not CSharpCompilationOptions options || await document.GetSemanticModelAsync(cancellationToken) is not { } model)
        {
            return null;
        }

        var here = model.GetNullableContext(declaration.SpanStart).AnnotationsEnabled();
        return here == options.NullableContextOptions.AnnotationsEnabled() ? null : here;
    }

    // A type's initializers run before its base's, so one that moves to the base runs later than those left behind.
    private static async Task NoteInitializersAsync(Solution solution, IReadOnlyList<ISymbol> members, List<string> notes, CancellationToken cancellationToken)
    {
        var moved = new List<string>();
        foreach (var member in members)
        {
            var node = await member.DeclaringSyntaxReferences[0].GetSyntaxAsync(cancellationToken);
            var value = (node as CS.VariableDeclaratorSyntax)?.Initializer?.Value ?? (node as CS.PropertyDeclarationSyntax)?.Initializer?.Value;
            if (value is null || solution.GetDocument(node.SyntaxTree) is not { } document)
            {
                continue;
            }

            var model = (await document.GetSemanticModelAsync(cancellationToken))!;
            if (model.GetOperation(value, cancellationToken) is not { } operation || new MovedCode(operation) is { IsImpureCode: true } or { ReadsState: true })
            {
                moved.Add(member.Name);
            }
        }

        if (moved.Count > 0)
        {
            notes.Add($"the initializers of {string.Join(", ", moved)} now run with the base's, after those left in the type: check that their order does not matter");
        }
    }

    private static bool SameSignature(ISymbol a, ISymbol b) =>
        a is not IMethodSymbol one || b is not IMethodSymbol other
        || (one.Arity == other.Arity && one.Parameters.Length == other.Parameters.Length
            && one.Parameters.Zip(other.Parameters).All(p => p.First.RefKind == p.Second.RefKind && SymbolEqualityComparer.Default.Equals(p.First.Type, p.Second.Type)));

    // Where a change can break or rebind something. Errors: the types below the destination and the files that name it or
    // the members. Names: every file that writes the name of a member or of the new type, whatever it means there.
    private sealed record Reach(HashSet<DocumentId> Errors, HashSet<DocumentId> Names, List<(ProjectId Project, string Id)> Types);

    private static async Task<Reach> ReachAsync(Solution solution, Project source, Pull pull, string? newType, CancellationToken cancellationToken)
    {
        var reach = new Reach([], [], []);
        var graph = solution.GetProjectDependencyGraph();
        var projects = new HashSet<ProjectId>();
        foreach (var symbol in new[] { pull.Type, pull.Destination }.OfType<INamedTypeSymbol>().Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default))
        {
            // Each target framework is a project, and an #if can give it other derived types.
            var home = solution.GetDocument(symbol.OriginalDefinition.DeclaringSyntaxReferences[0].SyntaxTree)?.Project ?? source;
            foreach (var project in solution.Projects.Where(p => p.Id == home.Id || (p.FilePath is not null && string.Equals(p.FilePath, home.FilePath, StringComparison.OrdinalIgnoreCase))))
            {
                projects.Add(project.Id);
                projects.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(project.Id));
                if (pull.Members.Count == 0 || await TypeInAsync(project, SymbolFormatter.Id(symbol.OriginalDefinition), cancellationToken) is not { } type)
                {
                    continue;
                }

                var below = type.TypeKind == TypeKind.Interface
                    ? (await SymbolFinder.FindImplementationsAsync(type, solution, transitive: true, cancellationToken: cancellationToken))
                        .Concat(await SymbolFinder.FindDerivedInterfacesAsync(type, solution, transitive: true, cancellationToken: cancellationToken))
                    : await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, cancellationToken: cancellationToken);
                foreach (var one in below.Append(type))
                {
                    foreach (var document in one.DeclaringSyntaxReferences.Select(d => solution.GetDocument(d.SyntaxTree)).OfType<Document>().Where(d => d is not SourceGeneratedDocument))
                    {
                        reach.Errors.Add(document.Id);
                        reach.Types.Add((document.Project.Id, SymbolFormatter.Id(one.OriginalDefinition)));
                    }
                }

                // Only a base that becomes abstract breaks code that names it. Another use that breaks loses its member.
                if (pull.BecomesAbstract && ReferenceEquals(symbol, pull.Destination))
                {
                    foreach (var reference in await SymbolFinder.FindReferencesAsync(type, solution, cancellationToken))
                    {
                        reach.Errors.UnionWith(reference.Locations.Where(l => l.Document is not SourceGeneratedDocument).Select(l => l.Document.Id));
                    }
                }
            }
        }

        var written = Written(pull, newType);
        foreach (var document in projects.Select(p => solution.GetProject(p)!).SelectMany(p => p.Documents))
        {
            if (written.IsMatch((await document.GetTextAsync(cancellationToken)).ToString()))
            {
                reach.Names.Add(document.Id);
            }
        }

        reach.Names.UnionWith(reach.Errors);
        return reach;
    }

    // What a file that can use a pulled member or the new type has in its text: the name, or the syntax that runs it unnamed.
    private static Regex Written(Pull pull, string? newType)
    {
        var words = NamesOf(pull, newType).Select(n => $@"(?<!\w){Regex.Escape(n)}(?!\w)").Concat(pull.Members.Select(m => Syntax(m)).OfType<string>()).Distinct();
        return new Regex(string.Join('|', words), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static IEnumerable<string> NamesOf(Pull pull, string? newType) =>
        pull.Members.Where(m => m is not IPropertySymbol { IsIndexer: true }).Select(m => m.Name).Append(newType).OfType<string>().Distinct();

    // The syntax that runs a member of this name without writing it, or null.
    private static string? Syntax(ISymbol member) => member switch
    {
        IPropertySymbol { IsIndexer: true } => @"[\[(]",
        { Name: "GetEnumerator" or "GetAsyncEnumerator" or "MoveNext" or "MoveNextAsync" or "Current" } => @"\bfor\s?each\b",
        { Name: "GetAwaiter" } => @"\bawait\b",
        { Name: "Deconstruct" } => @"\(",
        { Name: "Add" } => @"\bnew\b",
        { Name: "Select" or "SelectMany" or "Where" or "Join" or "GroupJoin" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or "GroupBy" or "Cast" } => @"\bfrom\b",
        _ => null,
    };

    private static async Task<INamedTypeSymbol?> TypeInAsync(Project? project, string id, CancellationToken cancellationToken) =>
        project is not null && await project.GetCompilationAsync(cancellationToken) is { } compilation
            ? DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation).OfType<INamedTypeSymbol>().OrderBy(t => SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, compilation.Assembly) ? 0 : 1).FirstOrDefault()
            : null;

    /// <summary>
    /// What the code names before the change and no longer names after it: a member's body bound to the base's own field
    /// of the same name, a call that now picks the overload left in the derived type, an extension method that a member
    /// of the base now hides. The files that change are compared together, as code moves between them.
    /// </summary>
    private static async Task<List<(string Key, string? File)>> LostAsync(
        Solution before, Solution after, Reach reach, Pull pull, string? newType, Dictionary<string, string> moved, CancellationToken cancellationToken)
    {
        // A file that does not change can only lose a name it writes, or a member it runs unnamed.
        var names = NamesOf(pull, newType).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unnamed = pull.Members.Any(m => Syntax(m) is not null);
        bool Affected(SyntaxNode node) => (node is CS.SimpleNameSyntax cs && names.Contains(cs.Identifier.ValueText)) || (node is VB.SimpleNameSyntax vb && names.Contains(vb.Identifier.ValueText)) || (unnamed && RefactoringGuards.RunsUnnamed(node));
        var changes = after.GetChanges(before).GetProjectChanges().ToList();
        var changed = changes.SelectMany(p => p.GetChangedDocuments()).ToHashSet();
        var lost = await CompareAsync(changed, changed.Concat(changes.SelectMany(p => p.GetAddedDocuments())), null);

        // Each file is compared apart, a few at a time: hundreds can write a common name.
        var others = reach.Names.Except(changed).Select(id => (Id: id, File: before.GetDocument(id)!.FilePath)).OrderBy(o => o.File, StringComparer.OrdinalIgnoreCase).ToList();
        var found = new List<(string Key, string? File)>[others.Count];
        await Parallel.ForAsync(0, others.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8), CancellationToken = cancellationToken },
            async (i, _) => found[i] = await CompareAsync([others[i].Id], [others[i].Id], others[i].File));
        return [.. lost, .. found.SelectMany(f => f)];

        async Task<List<(string Key, string? File)>> CompareAsync(IEnumerable<DocumentId> old, IEnumerable<DocumentId> now, string? file)
        {
            var expected = await MeaningAsync(before, old, moved, file is null ? null : Affected, cancellationToken);
            var actual = expected.Count == 0 ? expected : await MeaningAsync(after, now, moved, file is null ? null : Affected, cancellationToken);
            return [.. expected.Where(e => actual.GetValueOrDefault(e.Key) < e.Value).Select(e => (e.Key, file))];
        }
    }

    // The key each pulled member has under its new type, in every target framework.
    private static async Task<Dictionary<string, string>> MovedKeysAsync(Solution after, Project source, Pull pull, string? newType, CancellationToken cancellationToken)
    {
        var moved = new Dictionary<string, string>(StringComparer.Ordinal);
        var compilation = (await after.GetProject(source.Id)!.GetCompilationAsync(cancellationToken))!;
        var from = SymbolFormatter.Id(pull.Type)[2..];
        var into = pull.Destination is { } known ? await TypeInAsync(after.GetProject(source.Id), SymbolFormatter.Id(known.OriginalDefinition), cancellationToken)
            : DocumentationCommentId.GetFirstSymbolForDeclarationId(SymbolFormatter.Id(pull.Type), compilation) is INamedTypeSymbol { BaseType: { } created } && created.Name == newType ? created.OriginalDefinition
            : null;
        foreach (var member in pull.Members)
        {
            // Another arity or other type parameters change the ID, so the member is looked up when its name is enough.
            var key = RefactoringGuards.Key(member);
            var target = into is null ? key : key.Replace($":{from}.", $":{SymbolFormatter.Id(into)[2..]}.", StringComparison.Ordinal);
            var same = into?.GetMembers(member.Name).Where(m => m.Kind == member.Kind).ToList() ?? [];
            moved[key] = same.Count == 1 ? RefactoringGuards.Key(same[0]) : target;
        }

        return moved;
    }

    // Counter<int> and Counter<string> each have their own static field, until it is in a base that is the same for both.
    private static async Task CheckStaticsAsync(Solution after, Project source, Pull pull, string? newType, CancellationToken cancellationToken)
    {
        if (pull.Type.Arity == 0 || pull.Members.FirstOrDefault(HoldsState) is not { } state || await TypeInAsync(after.GetProject(source.Id), SymbolFormatter.Id(pull.Type), cancellationToken) is not { } type)
        {
            return;
        }

        var into = type.BaseType;
        while (into is not null && (pull.Destination is { } known ? SymbolFormatter.Id(into.OriginalDefinition) != SymbolFormatter.Id(known.OriginalDefinition) : into.Name != newType))
        {
            into = into.BaseType;
        }

        if (into is not null && type.TypeParameters.Any(p => !Names(into, p)))
        {
            throw Refused($"{SymbolFormatter.Display(state)} is static in a generic type: each {pull.Type.ToDisplayString()} has its own, and all of them would share the one in {into.Name}.", "Leave it out of members.");
        }

        bool HoldsState(ISymbol member) => member.IsStatic && (member is IFieldSymbol { IsConst: false } or IEventSymbol { AddMethod.IsImplicitlyDeclared: true }
            || (member is IPropertySymbol && pull.Type.GetMembers().OfType<IFieldSymbol>().Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, member))));
        static bool Names(ITypeSymbol used, ITypeParameterSymbol parameter) => used switch
        {
            INamedTypeSymbol named => named.TypeArguments.Any(a => Names(a, parameter)),
            IArrayTypeSymbol array => Names(array.ElementType, parameter),
            _ => SymbolEqualityComparer.Default.Equals(used, parameter),
        };
    }

    /// <summary>
    /// Refuses a change after which an object runs another member without any code naming it: an override pulled to a base
    /// becomes the one of every type below it, and a member can start to implement an interface's.
    /// </summary>
    private static async Task CheckDispatchAsync(Solution before, Solution after, Reach reach, Dictionary<string, string> moved, CancellationToken cancellationToken)
    {
        foreach (var (project, id) in reach.Types.Distinct())
        {
            if (await TypeInAsync(before.GetProject(project), id, cancellationToken) is not { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } old
                || await TypeInAsync(after.GetProject(project), id, cancellationToken) is not { } now)
            {
                continue;
            }

            var runs = Runs(now, moved);
            foreach (var (slot, member) in Runs(old, moved))
            {
                if (runs.TryGetValue(slot, out var other) && other != member)
                {
                    throw Refused($"After the change, {SymbolFormatter.Display(old)} would run {Named(other)} where it runs {(member.Length == 0 ? "the interface's own code" : Named(member))} now.", "Override the member in that type first, or leave it out of members.");
                }
            }
        }
    }

    // The member an object of the type runs for each virtual member and each interface member.
    private static Dictionary<string, string> Runs(INamedTypeSymbol type, Dictionary<string, string> moved)
    {
        var runs = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers().Where(m => HasSlot(m) && (m.IsVirtual || m.IsOverride || m.IsAbstract)))
            {
                var slot = member;
                while (Overridden(slot) is { } overridden)
                {
                    slot = overridden;
                }

                runs.TryAdd(Key(slot), Key(member));
            }
        }

        foreach (var member in type.AllInterfaces.SelectMany(i => i.GetMembers()).Where(m => HasSlot(m) && !m.IsStatic))
        {
            runs.TryAdd("for " + Key(member), type.FindImplementationForInterfaceMember(member) is { } implementation ? Key(implementation) : string.Empty);
        }

        return runs;

        string Key(ISymbol symbol) => RefactoringGuards.Key(symbol) is var key && moved.TryGetValue(key, out var target) ? target : RefactoringGuards.Key(symbol);
        static bool HasSlot(ISymbol member) => member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } or IPropertySymbol or IEventSymbol;
        static ISymbol? Overridden(ISymbol member) => member switch
        {
            IMethodSymbol method => method.OverriddenMethod,
            IPropertySymbol property => property.OverriddenProperty,
            IEventSymbol @event => @event.OverriddenEvent,
            _ => null,
        };
    }

    private static FarolException Rebinds(List<(string Key, string? File)> lost, Dictionary<string, string> moved, string root)
    {
        // A member names what went wrong better than the operator around it, and is named as it is written now.
        var members = lost.FindAll(l => !l.Key.StartsWith("operator ", StringComparison.Ordinal));
        var original = moved.GroupBy(m => m.Value).ToDictionary(g => g.Key, g => g.First().Key, StringComparer.Ordinal);
        var named = members.Count == 0 ? "an operator" : string.Join(", ", members.Select(l => Named(original.GetValueOrDefault(l.Key, l.Key))).Distinct().Take(3));
        var file = (members.Count == 0 ? lost : members)[0].File;
        return Refused(
            $"After the change, code that uses {named}{(file is null ? string.Empty : $" in {DisplayPath.From(root, file)}")} would use something else: a name or a call binds differently from the base type.",
            "Pull that member too, or rename one of the two first (dotnet_rename).");
    }

    // "Field F:Shop.Square._scale" is Shop.Square._scale to a reader.
    private static string Named(string key) => key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..];

    private static async Task<Dictionary<string, int>> MeaningAsync(Solution solution, IEnumerable<DocumentId> documents, Dictionary<string, string> moved, Func<SyntaxNode, bool>? only, CancellationToken cancellationToken)
    {
        var meaning = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in documents)
        {
            var document = solution.GetDocument(id)!;
            if (await document.GetSyntaxRootAsync(cancellationToken) is not { } root || await document.GetSemanticModelAsync(cancellationToken) is not { } model)
            {
                continue;
            }

            foreach (var (key, count) in RefactoringGuards.Meaning(root, model, cancellationToken, exact: true, only))
            {
                // "Method M:Dog.Echo``1(``0) of int" follows its method.
                var of = key.IndexOf(" of ", StringComparison.Ordinal);
                var name = of < 0 ? moved.GetValueOrDefault(key, key) : moved.GetValueOrDefault(key[..of], key[..of]) + key[of..];
                meaning[name] = meaning.GetValueOrDefault(name) + count;
            }
        }

        return meaning;
    }

    private static INamedTypeSymbol Destination(INamedTypeSymbol type, string? to, Solution solution, string root)
    {
        var bases = new List<INamedTypeSymbol>();
        for (var current = type.BaseType; current is { SpecialType: not SpecialType.System_Object }; current = current.BaseType)
        {
            bases.Add(current);
        }

        bases.AddRange(type.AllInterfaces);
        var known = bases.Count == 0 ? $"{type.Name} has no base class or interface: pass newBaseClass, or run dotnet_extract_interface." : $"{type.Name} has {string.Join(", ", bases.Select(b => b.ToDisplayString()))}.";
        var wanted = to?.Trim();
        var matches = wanted is null
            ? bases.FindAll(b => InSource(b, solution))
            : bases.FindAll(b => b.Name == wanted || b.ToDisplayString() == wanted || b.OriginalDefinition.ToDisplayString() == wanted || SymbolFormatter.Id(b.OriginalDefinition) == SymbolFormatter.NormalizeId(wanted));
        if (matches.Count != 1)
        {
            throw Refused(
                wanted is null ? $"{SymbolFormatter.Display(type)} has {(matches.Count == 0 ? "no base type in the solution" : "several base types in the solution")}: say where the members go."
                    : matches.Count == 0 ? $"'{wanted}' is not a base class or an interface of {SymbolFormatter.Display(type)}." : $"'{wanted}' names {matches.Count} base types of {SymbolFormatter.Display(type)}: pass the full name.",
                known);
        }

        var destination = matches[0];
        if (!InSource(destination, solution))
        {
            throw Refused($"{destination.ToDisplayString()} is not declared in the solution's source.", "Pass a base type of the solution, or newBaseClass.");
        }

        if (destination.Language != type.Language)
        {
            throw Refused($"{destination.ToDisplayString()} at {SymbolFormatter.Location(destination, root)} is Visual Basic, and Farol does not translate members.", "Move the members by hand, then run dotnet_check.");
        }

        return destination;
    }

    private static bool InSource(INamedTypeSymbol type, Solution solution) =>
        type.DeclaringSyntaxReferences.Any(d => solution.GetDocument(d.SyntaxTree) is { FilePath: not null } document && document is not SourceGeneratedDocument);

    private static INamedTypeSymbol TypeOf(ISymbol symbol, string takes)
    {
        var type = (symbol as INamedTypeSymbol)?.OriginalDefinition ?? throw Refused($"{takes} a type; {SymbolFormatter.Display(symbol)} is not one.", "Pass a type, e.g. OrderCalculator.");
        return !type.Locations.Any(l => l.IsInSource) ? throw Refused($"{SymbolFormatter.Display(type)} is not declared in the workspace's source.", "Pass a type of the solution.")
            : type.ContainingType is { } outer ? throw Refused($"{SymbolFormatter.Display(type)} is nested in {outer.Name}: Farol does this for top-level types.", "Move it out of the other type first.")
            : type;
    }

    private static async Task<(Document Document, SyntaxNode Declaration)> DeclarationAsync(Solution solution, INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (solution.GetDocument(reference.SyntaxTree) is { FilePath: not null } document && document is not SourceGeneratedDocument)
            {
                return (document, await reference.GetSyntaxAsync(cancellationToken));
            }
        }

        throw Refused($"{SymbolFormatter.Display(type)} is not declared in a file of the workspace.", "Pass a type of the solution.");
    }

    private static string FileName(string typeName, Document beside) => typeName + Path.GetExtension(beside.FilePath);

    private static void CheckNewType(INamedTypeSymbol type, Document document, string name, string root)
    {
        var visualBasic = type.Language == LanguageNames.VisualBasic;
        if (!(visualBasic ? VisualBasicFacts.IsValidIdentifier(name) && VisualBasicFacts.GetKeywordKind(name) == Microsoft.CodeAnalysis.VisualBasic.SyntaxKind.None
            : CSharpFacts.IsValidIdentifier(name) && CSharpFacts.GetKeywordKind(name) == Microsoft.CodeAnalysis.CSharp.SyntaxKind.None))
        {
            throw Refused($"'{name}' is not a type name.", "Pass an identifier, without a namespace: the new type goes in the namespace of the one it comes from.");
        }

        var clash = type.ContainingNamespace.GetTypeMembers().FirstOrDefault(t => t.Arity <= type.Arity && string.Equals(t.Name, name, visualBasic ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        if (clash is not null)
        {
            throw new FarolException(ErrorCodes.Conflict, $"{type.ContainingNamespace.ToDisplayString()} already has {SymbolFormatter.Display(clash)} at {SymbolFormatter.Location(clash, root)}. Nothing was written.", "Pick another name.");
        }

        var path = Path.Combine(Path.GetDirectoryName(document.FilePath)!, FileName(name, document));
        if (File.Exists(path))
        {
            throw new FarolException(ErrorCodes.Conflict, $"{DisplayPath.From(root, path)} already exists. Nothing was written.", "Pick another name, or move that file first.");
        }
    }

    private static async Task<Solution> RunAsync(Document document, SyntaxNode at, string provider, string title, RoslynHost.Answer answer, string notOffered, CancellationToken cancellationToken)
    {
        // Roslyn offers these on the name of the declaration.
        var name = at switch
        {
            CS.BaseTypeDeclarationSyntax type => type.Identifier.Span,
            CS.MethodDeclarationSyntax method => method.Identifier.Span,
            CS.PropertyDeclarationSyntax property => property.Identifier.Span,
            CS.IndexerDeclarationSyntax indexer => indexer.ThisKeyword.Span,
            CS.EventDeclarationSyntax @event => @event.Identifier.Span,
            CS.VariableDeclaratorSyntax field => field.Identifier.Span,
            VB.TypeStatementSyntax type => type.Identifier.Span,
            _ => at.Span,
        };
        try
        {
            return await RoslynHost.AnsweringAsync(answer, async () =>
            {
                var actions = await RefactoringGuards.ActionsAsync(provider, document, name, cancellationToken);
                var action = actions.Find(a => a.Action.Title.StartsWith(title, StringComparison.Ordinal) && a.Action is CodeActionWithOptions).Action
                    ?? throw Refused(notOffered, "Make the change by hand, then run dotnet_check.");
                return await RefactoringGuards.ChangedAsync(action, cancellationToken) ?? throw Refused(notOffered, "Make the change by hand, then run dotnet_check.");
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NullReferenceException or NotSupportedException)
        {
            throw Refused($"Roslyn cannot do it here: {ex.Message}", "Make the change by hand, then run dotnet_check.");
        }
    }

    /// <summary>
    /// The result on the whole solution: the new type's file written as the declaring file is, listed by a classic
    /// project, and the change refused when it adds an error in any target framework.
    /// </summary>
    private static async Task<RefactoringResult> FinishAsync(
        WorkspaceSnapshot snapshot, Document source, Solution before, Solution after, string? newType, string title, Pull pull, List<string> notes, bool keepTrailing, string root, CancellationToken cancellationToken)
    {
        var solution = snapshot.Solution;
        foreach (var id in after.GetChanges(before).GetProjectChanges().SelectMany(p => p.GetChangedDocuments()).ToList())
        {
            after = await TidiedAsync(before.GetDocument(id)!, after.GetDocument(id)!, keepTrailing, cancellationToken);
        }

        var changed = await RefactoringGuards.WithTextsAsync(solution, before, after, cancellationToken);
        var project = snapshot.Projects.Get(source.Project.Id) ?? throw Refused($"{source.Name} is not in a project of the workspace.", "Pass a type of the solution.");
        var directory = Path.GetDirectoryName(project.FilePath)!;
        var added = new List<(string, string)>();
        string? projectText = null;
        if (newType is not null)
        {
            var created = after.GetDocument(after.GetChanges(before).GetProjectChanges().SelectMany(p => p.GetAddedDocuments()).Single())!;
            var path = Path.Combine(Path.GetDirectoryName(source.FilePath)!, FileName(newType, source));
            var text = await MoveTypeRefactoring.InStyleOfAsync(created, source, cancellationToken);
            if (await NullableAsync(source, (await DeclarationAsync(solution, pull.Type, cancellationToken)).Declaration, cancellationToken) is { } annotated)
            {
                var lineBreak = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                text = $"#nullable {(annotated ? "enable" : "disable")}{lineBreak}{lineBreak}{text}";
            }

            var folders = Path.GetRelativePath(directory, Path.GetDirectoryName(path)!).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Where(f => f != ".").ToList();
            var compiling = solution.GetDocumentIdsWithFilePath(source.FilePath!).Select(d => d.ProjectId).Distinct().ToList();
            foreach (var id in compiling)
            {
                changed = changed.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(path), text, folders, path);
            }

            projectText = MoveTypeRefactoring.ProjectItems.AddBeside(project, compiling.Select(snapshot.Projects.Get).OfType<ProjectEntry>(), source.FilePath!, path);
            if (projectText is not null)
            {
                added.Add((path, project.FilePath));
            }
        }

        // The checks read the change in every target framework that compiles the files.
        var everywhere = changed;
        foreach (var id in changed.GetChanges(solution).GetProjectChanges().SelectMany(p => p.GetChangedDocuments()).ToList())
        {
            var text = await changed.GetDocument(id)!.GetTextAsync(cancellationToken);
            foreach (var linked in solution.GetDocument(id)!.GetLinkedDocumentIds())
            {
                everywhere = everywhere.WithDocumentText(linked, text);
            }
        }

        var reach = await ReachAsync(solution, source.Project, pull, newType, cancellationToken);
        var moved = await MovedKeysAsync(everywhere, source.Project, pull, newType, cancellationToken);
        var lost = await LostAsync(solution, everywhere, reach, pull, newType, moved, cancellationToken);
        if (newType is not null && lost.Find(l => l.Key.StartsWith("NamedType ", StringComparison.Ordinal) && l.Key.Split('.', ':')[^1].Split('`')[0] == newType) is { Key: not null } hidden)
        {
            throw new FarolException(ErrorCodes.Conflict, $"The new {newType} would take the place of {Named(hidden.Key)} in code that uses it{(hidden.File is null ? string.Empty : $", such as {DisplayPath.From(root, hidden.File)}")}. Nothing was written.", "Pick another name.");
        }

        var errors = await RefactoringGuards.NewErrorsAsync(solution, everywhere, reach.Errors, cancellationToken);
        if (errors.Count > 0)
        {
            throw Refused($"The change would not compile: {RefactoringGuards.Describe(errors)}.", "Take the members the errors name too, make a private one protected, or change the code first.");
        }

        if (lost.Count > 0)
        {
            throw Rebinds(lost, moved, root);
        }

        await CheckStaticsAsync(everywhere, source.Project, pull, newType, cancellationToken);
        await CheckDispatchAsync(solution, everywhere, reach, moved, cancellationToken);

        var encoding = (await source.GetTextAsync(cancellationToken)).Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var computed = await CodeActionEditor.ComputeAsync(snapshot, changed, encoding, cancellationToken);
        var edits = MoveTypeRefactoring.Finish(computed.Files, [], project, projectText, encoding);
        return new RefactoringResult(title, new CodeActionChanges(edits, computed.NotApplied), [], notes) { Added = added };
    }

    // Roslyn leaves blank lines where a member was and after what it adds. They go, unless that would touch the code: a
    // blank line can be inside a string.
    private static async Task<Solution> TidiedAsync(Document before, Document after, bool keepTrailing, CancellationToken cancellationToken)
    {
        var text = await after.GetTextAsync(cancellationToken);
        var tidy = after.WithText(Microsoft.CodeAnalysis.Text.SourceText.From(UnifiedDiff.WithoutExtraBlankLines((await before.GetTextAsync(cancellationToken)).ToString(), text.ToString(), keepTrailing), text.Encoding));
        var tokens = (await after.GetSyntaxRootAsync(cancellationToken))!.DescendantTokens().Select(t => t.Text);
        return (await tidy.GetSyntaxRootAsync(cancellationToken))!.DescendantTokens().Select(t => t.Text).SequenceEqual(tokens) ? tidy.Project.Solution : after.Project.Solution;
    }

    private static FarolException Refused(string message, string hint) => new(ErrorCodes.InvalidArgument, message, hint);
}
