using System.Globalization;
using System.Text;
using System.Text.Json;
using Farol.Core.Text;
using Farol.Engine.CodeActions;
using Farol.Engine.Workspaces;
using Farol.Testing;
using Farol.Tools.Features.Refactoring;
using Farol.Tools.Features.Workspaces;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 006, AC-115 – AC-119: an answer whose list does not fit leads with counts and groups, and pages the rest.</summary>
public sealed class SummaryFirstTests
{
    private const string Root = @"C:\repo";

    // The files of a diff are this machine's.
    private static readonly string DiffRoot = OperatingSystem.IsWindows() ? Root : "/repo";
    private const string Calculator = "src/Modern.Core/Pricing/PriceCalculator.cs";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ProjectFile(int i) => $@"C:\repo\src\Lib{i}\Lib{i}.csproj";

    [Fact]
    public void AC115_issues_that_fit_are_listed_as_before()
    {
        var text = new ResponseBuilder(TokenBudget.DefaultTokens);
        var (issues, groups) = LoadIssuesText.Write(text, [new("error", "one"), new("warning", "two")], [], Root, 0);

        Assert.Equal("load issues (2):\n- error: one\n- warning: two", text.ToString());
        Assert.Null(groups);
        Assert.Equal(["one", "two"], issues.Items.Select(i => i.Message));
    }

    [Fact]
    public void AC115_a_hundred_issues_in_twenty_messages_show_twenty_groups_within_the_default_budget()
    {
        // Four projects per message kind have a distinct word, so only the project varies inside a kind.
        var kinds = Enumerable.Range(0, 20).Select(i => $"the reference called {(char)('a' + i)}{(char)('a' + i)} could not be resolved by this design-time build").ToList();
        var issues = Enumerable.Range(0, 100)
            .Select(i => new LoadIssue(i % 20 == 7 ? "error" : "warning", $"{ProjectFile(i)}: {kinds[i % 20]}"))
            .ToList();
        var text = new ResponseBuilder(TokenBudget.DefaultTokens);

        var (page, groups) = LoadIssuesText.Write(text, issues, Enumerable.Range(0, 100).Select(ProjectFile), Root, 0);

        Assert.NotNull(groups);
        Assert.Equal((20, 20, null), (groups.Total, groups.Items.Count, groups.NextOffset));
        Assert.Equal("error", groups.Items[0].Severity);
        Assert.All(groups.Items, g => Assert.Equal((5, 3, 5), (g.Count, g.Projects.Count, g.ProjectCount)));
        Assert.Contains("- error ×5: <project>: the reference called hh could not be resolved by this design-time build · Lib7, Lib27, Lib47 and 2 more", text.ToString(), StringComparison.Ordinal);
        Assert.True(TokenBudget.Estimate(text.ToString()) <= TokenBudget.DefaultTokens);

        // The structured page of issues is 0.5.0's: the first ones, as far as the budget went.
        Assert.Equal(100, page.Total);
        Assert.InRange(page.Items.Count, 1, 99);
        Assert.Equal(page.Items.Count, page.NextOffset);
    }

    [Fact]
    public void AC115_offset_pages_through_every_group_once()
    {
        var issues = Enumerable.Range(0, 60).Select(i => new LoadIssue("warning", $"kind {(char)('a' + (i % 26))}{(char)('a' + (i / 26))} {new string('x', 80)}")).ToList();
        var seen = new List<string>();
        int? offset = 0;
        while (offset is { } from)
        {
            var (_, groups) = LoadIssuesText.Write(new ResponseBuilder(400), issues, [], Root, from);
            Assert.NotEmpty(groups!.Items);
            seen.AddRange(groups.Items.Select(g => g.Message));
            offset = groups.NextOffset;
        }

        Assert.Equal(issues.Select(i => i.Message), seen);
    }

