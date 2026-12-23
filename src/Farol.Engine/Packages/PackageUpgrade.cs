using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Farol.Core;
using Farol.Engine.CodeActions;
using Farol.Engine.Conversion;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Farol.Engine.Packages;

/// <summary>
/// Changes a package's version where it is set (spec 006, slice 8): the project file, a Directory.Build or
/// Directory.Packages file above it, a property those use, or packages.config with the classic project's paths and the
/// binding redirects the config files already have.
/// </summary>
public static partial class PackageUpgrade
{
    /// <summary>The edits that give <paramref name="projects"/> the version, each file once, and what they do beyond that.</summary>
    /// <param name="projects">Projects that set the package themselves.</param>
    /// <param name="id">The package.</param>
    /// <param name="version">The version to set.</param>
    /// <param name="folder">The new version's extracted folder.</param>
    /// <param name="root">Files above it are never read.</param>
    /// <param name="context">Where the current packages are.</param>
    public static (IReadOnlyList<FileEdit> Files, IReadOnlyList<string> Notes, IReadOnlyList<(string Name, string File)> Properties) Compute(
        IReadOnlyList<ProjectPackages> projects, string id, NuGetVersion version, string folder, string root, NuGetContext context)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(version);
        var files = new Dictionary<string, (XmlTextEdit Edit, System.Text.Encoding Encoding, string Project, bool Sdk)>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        var properties = new HashSet<(string Name, string File)>();
        XmlTextEdit Open(string path, ProjectPackages project)
        {
            if (!files.TryGetValue(path, out var file))
            {
                var encoding = TextFiles.EncodingOf(path);
                files[path] = file = (new XmlTextEdit(path, File.ReadAllText(path, encoding)), encoding, project.Name, project.Style == PackageStyle.PackageReference);
            }

            return file.Edit;
        }

        foreach (var project in projects)
        {
            if (project.Style == PackageStyle.PackagesConfig)
            {
                PackagesConfig(project, id, version, folder, context, path => Open(path, project), notes);
            }
            else
            {
                References(project, id, version, [.. SharedBuildFiles.For(project.FilePath, root).Prepend(project.FilePath).Select(path => Open(path, project))], notes, properties);
            }
        }

