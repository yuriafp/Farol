using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Farol.Engine.Legacy;

/// <summary>A place that reads the config file through ConfigurationManager. Key is null when the code computes it or takes the whole section.</summary>
public sealed record ConfigurationRead(string? Key, bool IsConnectionString, UsageLocation Location);

/// <summary>Finds the AppSettings and ConnectionStrings reads of projects, bound by the compiler, in C# and VB.</summary>
public static class ConfigurationReads
{
    private static readonly HashSet<string> Managers = new(StringComparer.Ordinal)
    {
        "System.Configuration.ConfigurationManager", "System.Configuration.ConfigurationSettings", "System.Web.Configuration.WebConfigurationManager",
    };

    public static async Task<IReadOnlyList<ConfigurationRead>> FindAsync(IEnumerable<Project> projects, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var found = new ConcurrentDictionary<ConfigurationRead, byte>();
        await Parallel.ForEachAsync(projects.SelectMany(p => p.Documents).Where(d => d.FilePath is not null), cancellationToken, async (document, token) =>
        {
            var text = (await document.GetTextAsync(token)).ToString();
            if (!text.Contains("AppSettings", StringComparison.OrdinalIgnoreCase) && !text.Contains("ConnectionStrings", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (await document.GetSyntaxRootAsync(token) is not { } root || await document.GetSemanticModelAsync(token) is not { } model)
            {
                return;
            }

            foreach (var node in root.DescendantNodes())
            {
                var name = node switch { CS.IdentifierNameSyntax cs => cs.Identifier.ValueText, VB.IdentifierNameSyntax vb => vb.Identifier.ValueText, _ => null };
                if (name is null || !(name.Equals("AppSettings", StringComparison.OrdinalIgnoreCase) || name.Equals("ConnectionStrings", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (model.GetSymbolInfo(node, token).Symbol is not IPropertySymbol property || !Managers.Contains(property.ContainingType.ToDisplayString()))
                {
                    continue;
                }

                var key = Argument(node) is { } argument && model.GetConstantValue(argument, token) is { HasValue: true, Value: string constant } ? constant : null;
                var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                found.TryAdd(new ConfigurationRead(key, property.Name == "ConnectionStrings", new UsageLocation(document.FilePath!, line)), 0);
            }
        });
        return [.. found.Keys.OrderBy(r => r.IsConnectionString).ThenBy(r => r.Key is null).ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Location.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Location.Line)];
    }

    // The key: AppSettings["Key"], AppSettings.Get("Key"), and in VB AppSettings("Key").
    private static SyntaxNode? Argument(SyntaxNode name)
    {
        var section = name.Parent switch
        {
            CS.MemberAccessExpressionSyntax cs when cs.Name == name => cs,
            VB.MemberAccessExpressionSyntax vb when vb.Name == name => vb,
            _ => name,
        };
        return section.Parent switch
        {
            CS.ElementAccessExpressionSyntax { ArgumentList.Arguments: [var only] } element when element.Expression == section => only.Expression,
            CS.MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Get", Parent: CS.InvocationExpressionSyntax { ArgumentList.Arguments: [var only] } } => only.Expression,
            VB.InvocationExpressionSyntax { ArgumentList.Arguments: [var only] } invocation when invocation.Expression == section => only.GetExpression(),
            VB.MemberAccessExpressionSyntax { Parent: VB.InvocationExpressionSyntax { ArgumentList.Arguments: [var only] } } member
                when member.Name.Identifier.ValueText.ToUpperInvariant() is "GET" or "ITEM" => only.GetExpression(),
            _ => null,
        };
    }
}