    [Theory]
    [InlineData(@"Msbuild failed when processing the file 'C:\repo\src\Lib1\Lib1.csproj' with message: C:\Program Files\dotnet\sdk\Common.targets: (2300, 5): The task failed.", "Msbuild failed when processing the file '<project>' with message: <path>: (<n>, <n>): The task failed.")]
    [InlineData(@"NU1603 in C:\repo\src\Lib1\Lib1.csproj: Foo.Bar 1.2.3 depends on Newtonsoft.Json (>= 13.0.1) but Newtonsoft.Json 13.0.1 was not found.", "NU1603 in <project>: <package> <version> depends on <package> (>= <version>) but <package> <version> was not found.")]
    [InlineData("NU1902: Package 'Foo' 1.0.0-beta.2 has a known vulnerability", "NU1902: Package '…' <version> has a known vulnerability")]
    [InlineData(@"The project 'C:\repo\src\Lib1\Lib1.csproj' references 'Foo' which doesn't import 'Bar'", "The project '<project>' references '…' which doesn't import '…'")]
    [InlineData("Foo doesn't support net472 and Bar doesn't load", "Foo doesn't support net472 and Bar doesn't load")]
    [InlineData(@"C:\Program Files\Microsoft Visual Studio\2022\MSBuild\x.targets(1,2): warning", "<path>: warning")]
    [InlineData(@"C:\Program Files (x86)\MSBuild\x.targets: warning", "<path>: warning")]
    [InlineData(@"The missing file is ..\packages\Microsoft.Net.Compilers.2.10.0\build\Microsoft.Net.Compilers.props.", "The missing file is <path>.")]
    [InlineData("Detected package downgrade: Newtonsoft.Json from 13.0.3 to 13.0.1.", "Detected package downgrade: <package> from <version> to <version>.")]
    [InlineData("has a known high severity vulnerability, https://github.com/advisories/GHSA-5crp-9r3c-p9vr", "has a known high severity vulnerability, https://github.com/advisories/GHSA-5crp-9r3c-p9vr")]
    [InlineData("Lib1: XAML parts are generated from 4.7.2 to 4.8", "<project>: XAML parts are generated from <version> to <version>")]
    public void AC115_what_varies_between_messages_is_abstracted(string message, string expected)
    {
        var (abstracted, projects) = LoadIssuesText.Abstract(message, new LoadIssuesText.ProjectNames([ProjectFile(1), ProjectFile(11)]));

        Assert.Equal(expected, abstracted);
        Assert.Equal(message.Contains("Lib1", StringComparison.Ordinal) ? ["Lib1"] : [], projects);
    }

