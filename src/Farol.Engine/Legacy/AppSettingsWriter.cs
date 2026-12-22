using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Engine.CodeActions;
using Farol.Engine.Conversion;
using Farol.Engine.Workspaces;

namespace Farol.Engine.Legacy;

/// <summary>
/// The appsettings files a config file and its transforms become (spec 006, slice 7). The config files are only read.
/// Secrets are written as empty strings and named, never shown.
/// </summary>
public static partial class AppSettingsWriter
{
    private const int MaxPlaces = 5;
    private const int MaxKeys = 40;

    // Their items already copy, or serve from the project's folder, every appsettings file.
    private static readonly string[] CopyingSdks = ["Microsoft.NET.Sdk.Web", "Microsoft.NET.Sdk.Worker"];

    public static (CodeActionChanges Changes, IReadOnlyList<string> Notes) Compute(string config, ProjectEntry project, IReadOnlyList<ConfigurationRead> reads, string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(config);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(reads);
        var notes = new List<string>();
        var values = ConfigInspector.ReadValues(config);
        var transforms = ConfigInspector.Transforms(config)
            .Select(file => ConfigTransform.Read(Path.Combine(Path.GetDirectoryName(config)!, file), NameOf(config, file), values)).ToList();
        var directory = Path.GetDirectoryName(project.FilePath)!;
        var projectText = ReadText(project.FilePath, out var projectEncoding);
        var newLine = projectText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var files = new List<FileEdit>();
        var written = new List<string>();

        void Write(string name, IReadOnlyList<ConfigValue> from)
        {
            var path = Path.Combine(directory, name);
            Encoding encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var existing = File.Exists(path) ? ReadText(path, out encoding) : null;
            AppSettingsValue[] added = [.. from.Select(v => new AppSettingsValue(v.Key, v.Secret ? string.Empty : v.Value))];
            var merge = AppSettingsJson.Merge(existing, added, name, newLine);
            written.Add(name);
            if (merge.Text != existing)
            {
                // The diff shows the lines around the new ones: what was there may be a secret, and no name says so for sure.
                var shown = existing is null ? null : ShownText.OfJson(existing);
                files.Add(new FileEdit(path, existing, merge.Text, encoding, project.Name, project.IsSdkStyle, ProjectFileUpdated: true)
                {
                    Shown = shown is null ? null : (shown, AppSettingsJson.Merge(shown, added, name, newLine).Text),
                });
                if (shown != existing)
                {
                    notes.Add($"the diff shows the values {name} already had as ***; they stay as they are");
                }
            }

            if (merge.Kept.Count > 0)
            {
                notes.Add($"{name} already sets {string.Join(", ", merge.Kept)} to another value: kept");
            }

            if (merge.Conflicts.Count > 0)
            {
                notes.Add($"not written to {name}, which has a section of the same name: {string.Join(", ", merge.Conflicts)}");
            }
        }

        if (values.Count > 0)
        {
            Write("appsettings.json", values);
        }

        foreach (var transform in transforms.Where(t => t.Values.Count > 0))
        {
            Write($"appsettings.{transform.Name}.json", transform.Values);
        }

        if (written.Count == 0)
        {
            return (new CodeActionChanges([], []), [$"{DisplayPath.From(root, config)} has no app setting or connection string to write", .. Outside(config)]);
        }

        Secrets(values, transforms, notes);
        var suspicious = values.Concat(transforms.SelectMany(t => t.Values)).Where(v => !v.Secret && v.Value.Length > 0 && (Suspicious().IsMatch(v.Name) || Suspicious().IsMatch(v.Value)))
            .Select(v => v.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (suspicious.Count > 0)
        {
            notes.Add($"written as they are, but check that they hold no secret: {string.Join(", ", suspicious)}");
        }

        notes.AddRange(Outside(config));
        foreach (var transform in transforms)
        {
            if (transform.NotApplied.Count > 0)
            {
                notes.Add($"not applied from the {transform.Name} transform: {string.Join("; ", transform.NotApplied)}");
            }

            if (transform.Values.Count > 0 && transform.Name.ToUpperInvariant() is "DEBUG" or "RELEASE")
            {
                notes.Add($"{transform.Name} is a build configuration: .NET reads appsettings.{transform.Name}.json only when the environment has that name (ASPNETCORE_ENVIRONMENT or DOTNET_ENVIRONMENT); rename it to the environment it is for");
            }
        }

        if (!project.IsSdkStyle)
        {
            notes.Add($"{project.Name} is a classic project, whose code reads the config file: pass project= to write into the .NET project the code moves to");
        }
        else if (CopyItems(project.FilePath, projectText, written, newLine, root) is { } withItems)
        {
            files.Add(new FileEdit(project.FilePath, projectText, withItems, projectEncoding, project.Name, InSdkStyleProject: true, ProjectFileUpdated: true));
        }

        notes.AddRange(Reads(reads, root));
        return (new CodeActionChanges(files, []) { Inputs = [config, .. ConfigInspector.Transforms(config).Select(t => Path.Combine(Path.GetDirectoryName(config)!, t))] }, notes);
    }

    private static string NameOf(string config, string transform) =>
        transform[(Path.GetFileNameWithoutExtension(config).Length + 1)..^".config".Length];

    private static IEnumerable<string> Outside(string config) =>
        ConfigInspector.OutsideFiles(config) is { Count: > 0 } outside ? [$"not read: {string.Join(", ", outside)}, which the config file takes values from (file= or configSource=)"] : [];

    private static void Secrets(IReadOnlyList<ConfigValue> values, List<ConfigTransformReport> transforms, List<string> notes)
    {
        var secrets = values.Where(v => v.Secret).Select(v => v.Key).ToList();
        if (secrets.Count > 0)
        {
            notes.Add($"secrets, written as \"\": set each one for development, with its value after the key: {string.Join("; ", secrets.Select(Command))}");
        }

        foreach (var transform in transforms)
        {
            var own = transform.Values.Where(v => v.Secret).Select(v => v.Key).ToList();
            if (own.Count > 0)
            {
                notes.Add($"secrets of {transform.Name}, written as \"\": user secrets are read in Development only, so set there {string.Join(", ", own.Select(k => k.Replace(":", "__", StringComparison.Ordinal)))} as environment variables; for development: {string.Join("; ", own.Select(Command))}");
            }
        }
    }

    private static string Command(string key) => $"dotnet user-secrets set \"{key}\"";

    private static IEnumerable<string> Reads(IReadOnlyList<ConfigurationRead> reads, string root)
    {
        var groups = reads.GroupBy(r => (Key: r.Key?.ToUpperInvariant(), r.IsConnectionString)).ToList();
        foreach (var group in groups.Take(MaxKeys))
        {
            var section = group.Key.IsConnectionString ? "ConnectionStrings" : "AppSettings";
            var key = group.First().Key;
            var becomes = (key, group.Key.IsConnectionString) switch
            {
                (null, _) => $"ConfigurationManager.{section} with a computed key, or taken whole: read it from IConfiguration by hand",
                (_, true) => $"ConfigurationManager.ConnectionStrings[\"{key}\"].ConnectionString → IConfiguration.GetConnectionString(\"{key}\")",
                _ => $"ConfigurationManager.AppSettings[\"{key}\"] → IConfiguration[\"{key}\"]",
            };
            yield return $"{becomes}: {DisplayPath.Places(root, [.. group.Select(r => $"{r.Location.FilePath}:{r.Location.Line}")], MaxPlaces)}";
        }

        if (groups.Count > MaxKeys)
        {
            yield return $"{groups.Count - MaxKeys} more keys are read through ConfigurationManager: dotnet_find_references ConfigurationManager.AppSettings lists the places";
        }
    }

    // The project file with an item that copies each appsettings file to the output, or null when it needs none.
    private static string? CopyItems(string projectFile, string text, List<string> names, string newLine, string top)
    {
        XElement root;
        try
        {
            root = XDocument.Parse(text).Root!;
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FarolException(ErrorCodes.InvalidArgument, $"The project file is not valid XML: {ex.Message}");
        }

        var sdks = $"{(string?)root.Attribute("Sdk")};{string.Join(';', root.Elements().Where(e => e.Name.LocalName == "Sdk").Select(e => (string?)e.Attribute("Name")))}";
        if (sdks.Split(';', StringSplitOptions.TrimEntries).Any(s => CopyingSdks.Contains(s.Split('/')[0], StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        var copied = root.Descendants()
            .Where(e => e.Attribute("CopyToOutputDirectory") is not null || e.Elements().Any(c => c.Name.LocalName == "CopyToOutputDirectory"))
            .SelectMany(e => new[] { (string?)e.Attribute("Include"), (string?)e.Attribute("Update") }.OfType<string>())
            .SelectMany(v => v.Split(';', StringSplitOptions.TrimEntries))
            .Select(v => v.Replace('\\', '/'))
            .Select(v => v.StartsWith("**/", StringComparison.Ordinal) ? v[3..] : v)
            .ToList();
        var missing = names.Where(n => !copied.Exists(c => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(c, n))).ToList();
        var close = text.LastIndexOf("</Project>", StringComparison.Ordinal);
        if (missing.Count == 0 || close < 0)
        {
            return null;
        }

        // Without the SDK's default items nothing includes the files, so there is no item to update. Where something may
        // turn them off, the pair of items holds either way.
        var unsure = DefaultItems().IsMatch(text) || root.Elements().Any(e => e.Name.LocalName == "Import")
            || SharedBuildFiles.Above(projectFile, top).Any(f => DefaultItems().IsMatch(File.ReadAllText(f)));
        var items = string.Concat(missing.Select(n => unsure
            ? $"    <None Remove=\"{n}\" />{newLine}    <None Include=\"{n}\" CopyToOutputDirectory=\"PreserveNewest\" />{newLine}"
            : $"    <None Update=\"{n}\" CopyToOutputDirectory=\"PreserveNewest\" />{newLine}"));
        return $"{text[..close]}{newLine}  <ItemGroup>{newLine}{items}  </ItemGroup>{newLine}{newLine}{text[close..]}";
    }

    private static string ReadText(string path, out Encoding encoding)
    {
        encoding = TextFiles.EncodingOf(path);
        return File.ReadAllText(path, encoding);
    }

    [GeneratedRegex("EnableDefault(None)?Items", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DefaultItems();

    [GeneratedRegex(@"pass|pwd|secret|token|key|auth|bearer|credential|signature|hook|://[^\s]*@|[?&]\w*(?:sig|code)=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Suspicious();
}
