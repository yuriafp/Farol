using System.Xml.Linq;
using Farol.Core;

namespace Farol.Engine.Legacy;

/// <summary>What a config transform (Web.Staging.config) sets for its environment, and what it does that a JSON file cannot say.</summary>
public sealed record ConfigTransformReport(string Name, IReadOnlyList<ConfigValue> Values, IReadOnlyList<string> NotApplied);

/// <summary>
/// Reads the appSettings and connectionStrings changes of an XDT transform. Only the plain ones are applied: a section
/// replaced whole, an entry inserted, and one replaced, or its value set, by its own key.
/// </summary>
public static class ConfigTransform
{
    private static readonly XNamespace Xdt = "http://schemas.microsoft.com/XML-Document-Transform";

    public static ConfigTransformReport Read(string path, string name, IReadOnlyList<ConfigValue> baseValues)
    {
        ArgumentNullException.ThrowIfNull(baseValues);
        XElement root;
        try
        {
            root = ConfigInspector.Load(path);
        }
        catch (FarolException ex)
        {
            return new ConfigTransformReport(name, [], [ex.Message]);
        }

        var values = new List<ConfigValue>();
        var not = new List<string>();
        if (Attribute(root, "Transform") is { } whole)
        {
            return new ConfigTransformReport(name, [], [$"the whole file: {whole}"]);
        }

        foreach (var section in root.Elements())
        {
            var connection = section.Name.LocalName == "connectionStrings";
            if (!connection && section.Name.LocalName != "appSettings")
            {
                if (section.DescendantsAndSelf().Any(e => Attribute(e, "Transform") is not null))
                {
                    not.Add(section.Name.LocalName);
                }

                continue;
            }

            Section(section, connection, [.. baseValues.Where(v => v.IsConnectionString == connection)], values, not);
        }

        return new ConfigTransformReport(name, values, not);
    }

    private static void Section(XElement section, bool connection, List<ConfigValue> before, List<ConfigValue> values, List<string> not)
    {
        var name = section.Name.LocalName;
        var transform = Attribute(section, "Transform");
        if (transform is not null || Attribute(section, "Locator") is not null)
        {
            if (Attribute(section, "Locator") is not null || !(transform == "Replace" || (transform == "Insert" && before.Count == 0)))
            {
                not.Add($"{name}: {transform ?? Kind(Attribute(section, "Locator")!)}");
                return;
            }

            var replaced = ConfigInspector.Values(section, connection);
            values.AddRange(replaced);
            not.AddRange(before.Where(b => !replaced.Any(r => r.IsKey(b.Name))).Select(b => $"{name} '{b.Name}': removed there, but a JSON file cannot remove a key appsettings.json sets"));
            return;
        }

        var key = connection ? "name" : "key";
        var valueName = connection ? "connectionString" : "value";
        foreach (var entry in section.Elements())
        {
            var id = (string?)entry.Attribute(key);
            var what = $"{name} {(id is null ? $"<{entry.Name.LocalName}>" : $"'{id}'")}";
            var change = Attribute(entry, "Transform");
            var locator = Attribute(entry, "Locator");
            if (change is null)
            {
                not.Add($"{what}: no xdt:Transform, so it changes nothing");
                continue;
            }

            var known = id is not null && before.Any(b => b.Name == id);
            var plain = entry.Name.LocalName == "add" && id is not null
                && (change == "Insert" ? locator is null : (change == "Replace" || Sets(change, valueName)) && locator?.Replace(" ", string.Empty, StringComparison.Ordinal) == $"Match({key})");
            if (!plain || (change != "Replace" && entry.Attribute(valueName) is null))
            {
                not.Add($"{what}: {change}{(locator is null ? string.Empty : $" at {Kind(locator)}")}");
            }
            else if (change != "Insert" && !known)
            {
                not.Add($"{what}: {change}, but the config file has no such entry, so it changes nothing");
            }
            else
            {
                values.Add(ConfigInspector.Value(id!, (string?)entry.Attribute(valueName) ?? string.Empty, connection));
            }
        }
    }

    // SetAttributes, or SetAttributes(value,…) that names the value.
    private static bool Sets(string transform, string valueName) =>
        transform == "SetAttributes"
        || (transform.StartsWith("SetAttributes(", StringComparison.Ordinal) && transform.EndsWith(')')
            && transform["SetAttributes(".Length..^1].Split(',', StringSplitOptions.TrimEntries).Contains(valueName, StringComparer.Ordinal));

    // A locator's kind alone: a condition may compare with the value it replaces.
    private static string Kind(string locator) => locator.IndexOf('(', StringComparison.Ordinal) is var at and > 0 ? locator[..at] : locator;

    private static string? Attribute(XElement element, string name) => (string?)element.Attribute(Xdt + name);
}