    [Fact]
    public void AC115_an_issue_alone_in_its_group_keeps_its_own_message()
    {
        var issues = Enumerable.Range(0, 80)
            .Select(i => new LoadIssue("warning", $"{ProjectFile(i)}: the same message for every project, long enough to be cut"))
            .Append(new LoadIssue("error", @"Analyzer not found: C:\repo\gen\MyGenerator.dll"))
            .ToList();
        var text = new ResponseBuilder(TokenBudget.DefaultTokens);
        LoadIssuesText.Write(text, issues, Enumerable.Range(0, 80).Select(ProjectFile), Root, 0);

        Assert.Contains("- error ×1: Analyzer not found: gen/MyGenerator.dll", text.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC115_AC119_the_workspace_tool_groups_and_pages_the_issues_of_a_load()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        var project = copy.PathOf("src", "Modern.Core", "Modern.Core.csproj");
        var missing = string.Concat(Enumerable.Range(0, 90).Select(i => $"<ProjectReference Include=\"..\\AProjectThatIsNotThere{i}\\AProjectThatIsNotThere{i}.csproj\" />"));
        await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project, Ct)).Replace("</Project>", $"<ItemGroup>{missing}</ItemGroup></Project>", StringComparison.Ordinal), Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);

        var first = await CallAsync(harness, "dotnet_workspace", new() { ["action"] = "load" });
        var groups = first.Data.GetProperty("loadIssueGroups");
        Assert.True(groups.ValueKind == JsonValueKind.Object, first.Text);
        var total = groups.GetProperty("total").GetInt32();
        Assert.Contains($" in {total} groups of the same severity and message", first.Text, StringComparison.Ordinal);
        Assert.True(first.Data.GetProperty("loadIssues").GetProperty("total").GetInt32() >= 90);
        Assert.Contains(groups.GetProperty("items").EnumerateArray(), g => g.GetProperty("count").GetInt32() >= 90);

        var past = await CallAsync(harness, "dotnet_workspace", new() { ["offset"] = total });
        Assert.Equal(0, past.Data.GetProperty("loadIssueGroups").GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task AC116_AC118_AC119_check_and_references_that_do_not_fit_lead_with_counts()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        var fields = string.Concat(Enumerable.Range(0, 20).Select(i => string.Create(CultureInfo.InvariantCulture, $"    public IClock? C{i};\n")));
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Pricing", "Clocks.cs"), "namespace Modern.Core.Pricing;\n\npublic class Clocks\n{\n" + fields + "}\n", Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);

        var small = await CallAsync(harness, "dotnet_find_references", new() { ["symbol"] = "IClock", ["maxTokens"] = 200 });
        var large = await CallAsync(harness, "dotnet_find_references", new() { ["symbol"] = "IClock", ["maxTokens"] = 8000 });
        Assert.Contains("\ncounts: by project ", small.Text, StringComparison.Ordinal);
        Assert.Contains(" · by file ", small.Text, StringComparison.Ordinal);
        Assert.Equal(large.Data.GetProperty("total").GetInt32(), small.Data.GetProperty("counts").GetProperty("byProject").GetProperty("top").EnumerateArray().Sum(c => c.GetProperty("count").GetInt32()));
        Assert.DoesNotContain("counts:", large.Text, StringComparison.Ordinal);

        // Every page moves on, even when the counts line takes most of a small budget.
        var hits = 0;
        int? from = 0;
        while (from is { } offset)
        {
            var page = await CallAsync(harness, "dotnet_find_references", new() { ["symbol"] = "IClock", ["maxTokens"] = 200, ["offset"] = offset });
            var references = page.Data.GetProperty("references");
            Assert.NotEqual(0, references.GetProperty("items").GetArrayLength());
            hits += references.GetProperty("items").GetArrayLength();
            from = references.GetProperty("nextOffset") is { ValueKind: JsonValueKind.Number } next1 ? next1.GetInt32() : null;
        }

        Assert.Equal(large.Data.GetProperty("total").GetInt32(), hits);

        var file = copy.PathOf("src", "Modern.Core", "Pricing", "PriceCalculator.cs");
        var broken = string.Concat(Enumerable.Range(0, 30).Select(i => string.Create(CultureInfo.InvariantCulture, $"    public Missing{i}? M{i};\n")));
        await File.WriteAllTextAsync(file, await File.ReadAllTextAsync(file, Ct) + "\npublic class Broken\n{\n" + broken + "}\n", Ct);

        var cut = await CallAsync(harness, "dotnet_check", new() { ["edited"] = Calculator, ["maxTokens"] = 400 });
        Assert.Contains("\ncounts: by id CS0246 ×30", cut.Text, StringComparison.Ordinal);
        Assert.Contains($" · by file {Calculator} ×30", cut.Text, StringComparison.Ordinal);
        Assert.True(cut.Text.IndexOf("counts:", StringComparison.Ordinal) < cut.Text.IndexOf("error CS0246", StringComparison.Ordinal));
        var next = cut.Data.GetProperty("new").GetProperty("nextOffset").GetInt32();
        var rest = await CallAsync(harness, "dotnet_check", new() { ["offset"] = next, ["maxTokens"] = 8000 });
        Assert.Equal(30 - next, rest.Data.GetProperty("new").GetProperty("items").GetArrayLength());

        var hook = await CallAsync(harness, "dotnet_check", new() { ["edited"] = Calculator, ["format"] = "hook", ["maxTokens"] = 400 });
        Assert.Contains("counts: by id CS0246 ×30", hook.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC117_AC119_a_cut_preview_pages_whole_files_and_apply_after_the_first_page_writes_all_of_it()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        Dictionary<string, object?> Arguments() => new() { ["symbol"] = "IClock", ["newName"] = "ITimeSource", ["maxTokens"] = 200 };

        var first = await CallAsync(harness, "dotnet_rename", Arguments());
        Assert.Contains("\nchanged lines: +", first.Text, StringComparison.Ordinal);
        var paths = first.Data.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()!).ToList();
        Assert.True(paths.Count > 1);
        Assert.Equal(1, first.Data.GetProperty("diffFiles").GetProperty("nextOffset").GetInt32());
        Assert.Contains("call again with offset=1", first.Text, StringComparison.Ordinal);

        var second = await CallAsync(harness, "dotnet_rename", new(Arguments()) { ["offset"] = 1 });
        Assert.Equal(paths[1], second.Data.GetProperty("diffFiles").GetProperty("items")[0].GetString());
        Assert.Contains($"+++ b/{paths[1]}", second.Text, StringComparison.Ordinal);

        // A file changed between two pages: the later page is refused, and so is the apply of what the first one showed.
        var changed = copy.PathOf(paths[0].Split('/'));
        await File.AppendAllTextAsync(changed, "\n// changed between two pages\n", Ct);
        var refused = await Eventually.MatchesAsync(() => harness.CallAsync("dotnet_rename", new(Arguments()) { ["offset"] = 1 }, Ct), r => r.IsError, Ct);
        Assert.Contains("changed since the first page of the diff", refused.Text, StringComparison.Ordinal);
        var unseen = await harness.CallAsync("dotnet_rename", new(Arguments()) { ["apply"] = true }, Ct);
        Assert.True(unseen.IsError, unseen.Text);
        Assert.Contains("IClock", await File.ReadAllTextAsync(changed, Ct), StringComparison.Ordinal);

        await CallAsync(harness, "dotnet_rename", Arguments());
        var applied = await CallAsync(harness, "dotnet_rename", new(Arguments()) { ["apply"] = true });
        Assert.Equal("applied", applied.Data.GetProperty("mode").GetString());
        foreach (var path in paths)
        {
            var written = await File.ReadAllTextAsync(copy.PathOf(path.Split('/')), Ct);
            Assert.DoesNotContain("IClock", written, StringComparison.Ordinal);
            Assert.Contains("ITimeSource", written, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AC117_the_pages_of_a_preview_are_the_same_diff_and_one_that_fits_is_unchanged()
    {
        var changes = Changes(files: 12, lines: 6);
        var full = new ResponseBuilder(8000);
        var whole = ChangeResponse.Preview(full, changes, DiffRoot, 0);
        Assert.Null(whole.Summary);
        Assert.Null(whole.Files);
        Assert.Equal(whole.Diff, full.ToString());

        var pages = new List<string>();
        var shown = new List<string>();
        int? offset = 0;
        while (offset is { } from)
        {
            var text = new ResponseBuilder(400);
            var page = ChangeResponse.Preview(text, changes, DiffRoot, from);
            Assert.StartsWith("changed lines: +72 −72 · by project: A 6 file(s) +36 −36, B 6 file(s) +36 −36", text.ToString(), StringComparison.Ordinal);
            Assert.Equal(12, page.Files!.Total);
            pages.Add(page.Diff);
            shown.AddRange(page.Files.Items);
            offset = page.Files.NextOffset;
        }

        Assert.True(pages.Count > 1);
        Assert.Equal(whole.Diff, string.Join('\n', pages));
        Assert.Equal(12, shown.Distinct().Count());
        Assert.Equal(12, shown.Count);
    }

    [Fact]
    public void AC117_a_file_larger_than_the_budget_is_cut_and_the_next_page_moves_on()
    {
        var text = new ResponseBuilder(200);
        var page = ChangeResponse.Preview(text, Changes(files: 2, lines: 100), DiffRoot, 0);

        Assert.Equal(1, page.Files!.NextOffset);
        Assert.Contains("more diff lines of src/F0.cs (raise maxTokens to see all)", text.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("- … 1 more file(s) (call again with offset=1)", text.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC117_every_tool_that_shares_the_preview_pages_it()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        const string Orders = "Legacy.Core/Orders/OrderCalculator.cs";
        var calls = new (string Tool, Dictionary<string, object?> Arguments)[]
        {
            ("dotnet_convert_project", new() { ["project"] = "Legacy.Core", ["kind"] = "sdk_style" }),
            ("dotnet_move_type", new() { ["symbol"] = "OrderLine", ["toFile"] = "Legacy.Core/Orders/OrderLine.cs" }),
            ("dotnet_change_signature", new() { ["symbol"] = "OrderCalculator.GetTotal", ["parameters"] = new[] { new Dictionary<string, string> { ["name"] = "discount", ["type"] = "decimal", ["value"] = "0" }, new Dictionary<string, string> { ["name"] = "orderId" } } }),
            ("dotnet_extract_method", new() { ["path"] = Orders, ["startLine"] = 17, ["endLine"] = 21, ["name"] = "LoadOrder" }),
        };
        foreach (var (tool, arguments) in calls)
        {
            var first = await CallAsync(server.Harness!, tool, new(arguments) { ["maxTokens"] = 200 });
            Assert.Contains("\nchanged lines: +", first.Text, StringComparison.Ordinal);
            var files = first.Data.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()).ToList();
            Assert.Equal(files.Count, first.Data.GetProperty("diffFiles").GetProperty("total").GetInt32());

            var next = await CallAsync(server.Harness!, tool, new(arguments) { ["maxTokens"] = 200, ["offset"] = 1 });
            Assert.Equal(files.Skip(1).Take(1), next.Data.GetProperty("diffFiles").GetProperty("items").EnumerateArray().Select(f => f.GetString()).Take(1));
        }
    }

    private static CodeActionChanges Changes(int files, int lines) => new(
        [.. Enumerable.Range(0, files).Select(i => new FileEdit(
            Path.Combine(DiffRoot, "src", $"F{i}.cs"),
            string.Concat(Enumerable.Range(0, lines).Select(l => $"old line {l} of {i}\n")),
            string.Concat(Enumerable.Range(0, lines).Select(l => $"new text {l} in {i}\n")),
            Encoding.UTF8,
            i % 2 == 0 ? "A" : "B",
            true))],
        []);

    /// <summary>Calls a tool and checks its structured content against the schema it declares (AC-119).</summary>
    private static async Task<(string Text, JsonElement Data)> CallAsync(McpHarness harness, string tool, Dictionary<string, object?> arguments)
    {
        var listed = (await harness.Client.ListToolsAsync(cancellationToken: Ct)).Single(t => t.Name == tool);
        var result = await harness.Client.CallToolAsync(tool, arguments, cancellationToken: Ct);
        var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        Assert.False(result.IsError is true, text);
        var data = result.StructuredContent!.Value;
        Assert.Empty(SchemaCheck.Validate(listed.ProtocolTool.OutputSchema!.Value, data));
        return (text, data);
    }
}
