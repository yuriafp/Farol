using Farol.Engine.Legacy;
using Farol.Engine.Navigation;
using Microsoft.CodeAnalysis;
using NuGet.Frameworks;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Farol.Engine.Packages;

/// <summary>A public API of a package that the code uses and that another version changed.</summary>
public sealed record PackageApiChange(string Api, string Change, IReadOnlyList<string> Now, IReadOnlyList<UsageLocation> Locations);

/// <summary>Compares two versions of a package on the APIs a project's code uses.</summary>
public static class PackageApiChanges
{
    private const int MaxNow = 3;

    public static async Task<IReadOnlyList<PackageApiChange>> FindAsync(IEnumerable<(Project Project, NuGetFramework Framework)> projects, string oldFolder, string newFolder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var surfaces = new Dictionary<string, Surface>(StringComparer.OrdinalIgnoreCase);
        Surface Read(PackageAssemblies set)
        {
            var key = string.Join('|', set.Files);
            if (!surfaces.TryGetValue(key, out var known))
            {
                var api = PackageApi.Open(set);
                surfaces[key] = known = new Surface(api.ById(), api.ForwardedAway());
            }

            return known;
        }

        var changes = new Dictionary<(string Api, string Change), (IReadOnlyList<string> Now, HashSet<UsageLocation> Locations)>();
        foreach (var (project, framework) in projects)
        {
            if (PackageApi.SelectAssemblies(oldFolder, framework) is not { } oldSet || PackageApi.SelectAssemblies(newFolder, framework) is not { } newSet)
            {
                continue;
            }

            var before = Read(oldSet).Symbols;
            var after = Read(newSet);
            var usages = await ApiUsageScanner.ScanAsync(project, cancellationToken);
            var types = usages.Where(u => before.ContainsKey(SymbolFormatter.NormalizeId(u.Id))).SelectMany(u => u.Locations).Select(l => l.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var usage in usages.Concat(await UnnamedAsync(project, types, cancellationToken)))
            {
                if (!before.TryGetValue(SymbolFormatter.NormalizeId(usage.Id), out var old))
                {
                    continue;
                }

                // A removed type says it once, not for each of its members.
                if (old.ContainingType is { } type && !after.Symbols.ContainsKey(SymbolFormatter.NormalizeId(SymbolFormatter.Id(type))))
                {
                    continue;
                }

                if (Describe(old, after) is not { } change)
                {
                    continue;
                }

                var key = (usage.Display, change.Change);
                if (!changes.TryGetValue(key, out var entry))
                {
                    changes[key] = entry = (change.Now, []);
                }

                entry.Locations.UnionWith(usage.Locations);
            }

            foreach (var (api, change, location) in await DerivedAsync(project, types, before, after, cancellationToken))
            {
                if (!changes.TryGetValue((api, change), out var entry))
                {
                    changes[(api, change)] = entry = ([], []);
                }

                entry.Locations.Add(location);
            }
        }

        return [.. changes.Select(c => new PackageApiChange(c.Key.Api, c.Key.Change, c.Value.Now, [.. c.Value.Locations.OrderBy(l => l.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Line)]))
            .OrderBy(c => c.Change, StringComparer.Ordinal).ThenBy(c => c.Api, StringComparer.Ordinal)];
    }

