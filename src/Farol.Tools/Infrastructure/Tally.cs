namespace Farol.Tools.Infrastructure;

/// <summary>
/// How many items share each name, most first: the <see cref="Top"/> names an answer shows, and how many names there
/// are. A summary-first answer leads with these when its list does not fit (spec 006, AC-116, AC-118).
/// </summary>
public sealed record Tally(int Distinct, IReadOnlyList<CountItem> Top)
{
    public static Tally Of<T>(IEnumerable<T> items, Func<T, string> name, int top)
    {
        var counts = items
            .GroupBy(name, StringComparer.Ordinal)
            .Select(g => new CountItem(g.Key, g.Count()))
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .ToList();
        return new Tally(counts.Count, [.. counts.Take(top)]);
    }

    /// <summary>"CS0103 ×20, CS1061 ×12 and 4 more".</summary>
    public override string ToString() =>
        string.Join(", ", Top.Select(c => $"{c.Name} ×{c.Count}")) + (Distinct > Top.Count ? $" and {Distinct - Top.Count} more" : string.Empty);
}

public sealed record CountItem(string Name, int Count);
