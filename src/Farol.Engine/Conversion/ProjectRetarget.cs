using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Farol.Core;
using Farol.Engine.Analysis;
using NuGet.Frameworks;

namespace Farol.Engine.Conversion;

/// <summary>
/// Sets the target frameworks of an SDK-style project (spec 006, slice 7), editing its text so the rest of the file stays
/// as written. What only .NET Framework has, the assembly references and the switch that turns the SDK's own off, is
/// conditioned to it, or goes with it.
/// </summary>
public static partial class ProjectRetarget
{
    private const string OnNetFramework = "$([MSBuild]::GetTargetFrameworkIdentifier('$(TargetFramework)')) == '.NETFramework'";

    /// <summary>The frameworks a list names, as the SDK writes them.</summary>
    public static IReadOnlyList<NuGetFramework> Parse(string targetFrameworks)
    {
        ArgumentNullException.ThrowIfNull(targetFrameworks);
        var frameworks = new List<NuGetFramework>();
        foreach (var name in targetFrameworks.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var framework = NuGetFramework.ParseFolder(name);
            if (framework.IsUnsupported || framework.IsAny || framework.IsAgnostic || !Name().IsMatch(name))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, $"'{name}' is not a target framework.", "Pass names such as net10.0, net48;net10.0 or net10.0-windows.");
            }

            // NuGet reads net10 as .NET Framework 1.0.
            if (framework.Framework == FrameworkConstants.FrameworkIdentifiers.Net && (framework.Version.Major is < 2 or > 4))
            {
                var digits = new string([.. name.Where(char.IsAsciiDigit)]);
                throw new FarolException(ErrorCodes.InvalidArgument, $"'{name}' is .NET Framework {framework.Version.Major}.{framework.Version.Minor}, which no SDK builds.", $"Pass net{digits}.0 for .NET {digits}.");
            }