    // What a new version asks of the code's own types that derive from the package's.
    private static async Task<IReadOnlyList<(string Api, string Change, UsageLocation Location)>> DerivedAsync(
        Project project, HashSet<string> files, IReadOnlyDictionary<string, ISymbol> before, Surface after, CancellationToken cancellationToken)
    {
        var found = new List<(string, string, UsageLocation)>();
        foreach (var document in project.Documents.Where(d => d.FilePath is not null && files.Contains(d.FilePath)))
        {
            if (await document.GetSyntaxRootAsync(cancellationToken) is not { } root || await document.GetSemanticModelAsync(cancellationToken) is not { } model)
            {
                continue;
            }

            foreach (var node in root.DescendantNodes().Where(n => n is CS.TypeDeclarationSyntax or VB.TypeBlockSyntax))
            {
                if (model.GetDeclaredSymbol(node, cancellationToken) is not INamedTypeSymbol own)
                {
                    continue;
                }

                var location = new UsageLocation(document.FilePath!, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
                var bases = new List<INamedTypeSymbol>(own.TypeKind == TypeKind.Interface ? [] : own.AllInterfaces);
                for (var type = own.BaseType; type is not null; type = type.BaseType)
                {
                    bases.Add(type);
                }

                foreach (var type in bases.Select(b => b.OriginalDefinition))
                {
                    var id = SymbolFormatter.NormalizeId(SymbolFormatter.Id(type));
                    if (!before.TryGetValue(id, out var symbol) || symbol is not INamedTypeSymbol old || after.Symbols.GetValueOrDefault(id) is not INamedTypeSymbol now)
                    {
                        continue;
                    }

                    if (now.IsSealed && !old.IsSealed)
                    {
                        found.Add((now.ToDisplayString(PackageApi.TypeNameFormat), "now sealed", location));
                    }

                    if (own.IsAbstract && now.TypeKind != TypeKind.Interface)
                    {
                        continue;
                    }

                    // What the old type already asked for, in the same words, is no news.
                    var asked = Abstract(old).Select(MemberSignature).ToHashSet(StringComparer.Ordinal);
                    var has = own.GetMembers().Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
                    found.AddRange(Abstract(now).Where(m => !asked.Contains(MemberSignature(m)) && !has.Contains(m.Name)).Select(m => (Signature(m), "new to implement", location)));
                }
            }
        }

        return found;
    }

    private static IEnumerable<ISymbol> Abstract(INamedTypeSymbol type) => PackageApi.Members(type).Where(m => m.IsAbstract);

    // The uses the scan leaves out, having no name of their own in the code: constructors, which it gives as their type
    // since that is what a migration replaces, indexers and operators.
    private static async Task<IReadOnlyList<ApiUsage>> UnnamedAsync(Project project, HashSet<string> files, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, (ISymbol Symbol, HashSet<UsageLocation> Locations)>(StringComparer.Ordinal);
        foreach (var document in project.Documents.Where(d => d.FilePath is not null && files.Contains(d.FilePath)))
        {
            if (await document.GetSyntaxRootAsync(cancellationToken) is not { } root || await document.GetSemanticModelAsync(cancellationToken) is not { } model)
            {
                continue;
            }

            foreach (var node in root.DescendantNodes().Where(n => n is CS.BaseObjectCreationExpressionSyntax or CS.ConstructorInitializerSyntax or CS.AttributeSyntax or CS.PrimaryConstructorBaseTypeSyntax
                or CS.ElementAccessExpressionSyntax or CS.BinaryExpressionSyntax or CS.PrefixUnaryExpressionSyntax or CS.PostfixUnaryExpressionSyntax or CS.AssignmentExpressionSyntax or CS.CastExpressionSyntax
                or VB.BinaryExpressionSyntax or VB.UnaryExpressionSyntax or VB.InvocationExpressionSyntax
                or VB.ObjectCreationExpressionSyntax or VB.AttributeSyntax))
            {
                if (model.GetSymbolInfo(node, cancellationToken).Symbol?.OriginalDefinition is { IsImplicitlyDeclared: false } called && !called.Locations.Any(l => l.IsInSource)
                    && called is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.UserDefinedOperator or MethodKind.Conversion } or IPropertySymbol { IsIndexer: true })
                {
                    var id = SymbolFormatter.Id(called);
                    if (!found.TryGetValue(id, out var entry))
                    {
                        found[id] = entry = (called, []);
                    }

                    entry.Locations.Add(new UsageLocation(document.FilePath!, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1));
                }
            }
        }

        return [.. found.Select(f => new ApiUsage(f.Key, string.Empty, string.Empty, f.Value.Symbol.ToDisplayString(PackageApi.SignatureFormat), ApiOrigin.Package, [.. f.Value.Locations]))];
    }

    private sealed record Surface(IReadOnlyDictionary<string, ISymbol> Symbols, IReadOnlySet<string> ForwardedAway);

