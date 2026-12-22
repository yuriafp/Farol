using System.ComponentModel;
using System.Text.RegularExpressions;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;

namespace Farol.Tools.Features.Workspaces;

/// <summary>
/// Load issues as dotnet_workspace writes them: listed, as in 0.5.0, when they fit the budget; otherwise grouped by
/// severity and by message, with what varies between messages of a group abstracted, so a large solution's hundreds of
/// issues read as a few dozen lines (spec 006, AC-115).
/// </summary>
internal static partial class LoadIssuesText
{
    public const string Title = "load issues";

    private const int MaxProjects = 3;
    private const int MaxMessageLength = 200;
    private const int MaxSingleMessageLength = 500;
    private const string Legend = "<project>, <path>, <package>, <version>, '…' and <n> stand for what varies";

    // Words a version follows that are not a package: "from 1.0 to 2.0", "SDK 10.0.100".
    private static readonly HashSet<string> NotPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "from", "to", "version", "versions", "than", "of", "and", "or", "at", "in", "is", "with", "sdk", "net", "framework", "below", "above", "between", "studio",
    };

    public static (Page<LoadIssueItem> Issues, Page<LoadIssueGroupItem>? Groups) Write(
        ResponseBuilder text, IReadOnlyList<LoadIssue> issues, IEnumerable<string> projectFiles, string root, int offset)
    {
        string Render(LoadIssue issue) => $"{issue.Severity}: {DisplayPath.InText(root, issue.Message)}";

        static LoadIssueItem Item(LoadIssue issue, string root) => new(issue.Severity.ToLowerInvariant(), DisplayPath.InText(root, issue.Message));

        var fitting = text.FitCount([$"{Title} ({issues.Count}):", .. issues.Select(i => "- " + Render(i))]) - 1;
        if (fitting == issues.Count)
        {
            text.List(Title, issues, Render, offset, continuation: _ => "results for the affected projects may be incomplete");
            return (Page.From(issues, text.WindowOf(Title), i => Item(i, root)), null);
        }

        // The structured page of issues stays what 0.5.0 listed: the first ones, as far as the budget went.
        var listed = Page.From(issues, new ListWindow(0, Math.Max(0, fitting), issues.Count), i => Item(i, root));

        var groups = Group(issues, projectFiles, root);
        var start = Math.Clamp(offset, 0, groups.Count);
        text.Line(start > 0
            ? $"{Title} ({issues.Count} in {groups.Count} groups of the same severity and message, from group #{start + 1}; {Legend}; results for the affected projects may be incomplete):"
            : $"{Title} ({issues.Count} in {groups.Count} groups of the same severity and message; {Legend}; results for the affected projects may be incomplete):");
        var index = start;
        while (index < groups.Count && text.TryLine("- " + Line(groups[index])))
        {
            index++;
        }

        text.MoreOf(groups.Count - index, "groups", ResponseBuilder.OffsetHint(index));
        var window = new ListWindow(start, index, groups.Count);
        return (listed, new Page<LoadIssueGroupItem>(groups.Count, start, window.NextOffset, [.. window.Of(groups)]));
    }

    private static string Line(LoadIssueGroupItem group)
    {
        var projects = group.Projects.Count == 0
            ? string.Empty
            : $" · {string.Join(", ", group.Projects)}{(group.ProjectCount > group.Projects.Count ? $" and {group.ProjectCount - group.Projects.Count} more" : string.Empty)}";
        return $"{group.Severity} ×{group.Count}: {group.Message}{projects}";
    }

    /// <summary>The groups: errors first, then the largest, then in the order the load reported them.</summary>
    internal static List<LoadIssueGroupItem> Group(IReadOnlyList<LoadIssue> issues, IEnumerable<string> projectFiles, string root)
    {
        var projects = new ProjectNames(projectFiles);
        var groups = new Dictionary<(string Severity, string Message), (int Order, int Count, List<string> Projects, string First)>();
        foreach (var issue in issues)
        {
            var severity = issue.Severity.ToLowerInvariant();
            var (message, named) = Abstract(issue.Message, projects);
            var key = (severity, message);
            if (!groups.TryGetValue(key, out var group))
            {
                group = (groups.Count, 0, [], issue.Message);
            }

            foreach (var project in named)
            {
                if (!group.Projects.Contains(project, StringComparer.Ordinal))
                {
                    group.Projects.Add(project);
                }
            }

            groups[key] = (group.Order, group.Count + 1, group.Projects, group.First);
        }

        return [.. groups
            .OrderBy(g => g.Key.Severity == "error" ? 0 : 1)
            .ThenByDescending(g => g.Value.Count)
            .ThenBy(g => g.Value.Order)
            .Select(g => new LoadIssueGroupItem(
                g.Key.Severity,
                // An issue alone in its group has nothing that varies: its own message says more.
                g.Value.Count == 1
                    ? Shorten(DisplayPath.InText(root, g.Value.First), MaxSingleMessageLength)
                    : Shorten(DisplayPath.InText(root, g.Key.Message), MaxMessageLength),
                g.Value.Count,
                [.. g.Value.Projects.Take(MaxProjects)],
                g.Value.Projects.Count))];
    }

    /// <summary>The message with what varies between messages of one kind replaced, and the projects it names.</summary>
    internal static (string Message, List<string> Projects) Abstract(string message, ProjectNames projects)
    {
        var named = new List<string>();
        var text = projects.Replace(message, named);
        text = AbsolutePath().Replace(text, "<path>");
        text = FileName().Replace(text, "<path>");
        text = SingleQuoted().Replace(text, m => m.Value is "'<project>'" or "'<path>'" ? m.Value : "'…'");
        text = DoubleQuoted().Replace(text, m => m.Value is "\"<project>\"" or "\"<path>\"" ? m.Value : "\"…\"");
        text = Version().Replace(text, "<version>");
        text = Package().Replace(text, m => NotPackages.Contains(m.Value) ? m.Value : "<package>");
        text = Number().Replace(text, "<n>");
        return (text, named);
    }

    private static string Shorten(string message, int length) =>
        message.Length > length ? string.Concat(message.AsSpan(0, length), "…") : message;

    // C:\…, \\server\…, or /…: a space belongs to the path only when a separator follows within a few
    // words ("Program Files (x86)\Microsoft Visual Studio\2022"). A URL is not a path: its advisory tells issues apart.
    [GeneratedRegex(@"(?:(?<![\w.])[A-Za-z]:[\\/]|\\\\|(?<![\w.\-<>:/])/(?=[\w.\-]+/))(?:[^\s'""<>|*?:]|\s(?=(?:[^\s'""<>|*?:\\/]+\s){0,3}[^\s'""<>|*?:\\/]*[\\/]))+")]
    private static partial Regex AbsolutePath();

    [GeneratedRegex(@"(?<![\w.\-<])[\w.\-]+(?:[\\/][\w.\-]+)*\.(?:csproj|vbproj|fsproj|proj|props|targets|dll|exe|pdb|config|sln|slnx|nupkg|cs|vb|xaml|resx)(?![\w\-]|\.\w)", RegexOptions.IgnoreCase)]
    private static partial Regex FileName();

    [GeneratedRegex(@"(?<!\w)'[^'\r\n]*'(?!\w)")]
    private static partial Regex SingleQuoted();

    [GeneratedRegex(@"""[^""\r\n]*""")]
    private static partial Regex DoubleQuoted();

    [GeneratedRegex(@"(?<![\w.])v?\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z][0-9A-Za-z.\-]*)?(?!\w|\.\w)")]
    private static partial Regex Version();

    // A NuGet message names a package before its version: "Foo.Bar <version>", "Baz (>= <version>)", "downgrade: Baz from <version>".
    [GeneratedRegex(@"(?<=downgrade: )[\w.\-]+|(?<![\w.\-<])[A-Za-z_][\w.\-]*(?= \(?(?:[<>]=?|=)?\s?<version>)")]
    private static partial Regex Package();

    [GeneratedRegex(@"(?<![\w.<])\d+(?![\w>]|\.\w)")]
    private static partial Regex Number();

    /// <summary>
    /// The solution's projects as messages name them: by project file path or file name anywhere, or by name before a
    /// colon at the start ("Legacy.Wpf: XAML code-behind parts…").
    /// </summary>
    internal sealed class ProjectNames
    {
        private readonly Dictionary<string, string> _byText = new(StringComparer.OrdinalIgnoreCase);
        private readonly Regex? _pattern;
        private readonly List<string> _names;

        public ProjectNames(IEnumerable<string> projectFiles)
        {
            foreach (var file in projectFiles.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                // Either separator: on Linux, a project's own messages can still carry Windows paths.
                var fileName = file[(file.LastIndexOfAny(['\\', '/']) + 1)..];
                var name = Path.GetFileNameWithoutExtension(fileName);
                _byText.TryAdd(file, name);
                _byText.TryAdd(file.Replace('\\', '/'), name);
                _byText.TryAdd(fileName, name);
            }

            _names = [.. _byText.Values.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length)];
            if (_byText.Count > 0)
            {
                // Longest first, so a path wins over the file name inside it.
                var texts = _byText.Keys.OrderByDescending(t => t.Length).Select(Regex.Escape);
                _pattern = new Regex($@"(?<![\w.\-])(?:{string.Join('|', texts)})(?![\w.\-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
        }

        public string Replace(string message, List<string> named)
        {
            if (_pattern is null)
            {
                return message;
            }

            var text = _pattern.Replace(message, m =>
            {
                named.Add(_byText[m.Value]);
                return "<project>";
            });
            if (_names.FirstOrDefault(n => text.StartsWith(n + ":", StringComparison.OrdinalIgnoreCase)) is { } leading)
            {
                named.Insert(0, leading);
                text = string.Concat("<project>", text.AsSpan(leading.Length));
            }

            return text;
        }
    }
}

public sealed record LoadIssueItem(string Severity, string Message);

/// <summary>Load issues of one severity whose messages differ only in what <see cref="Message"/> abstracts.</summary>
public sealed record LoadIssueGroupItem(
    string Severity,
    [property: Description("The message; when count is above one, with what varies abstracted: <project>, <path>, <package>, <version>, '…' (a quoted name) and <n>.")] string Message,
    int Count,
    [property: Description("At most three of the projects the group's messages name.")] IReadOnlyList<string> Projects,
    [property: Description("How many projects the group's messages name.")] int ProjectCount);