            if (!frameworks.Contains(framework))
            {
                frameworks.Add(framework);
            }
        }

        return frameworks.Count > 0 ? frameworks : throw new FarolException(ErrorCodes.InvalidArgument, "'targetFramework' is empty.", "Pass names such as net10.0 or net48;net10.0.");
    }

    /// <summary>Refuses a target newer than the SDK that will build it.</summary>
    public static void DemandSdk(IReadOnlyList<NuGetFramework> frameworks, string? sdkVersion)
    {
        ArgumentNullException.ThrowIfNull(frameworks);
        if (sdkVersion is null || !int.TryParse(sdkVersion.Split('.')[0], out var major))
        {
            return;
        }

        if (frameworks.FirstOrDefault(f => f.Framework == FrameworkConstants.FrameworkIdentifiers.NetCoreApp && f.Version.Major > major) is { } tooNew)
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"The .NET SDK in use here, {sdkVersion}, cannot build {tooNew.GetShortFolderName()}. Nothing was written.",
                $"Pass a target up to net{major}.0, or install a newer SDK (and check global.json).");
        }
    }

    /// <summary>The projects that reference this one and could not any more, with their target framework.</summary>
    public static IReadOnlyList<string> LostDependents(IEnumerable<(string Name, string TargetFramework)> dependents, IReadOnlyList<NuGetFramework> frameworks)
    {
        ArgumentNullException.ThrowIfNull(dependents);
        return [.. dependents.Where(d => NuGetFrameworkUtility.GetNearest(frameworks, NuGetFramework.Parse(d.TargetFramework), f => f) is null)
            .Select(d => $"{d.Name} ({d.TargetFramework})").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    public static ProjectConversion Retarget(string projectFile, IReadOnlyList<NuGetFramework> frameworks, IReadOnlyList<string> appModels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFile);
        ArgumentNullException.ThrowIfNull(frameworks);
        ArgumentNullException.ThrowIfNull(appModels);
        var name = Path.GetFileName(projectFile);
        var oldText = File.ReadAllText(projectFile);
        XElement root;
        try
        {
            root = XDocument.Parse(oldText).Root!;
        }
        catch (XmlException ex)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"{name} is not valid XML: {ex.Message}");
        }

        if (root.Attribute("Sdk") is null && !root.Elements().Any(e => e.Name.LocalName is "Sdk" || (e.Name.LocalName == "Import" && e.Attribute("Sdk") is not null)))
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"{name} is a classic project, which only builds for .NET Framework.", "Convert it first, with kind=sdk_style, then retarget it.");
        }

        var set = root.Descendants().Where(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks" && e.Parent?.Name.LocalName == "PropertyGroup").ToList();
        var written = Property().Matches(oldText);
        if (set.Count != 1 || written.Count != 1 || set[0].Attribute("Condition") is not null || set[0].Parent!.Attribute("Condition") is not null || set[0].Value.Contains("$(", StringComparison.Ordinal))
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                set.Count == 0
                    ? $"{name} does not set its target framework: a Directory.Build.props or another import does, for every project that reads it. Nothing was written."
                    : $"{name} sets its target framework more than once, under a condition or from another property, so Farol cannot tell what to change. Nothing was written.",
                "Edit it by hand, then run dotnet_check.");
        }

        var names = frameworks.Select(f => f.GetShortFolderName()).ToList();
        var value = string.Join(';', names);
        var element = names.Count == 1 ? "TargetFramework" : "TargetFrameworks";
        if (Same(set[0].Value, frameworks))
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"{name} already targets {set[0].Value.Trim()}.", "Pass targetFramework with another list.");
        }

        var notes = new List<string>();
        var newText = oldText[..written[0].Index] + $"<{element}>{value}</{element}>" + oldText[(written[0].Index + written[0].Length)..];
        var netFramework = frameworks.Any(f => f.Framework == FrameworkConstants.FrameworkIdentifiers.Net);
        if (frameworks.Any(f => f.Framework != FrameworkConstants.FrameworkIdentifiers.Net))
        {
            newText = WithFrameworkOnly(newText, netFramework, notes);
            if (!names.Exists(n => n.Contains("-windows", StringComparison.Ordinal)))
            {
                // The rest of VB's My for Windows is in the Windows desktop's assemblies.
                newText = WindowsMyType().Replace(newText, m =>
                {
                    notes.Add(netFramework ? "MyType now applies to .NET Framework only: on .NET, VB's My for Windows needs a -windows target" : "removed MyType: on .NET, VB's My for Windows needs a -windows target");
                    return netFramework ? $"{m.Groups["indent"].Value}<MyType Condition=\"{OnNetFramework}\">{m.Groups["type"].Value}</MyType>{m.Groups["end"].Value}" : string.Empty;
                });
            }
        }

        if (frameworks.Count > 1)
        {
            // sdk_style keeps the output folder without the target framework's name: two builds would write over each other.
            var before = set[0].Value.Trim();
            var stays = names.Contains(before, StringComparer.OrdinalIgnoreCase);
            newText = SharedOutput().Replace(newText, m =>
            {
                notes.Add(stays
                    ? $"the {before} build keeps its output folder, and each other target framework gets one of its own inside it"
                    : "removed AppendTargetFrameworkToOutputPath: the target frameworks would write to one folder");
                return stays ? $"{m.Groups["indent"].Value}<AppendTargetFrameworkToOutputPath Condition=\"'$(TargetFramework)' == '{before}'\">false</AppendTargetFrameworkToOutputPath>{m.Groups["end"].Value}" : string.Empty;
            });
        }

        if (names.Exists(n => n.Contains("-windows", StringComparison.Ordinal)))
        {
            var lineBreak = oldText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            foreach (var (model, property) in new[] { ("WPF", "UseWPF"), ("WinForms", "UseWindowsForms") })
            {
                if (appModels.Contains(model) && !root.Descendants().Any(e => e.Name.LocalName == property))
                {
                    var at = newText.IndexOf($"</{element}>", StringComparison.Ordinal) + element.Length + 3;
                    var indent = Indent().Match(newText[..newText.IndexOf($"<{element}>", StringComparison.Ordinal)]).Value;
                    newText = newText.Insert(at, $"{lineBreak}{indent}<{property}>true</{property}>");
                    notes.Add($"added {property}, which {model} needs on .NET");
                }
            }
        }

        return new ProjectConversion(projectFile, oldText, newText, [], notes);
    }

    // sdk_style turns the SDK's own references off to keep the project's: on .NET that would leave it with no framework.
    private static string WithFrameworkOnly(string text, bool netFramework, List<string> notes)
    {
        var references = new List<string>();
        var switched = false;
        text = NoImplicitReferences().Replace(text, m =>
        {
            switched = true;
            return netFramework ? $"{m.Groups["indent"].Value}<DisableImplicitFrameworkReferences Condition=\"{OnNetFramework}\">true</DisableImplicitFrameworkReferences>{m.Groups["end"].Value}" : string.Empty;
        });
        text = FrameworkReference().Replace(text, m =>
        {
            references.Add(m.Groups["name"].Value);
            return netFramework ? $"{m.Groups["indent"].Value}<Reference Include=\"{m.Groups["name"].Value}\" Condition=\"{OnNetFramework}\" />{m.Groups["end"].Value}" : string.Empty;
        });
        if (switched)
        {
            notes.Add(netFramework
                ? "DisableImplicitFrameworkReferences now applies to .NET Framework only: on .NET it would leave the project without a framework"
                : "removed DisableImplicitFrameworkReferences: on .NET it would leave the project without a framework");
        }

        if (references.Count > 0)
        {
            notes.Add($"{(netFramework ? "referenced on .NET Framework only" : "removed the .NET Framework references")}: {string.Join(", ", references)}");
        }

        return text;
    }

    private static bool Same(string written, IReadOnlyList<NuGetFramework> frameworks)
    {
        var now = written.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(NuGetFramework.ParseFolder).ToHashSet();
        return now.SetEquals(frameworks);
    }

    [GeneratedRegex(@"<TargetFrameworks?>[^<]*</TargetFrameworks?>", RegexOptions.CultureInvariant)]
    private static partial Regex Property();

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    [GeneratedRegex(@"(?<indent>[ \t]*)<AppendTargetFrameworkToOutputPath>\s*false\s*</AppendTargetFrameworkToOutputPath>(?<end>(?:[ \t]*\r?\n)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SharedOutput();

    [GeneratedRegex(@"[ \t]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Indent();

    [GeneratedRegex(@"(?<indent>[ \t]*)<DisableImplicitFrameworkReferences>\s*true\s*</DisableImplicitFrameworkReferences>(?<end>(?:[ \t]*\r?\n)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoImplicitReferences();

    [GeneratedRegex(@"(?<indent>[ \t]*)<MyType>\s*(?<type>Windows|WindowsForms|WindowsFormsWithCustomSubMain|Console)\s*</MyType>(?<end>(?:[ \t]*\r?\n)?)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsMyType();

    // A reference by assembly name alone: one with a HintPath is a file, which every target can load or not by itself.
    [GeneratedRegex(@"(?m)^(?<indent>[ \t]*)<Reference\s+Include=""(?<name>[^"",\\/$*]+)""\s*/>(?<end>[ \t]*\r?\n)", RegexOptions.CultureInvariant)]
    private static partial Regex FrameworkReference();
}