    private static (string Change, IReadOnlyList<string> Now)? Describe(ISymbol old, Surface after)
    {
        if (after.Symbols.TryGetValue(SymbolFormatter.NormalizeId(SymbolFormatter.Id(old)), out var now))
        {
            return Compare(old, now);
        }

        if (old.ContainingType is null || old is INamedTypeSymbol)
        {
            // Code that names a forwarded type still compiles, against the dependency that has it now.
            return old is INamedTypeSymbol type && after.ForwardedAway.Contains(PackageApi.FullName(type)) ? null : ("removed", []);
        }

        // A member that moved to a base type, or to an interface's base, is found where it was called.
        var container = after.Symbols.GetValueOrDefault(SymbolFormatter.NormalizeId(SymbolFormatter.Id(old.ContainingType))) as INamedTypeSymbol;
        var bases = old is IMethodSymbol { MethodKind: MethodKind.Constructor } ? [] : Bases(container).ToList();
        if (bases.SelectMany(b => b.GetMembers(old.Name)).FirstOrDefault(m => MemberSignature(m) == MemberSignature(old)) is { } moved)
        {
            return Compare(old, moved, sameType: false);
        }

        // Called as an extension, it is found in whatever class of the namespace has it.
        if (old is IMethodSymbol { IsExtensionMethod: true } && after.Symbols.Values.FirstOrDefault(s => s is IMethodSymbol { IsExtensionMethod: true } && s.Name == old.Name
            && MemberSignature(s) == MemberSignature(old) && s.ContainingNamespace.ToDisplayString() == old.ContainingNamespace.ToDisplayString()) is { } elsewhere)
        {
            return ("moved", [Signature(elsewhere)]);
        }

        // A field that became a property, or the other way round, is still read the same way.
        if (old is IFieldSymbol or IPropertySymbol { IsIndexer: false } && container?.GetMembers(old.Name).FirstOrDefault(m => m.Kind != old.Kind && m is IFieldSymbol or IPropertySymbol) is { } other)
        {
            return ("changed", [$"{Signature(other)}, now a {(other is IFieldSymbol ? "field" : "property")}"]);
        }

        return (bases.Exists(b => b.TypeKind == TypeKind.Error) ? "not in this package any more (a base type in another package may have it)" : "removed",
            container is null ? [] : [.. container.GetMembers(old.Name).Concat(bases.SelectMany(b => b.GetMembers(old.Name)))
                .Where(m => m.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal)
                .Select(Signature).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxNow)]);
    }

    private static (string Change, IReadOnlyList<string> Now)? Compare(ISymbol old, ISymbol now, bool sameType = true)
    {
        if (old is INamedTypeSymbol oldType && now is INamedTypeSymbol newType && Kind(oldType) != Kind(newType))
        {
            return ("changed", [$"{Kind(newType)} {Signature(now)} (was {Kind(oldType)})"]);
        }

        if (sameType ? Signature(old) != Signature(now) : MemberSignature(old) != MemberSignature(now))
        {
            return ("changed", [Signature(now)]);
        }

        // The compiler copies a constant's or an optional argument's value into the caller: no error shows a new one.
        if (Values(old) is var was && Values(now) is var values && was != values)
        {
            return ("another value", [$"{values} (was {was})"]);
        }

        return Obsolete(now) is { } message && Obsolete(old) is null ? ("now obsolete", message.Length == 0 ? [] : [message]) : null;
    }

    private static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol? type)
    {
        for (var current = type?.BaseType; current is not null; current = current.BaseType)
        {
            yield return current;
        }

        if (type?.TypeKind == TypeKind.Interface)
        {
            foreach (var inherited in type.AllInterfaces)
            {
                yield return inherited;
            }
        }
    }

    private static string Values(ISymbol symbol) => symbol switch
    {
        IFieldSymbol { HasConstantValue: true } field => Value(field.ConstantValue),
        IMethodSymbol method => string.Join(", ", method.Parameters.Where(p => p.HasExplicitDefaultValue).Select(p => $"{p.Name} = {Value(p.ExplicitDefaultValue)}")),
        _ => string.Empty,
    };

    private static string Value(object? value) => value switch
    {
        null => "null",
        string text => $"\"{text}\"",
        IFormattable number => number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString()!,
    };

    private static string Kind(INamedTypeSymbol type) =>
        (type.TypeKind == TypeKind.Class ? type.IsStatic ? "static " : type.IsAbstract ? "abstract " : string.Empty : string.Empty) + type.TypeKind.ToString().ToLowerInvariant();

    private static readonly SymbolDisplayFormat MemberFormat = PackageApi.MemberFormat.AddGenericsOptions(SymbolDisplayGenericsOptions.IncludeTypeConstraints);
    private static readonly SymbolDisplayFormat SignatureFormat = PackageApi.SignatureFormat.AddGenericsOptions(SymbolDisplayGenericsOptions.IncludeTypeConstraints);

    private static string MemberSignature(ISymbol symbol) => symbol.ToDisplayString(MemberFormat);

    private static string Signature(ISymbol symbol) => symbol.ToDisplayString(SignatureFormat);

    private static string? Obsolete(ISymbol symbol) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass is { Name: "ObsoleteAttribute" }) is { } attribute
            ? attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? string.Empty : string.Empty
            : null;
}
