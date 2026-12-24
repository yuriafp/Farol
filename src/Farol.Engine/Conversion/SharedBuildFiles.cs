using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Farol.Engine.Conversion;

/// <summary>
/// The files that MSBuild reads for a project beside its own: the nearest of each Directory.* file, as the SDK and
/// NuGet look for them, and what any of these import by a path Farol can tell. An import with a condition other than
/// that its file exists is left out: Farol does not know whether MSBuild follows it.
/// </summary>
public static partial class SharedBuildFiles
{
    private static readonly string[] Names = ["Directory.Build.props", "Directory.Packages.props", "Directory.Build.targets"];

    /// <summary>Those that exist, none outside <paramref name="root"/>, each one before what it imports.</summary>
    public static IReadOnlyList<string> For(string projectFile, string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var found = new List<string>();
        void Add(string? file)
        {
            if (file is null || !Within(file, top) || found.Contains(file, StringComparer.OrdinalIgnoreCase) || file.Equals(projectFile, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            found.Add(file);
            foreach (var import in Imports(file, projectFile, top))
            {
                Add(import);
            }
        }

        foreach (var import in Imports(projectFile, projectFile, top))
        {
            Add(import);
        }

        foreach (var name in Names)
        {
            Add(Nearest(Path.GetDirectoryName(projectFile)!, name, top));
        }

        return found;
    }

    private static string? Nearest(string? directory, string name, string top)
    {
        for (var at = directory; at is not null && Within(at, top); at = Path.GetDirectoryName(at))
        {
            if (Path.Combine(at, name) is var file && File.Exists(file))
            {
                return file;
            }
        }

        return null;
    }

    private static bool Within(string path, string top) =>
        path.Equals(top, StringComparison.OrdinalIgnoreCase) || path.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Imports(string file, string projectFile, string top)
    {
        XElement root;
        try
        {
            root = XDocument.Load(file).Root!;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            yield break;
        }

        var directory = Path.GetDirectoryName(file)!;
        foreach (var import in root.Descendants().Where(e => e.Name.LocalName == "Import" && e.Attribute("Sdk") is null && e.AncestorsAndSelf().All(Holds)).Select(e => (string?)e.Attribute("Project")).OfType<string>())
        {
            // $([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))
            if (FileAbove().Match(import) is { Success: true } above)
            {
                if (Nearest(Path.GetDirectoryName(directory), above.Groups["name"].Value, top) is { } found)
                {
                    yield return found;
                }

                continue;
            }

            var path = import
                .Replace("$(MSBuildThisFileDirectory)", directory + "/", StringComparison.OrdinalIgnoreCase)
                .Replace("$(MSBuildProjectDirectory)", Path.GetDirectoryName(projectFile)!, StringComparison.OrdinalIgnoreCase);
            if (path.IndexOfAny(['$', '*', '%']) < 0 && Path.GetFullPath(Path.Combine(directory, path.Replace('\\', '/'))) is var full && File.Exists(full))
            {
                yield return full;
            }
        }
    }

    private static bool Holds(XElement element) =>
        element.Name.LocalName is not ("When" or "Otherwise") && ((string?)element.Attribute("Condition") is not { } condition || OnlyExists().IsMatch(condition));

    [GeneratedRegex(@"^\s*(exists\s*\(.*\)|'\$\([\w.]+\)'\s*!=\s*'')\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyExists();

    [GeneratedRegex(@"GetPathOfFileAbove\(\s*'?(?<name>[\w.\-]+)'?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileAbove();
}