        return ([.. files.Values.Where(f => f.Edit.Changed)
            .Select(f => new FileEdit(f.Edit.Path, f.Edit.Text, f.Edit.Result, f.Encoding, f.Project, f.Sdk, ProjectFileUpdated: true)
            {
                // A config file's connection strings may stand next to its redirects.
                Shown = Path.GetExtension(f.Edit.Path).Equals(".config", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(f.Edit.Path).Equals("packages.config", StringComparison.OrdinalIgnoreCase)
                    ? (Legacy.ShownText.OfConfig(f.Edit.Text), Legacy.ShownText.OfConfig(f.Edit.Result))
                    : null,
            })
            .OrderBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)], [.. notes.Distinct(StringComparer.Ordinal)], [.. properties]);
    }

    /// <summary>
    /// Whether a project that only gets the package through another one has its version set all the same, by a central
    /// version with transitive pinning on.
    /// </summary>
    public static bool IsPinned(ProjectPackages project, string id, string root)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Style != PackageStyle.PackageReference)
        {
            return false;
        }

        var roots = SharedBuildFiles.For(project.FilePath, root).Prepend(project.FilePath).Select(Load).OfType<XElement>().ToList();
        return roots.SelectMany(r => r.Descendants()).Any(e => e.Name.LocalName.Equals("CentralPackageTransitivePinningEnabled", StringComparison.OrdinalIgnoreCase) && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            && roots.SelectMany(r => r.Descendants()).Any(e => e.Name.LocalName == "PackageVersion" && Ids(e).Contains(id, StringComparer.OrdinalIgnoreCase));
    }

    private static XElement? Load(string path)
    {
        try
        {
            return XDocument.Load(path).Root;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string[] Ids(XElement item) =>
        ((string?)item.Attribute("Include") ?? (string?)item.Attribute("Update") ?? string.Empty).Split(';', StringSplitOptions.TrimEntries);

    private static void References(ProjectPackages project, string id, NuGetVersion version, List<XmlTextEdit> files, List<string> notes, HashSet<(string Name, string File)> properties)
    {
        var settings = new List<(XmlTextEdit File, XElement Item, string Name, XAttribute? Attribute, XElement? Element)>();
        foreach (var file in files)
        {
            foreach (var item in file.Root.Descendants().Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion" or "GlobalPackageReference" && Ids(e).Contains(id, StringComparer.OrdinalIgnoreCase)))
            {
                foreach (var name in new[] { "Version", "VersionOverride" })
                {
                    var attribute = item.Attribute(name);
                    var element = item.Elements().FirstOrDefault(e => e.Name.LocalName == name);
                    if (attribute is not null || element is not null)
                    {
                        settings.Add((file, item, name, attribute, element));
                    }
                }
            }
        }

        // An override wins over the central version, which stays for the projects that use it.
        if (settings.Exists(s => s.Name == "VersionOverride"))
        {
            settings.RemoveAll(s => s.Name != "VersionOverride");
        }

        if (settings.Count == 0)
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"{project.Name} uses {id}, but neither its project file nor a file Farol can tell it imports sets the version. Nothing was written.",
                "Change it by hand where it is set, then run dotnet_check.");
        }

        var before = new List<string>();
        foreach (var (file, item, _, attribute, element) in settings)
        {
            if (Ids(item) is { Length: > 1 } ids)
            {
                throw Unclear(file, id, $"in one item with {string.Join(", ", ids.Where(i => !i.Equals(id, StringComparison.OrdinalIgnoreCase)))}");
            }

            var value = (attribute?.Value ?? element!.Value).Trim();
            before.Add(value);
            if (Property().Match(value) is { Success: true } reference)
            {
                SetProperty(files, file, id, reference.Groups["name"].Value, version, notes, properties);
            }
            else if (value.Contains('$', StringComparison.Ordinal))
            {
                throw Unclear(file, id, $"as {value}");
            }
            else if (attribute is not null)
            {
                file.Set(attribute, Written(value, version, id, notes));
            }
            else
            {
                file.Set(element!, Written(value, version, id, notes));
            }
        }

        if (before.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            notes.Add($"{project.Name} set {id} in {before.Count} places, to {string.Join(" and ", before.Distinct(StringComparer.OrdinalIgnoreCase))}: all of them become {version.ToNormalizedString()}. If one was pinned for a target framework, put it back");
        }
    }

    private static void SetProperty(List<XmlTextEdit> files, XmlTextEdit user, string id, string property, NuGetVersion version, List<string> notes, HashSet<(string Name, string File)> properties)
    {
        var definitions = files.SelectMany(f => f.Root.Descendants().Where(e => e.Name.LocalName.Equals(property, StringComparison.OrdinalIgnoreCase) && e.Parent?.Name.LocalName == "PropertyGroup").Select(e => (File: f, Element: e))).ToList();
        if (definitions.Count == 0 || definitions.Exists(d => d.Element.Value.Contains('$', StringComparison.Ordinal)))
        {
            throw Unclear(user, id, $"as $({property}), which Farol does not find as a plain version");
        }

        foreach (var (file, element) in definitions)
        {
            file.Set(element, Written(element.Value.Trim(), version, id, notes));
            properties.Add((property, file.Path));
        }

        if (definitions.Select(d => d.Element.Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 1 } values)
        {
            notes.Add($"$({property}) had the values {string.Join(" and ", values)}, by condition or by file: all of them become {version.ToNormalizedString()}");
        }

        var others = SetBy(files.Select(f => f.Root), property).Where(i => !i.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count > 0)
        {
            notes.Add($"$({property}) also sets {string.Join(", ", others)}, which move to {version.ToNormalizedString()} too: check that they have that version");
        }
    }

    /// <summary>The packages whose version a project takes from the property, in its own file or one it imports.</summary>
    public static IReadOnlyList<string> SetBy(string projectFile, string property, string root) =>
        SetBy(SharedBuildFiles.For(projectFile, root).Prepend(projectFile).Select(Load).OfType<XElement>(), property);

    private static List<string> SetBy(IEnumerable<XElement> roots, string property) =>
        [.. roots.SelectMany(r => r.Descendants())
            .Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion" or "GlobalPackageReference")
            .Where(e => e.Attributes().Select(a => a.Value).Append(e.Value).Any(v => v.Contains($"$({property})", StringComparison.OrdinalIgnoreCase)))
            .Select(e => (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update")).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    // An exact pin stays one; another range or a floating version becomes the version asked for.
    private static string Written(string old, NuGetVersion version, string id, List<string> notes)
    {
        var text = version.ToNormalizedString();
        if (NuGetVersion.TryParse(old, out _))
        {
            return text;
        }

        if (old.StartsWith('[') && old.EndsWith(']') && !old.Contains(',', StringComparison.Ordinal))
        {
            return $"[{text}]";
        }

        notes.Add($"{id} was set as {old}, a range or floating version: now {text}");
        return text;
    }

    private static FarolException Unclear(XmlTextEdit file, string id, string how) => new(
        ErrorCodes.InvalidArgument,
        $"{Path.GetFileName(file.Path)} sets {id} {how}, so Farol cannot change its version alone. Nothing was written.",
        "Change it by hand, then run dotnet_check.");

    private static void PackagesConfig(ProjectPackages project, string id, NuGetVersion version, string folder, NuGetContext context, Func<string, XmlTextEdit> open, List<string> notes)
    {
        var directory = Path.GetDirectoryName(project.FilePath)!;
        var config = open(project.VersionsFile!);
        var entries = config.Root.Elements().Where(e => e.Name.LocalName == "package").ToList();
        var assemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Where(e => id.Equals((string?)e.Attribute("id"), StringComparison.OrdinalIgnoreCase)))
        {
            var written = (string?)entry.Attribute("version") ?? string.Empty;
            config.Set(entry.Attribute("version")!, version.ToNormalizedString());
            var framework = NuGetFramework.Parse((string?)entry.Attribute("targetFramework") ?? (project.Frameworks.Count > 0 ? project.Frameworks[0] : null) ?? "net48");
            var set = PackageApi.SelectAssemblies(folder, framework);
            ProjectPaths(open(project.FilePath), framework, id, written, version, folder, set, assemblies, notes);
            Missing(folder, framework, project, entries, id, notes);
        }

        foreach (var file in Legacy.ConfigInspector.FindIn(directory))
        {
            Redirects(open(file), assemblies);
        }

        if (NuGetVersion.TryParse(project.Packages.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Version.ToNormalizedString(), out var old)
            && context.FindInRepository(directory, new PackageIdentity(id, old)) is { } installed && File.Exists(Path.Combine(installed, "tools", "install.ps1")))
        {
            notes.Add($"{id} has an install.ps1, which only Visual Studio runs: check what it did in {project.Name}");
        }
    }

    // HintPaths, imports and analyzers that point into the package's folder, and the version of its references.
    private static void ProjectPaths(XmlTextEdit file, NuGetFramework framework, string id, string written, NuGetVersion version, string folder, PackageAssemblies? set, Dictionary<string, string> assemblies, List<string> notes)
    {
        var inFolder = new Regex($@"(?<![^\\/]){Regex.Escape(id)}\.{Regex.Escape(written)}(?<rest>[\\/][^'""<>|;)]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        string Move(string value) => inFolder.Replace(value, m =>
        {
            var rest = m.Groups["rest"].Value;
            var relative = rest.TrimStart('\\', '/').Replace('\\', '/');
            if (!File.Exists(Path.Combine(folder, relative)))
            {
                var name = relative[(relative.LastIndexOf('/') + 1)..];
                var other = relative.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("ref/", StringComparison.OrdinalIgnoreCase)
                    ? set?.Files.FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase))
                    : Same(folder, relative, framework);
                if (other is null)
                {
                    notes.Add($"{id} {version.ToNormalizedString()} has no {relative}, which {Path.GetFileName(file.Path)} uses: remove what names it");
                }
                else
                {
                    rest = "\\" + Path.GetRelativePath(folder, other).Replace('/', '\\');
                }
            }

            return $"{id}.{version.ToNormalizedString()}{rest}";
        });

        foreach (var element in file.Root.DescendantsAndSelf())
        {
            foreach (var attribute in element.Attributes().Where(a => inFolder.IsMatch(a.Value)).ToList())
            {
                file.Set(attribute, Move(attribute.Value));
            }

            if (!element.HasElements && inFolder.IsMatch(element.Value))
            {
                file.Set(element, Move(element.Value));
            }
        }

        foreach (var reference in file.Root.Descendants().Where(e => e.Name.LocalName == "Reference"))
        {
            var hint = reference.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath")?.Value;
            if (hint is null || !inFolder.IsMatch(hint))
            {
                continue;
            }

            var name = hint[(hint.LastIndexOfAny(['\\', '/']) + 1)..];
            if (set?.Files.FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } assembly)
            {
                continue;
            }

            var identity = AssemblyName.GetAssemblyName(assembly).Version?.ToString() ?? "0.0.0.0";
            assemblies[Path.GetFileNameWithoutExtension(assembly)] = identity;
            if (reference.Attribute("Include") is { } include && AssemblyVersion().IsMatch(include.Value))
            {
                file.Set(include, AssemblyVersion().Replace(include.Value, "Version=" + identity));
            }
        }
    }

    // The same file for another framework's build folder: build/net45/X.props, now build/net462/X.props. Of several, the
    // one NuGet would take for the project's framework, and the file above them, for any framework, when none fits.
    private static string? Same(string folder, string relative, NuGetFramework framework)
    {
        var parts = relative.Split('/');
        var top = Path.Combine(folder, parts[0]);
        if (parts.Length > 2 && Directory.Exists(top))
        {
            var others = Directory.EnumerateDirectories(top)
                .Select(d => (Framework: NuGetFramework.ParseFolder(Path.GetFileName(d)), File: Path.Combine([d, .. parts[2..]])))
                .Where(o => o.Framework.IsSpecificFramework && File.Exists(o.File)).ToList();
            if (others.Count > 0)
            {
                var nearest = new FrameworkReducer().GetNearest(framework, others.Select(o => o.Framework));
                var any = Path.Combine([top, .. parts[2..]]);
                return nearest is not null ? others.First(o => o.Framework.Equals(nearest)).File : File.Exists(any) ? any : null;
            }
        }

        return Directory.Exists(top) && Directory.EnumerateFiles(top, parts[^1], SearchOption.AllDirectories).Take(2).ToList() is [var only] ? only : null;
    }

    // packages.config lists every package: a dependency of the new version is not installed by itself.
    private static void Missing(string folder, NuGetFramework framework, ProjectPackages project, List<XElement> entries, string id, List<string> notes)
    {
        using var reader = new PackageFolderReader(folder);
        var group = NuGetFrameworkUtility.GetNearest(reader.NuspecReader.GetDependencyGroups(), framework, g => g.TargetFramework);
        foreach (var dependency in group?.Packages ?? [])
        {
            var listed = entries.Find(e => dependency.Id.Equals((string?)e.Attribute("id"), StringComparison.OrdinalIgnoreCase));
            var has = NuGetVersion.TryParse((string?)listed?.Attribute("version"), out var version) ? version : null;
            if (has is null || !dependency.VersionRange.Satisfies(has))
            {
                notes.Add($"{id} now needs {dependency.Id} {dependency.VersionRange.PrettyPrint()}, and {project.Name}'s packages.config has {(has is null ? "none" : has.ToNormalizedString())}: {(has is null ? "add it" : $"upgrade it too, with dotnet_upgrade_package package={dependency.Id}")}");
            }
        }
    }

    private static void Redirects(XmlTextEdit file, Dictionary<string, string> assemblies)
    {
        foreach (var dependent in file.Root.Descendants().Where(e => e.Name.LocalName == "dependentAssembly"))
        {
            var name = (string?)dependent.Elements().FirstOrDefault(e => e.Name.LocalName == "assemblyIdentity")?.Attribute("name");
            var redirect = dependent.Elements().FirstOrDefault(e => e.Name.LocalName == "bindingRedirect");
            if (name is null || redirect is null || !assemblies.TryGetValue(name, out var version))
            {
                continue;
            }

            if (redirect.Attribute("newVersion") is { } to)
            {
                file.Set(to, version);
            }

            if (redirect.Attribute("oldVersion") is { } from)
            {
                // The range must take in the version the code was built against, whichever way the version moved.
                var bounds = from.Value.Split('-');
                var highest = Version.TryParse(bounds[^1], out var before) && Version.TryParse(version, out var after) && before > after ? before.ToString() : version;
                file.Set(from, $"{(bounds.Length > 1 ? bounds[0] : "0.0.0.0")}-{highest}");
            }
        }
    }

    [GeneratedRegex(@"^\$\((?<name>[A-Za-z_][A-Za-z0-9_.\-]*)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex Property();

    [GeneratedRegex(@"Version=[0-9.]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssemblyVersion();
}
