using System.Text.RegularExpressions;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 005, AC-101 – AC-108: dotnet_extract_method given the code by its text, end to end over MCP.</summary>
public sealed class ExtractByTextTests
{
    private const string Pricing = "src/Modern.Core/Pricing/PriceCalculator.cs";
    private const string Calculator = "Legacy.Core/Orders/OrderCalculator.cs";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Has(string text, string expected) => Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");

    internal static async Task<(FixtureCopy Copy, McpHarness Harness)> ModernAsync(Action<FixtureCopy>? prepare = null)
    {
        var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        prepare?.Invoke(copy);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        return (copy, harness);
    }

    // The changed lines of a diff, without its headers.
    private static string[] ChangedLines(string text) =>
        [.. text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => (l.StartsWith('+') || l.StartsWith('-')) && !l.StartsWith("+++", StringComparison.Ordinal) && !l.StartsWith("---", StringComparison.Ordinal))];

    [Fact]
    public async Task AC101_AC108_an_expression_given_by_its_text_becomes_a_method_and_meets_md07s_checks()
    {
        var (copy, harness) = await ModernAsync();
        await using (harness)
        using (copy)
        {
            var arguments = new Dictionary<string, object?> { ["path"] = Pricing, ["text"] = "IsWeekend(clock.UtcNow) ? weekendDiscount : 0m", ["name"] = "DiscountFor" };
            var (previewError, preview) = await harness.CallAsync("dotnet_extract_method", arguments, Ct);
            Assert.False(previewError, preview);
            Has(preview, "DiscountFor(weekendDiscount)");

            arguments["apply"] = true;
            var (applyError, applied) = await harness.CallAsync("dotnet_extract_method", arguments, Ct);
            Assert.False(applyError, applied);
            Has(applied, "new since load: none");

            // md07's checks (evals/tasks/modern/md07-extract-discount/task.json).
            var code = await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Pricing", "PriceCalculator.cs"), Ct);
            Assert.Matches(new Regex(@"private\s+(static\s+)?decimal\s+DiscountFor\s*\(\s*decimal\s+\w+"), code);
            Assert.Matches(new Regex(@"=\s*DiscountFor\s*\(\s*weekendDiscount"), code);
        }
    }

    [Fact]
    public async Task Code_extracted_from_a_property_followed_by_properties_goes_after_the_types_methods()
    {
        // Roslyn puts the method right after the property, among the properties, which StyleCop's SA1201 forbids
        // (an error in DNN Platform). Farol moves it after the type's last method.
        var (copy, harness) = await ModernAsync(c => File.WriteAllText(c.PathOf("src", "Modern.Core", "Pricing", "Badge.cs"), """
            namespace Modern.Core.Pricing;

            public sealed class Badge
            {
                private readonly string _name;

                public Badge(string name) => _name = name;

                public string Label
                {
                    get
                    {
                        var trimmed = _name.Trim();
                        return trimmed.ToUpperInvariant();
                    }
                }

                public int Length => _name.Length;

                public override string ToString() => Label;
            }

            """));
        await using (harness)
        using (copy)
        {
            var (isError, applied) = await harness.CallAsync("dotnet_extract_method", new() { ["path"] = "src/Modern.Core/Pricing/Badge.cs", ["text"] = "_name.Trim()", ["name"] = "TrimmedName", ["apply"] = true }, Ct);
            Assert.False(isError, applied);
            Has(applied, "new since load: none");

            var code = (await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Pricing", "Badge.cs"), Ct)).Replace("\r\n", "\n", StringComparison.Ordinal);
            Has(code, "var trimmed = TrimmedName();");
            Has(code, "public override string ToString() => Label;\n\n    private string TrimmedName()");
            Assert.True(code.IndexOf("public int Length", StringComparison.Ordinal) < code.IndexOf("private string TrimmedName", StringComparison.Ordinal), code);
        }
    }

    [Fact]
    public async Task Change_signature_keeps_the_nullable_annotation_of_a_new_parameters_type()
    {
        // Found while writing spec 005's eval set: string? came back as string, and every call passing null then warned.
        var (copy, harness) = await ModernAsync();
        await using (harness)
        using (copy)
        {
            var parameters = new object[] { new { name = "prices" }, new { name = "weekendDiscount" }, new { name = "currency", type = "string?", value = "null" } };
            var (isError, applied) = await harness.CallAsync("dotnet_change_signature", new() { ["symbol"] = "PriceCalculator.Total", ["parameters"] = parameters, ["apply"] = true }, Ct);
            Assert.False(isError, applied);
            Has(applied, "string? currency");
            Has(applied, "new since load: none");
        }
    }

    [Fact]
    public async Task AC104_AC105_refusals_reach_the_client_with_their_reason()
    {
        var (copy, harness) = await ModernAsync();
        await using (harness)
        using (copy)
        {
            async Task<string> Refused(Dictionary<string, object?> arguments)
            {
                var (isError, text) = await harness.CallAsync("dotnet_extract_method", arguments, Ct);
                Assert.True(isError, text);
                return text;
            }

            Has(await Refused(new() { ["path"] = Pricing, ["text"] = "weekendDiscount : 1m", ["name"] = "X" }), "matches nothing");
            Has(await Refused(new() { ["path"] = Pricing, ["text"] = "weekendDiscount : 0m", ["name"] = "X" }), "part of the expression");
            Has(await Refused(new() { ["path"] = Pricing, ["name"] = "X" }), "Pass the code to extract as 'text', or startLine and endLine.");
            Has(await Refused(new() { ["path"] = Pricing, ["text"] = "prices.Sum()", ["endLine"] = 18, ["name"] = "X" }), "not both");
        }
    }

    [Fact]
    public async Task AC102_AC103_statements_given_by_their_text_give_the_same_change_as_their_line_range()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var byLines = await server.CallAsync("dotnet_extract_method", new() { ["path"] = Calculator, ["startLine"] = 17, ["endLine"] = 21, ["name"] = "LoadOrder" });
        // The same statements, reflowed: whitespace and line breaks differ from the file.
        var byText = await server.CallAsync("dotnet_extract_method", new()
        {
            ["path"] = Calculator,
            ["text"] = "var order = _repository.Find(orderId);\nif (order == null) { throw new ArgumentException(\"Order not found: \" + orderId, \"orderId\"); }",
            ["name"] = "LoadOrder",
        });

        Assert.NotEmpty(ChangedLines(byLines));
        Assert.Equal(ChangedLines(byLines), ChangedLines(byText));
    }

    [Fact]
    public async Task AC106_a_visual_basic_expression_given_by_its_text_is_extracted()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_extract_method", new() { ["path"] = "Legacy.VbLib/ShippingCalculator.vb", ["text"] = "totals.Sum() + shipping", ["name"] = "WithShipping", ["apply"] = true });

        Has(text, "Return WithShipping(shipping, totals)");
        Has(text, "new since load: none");
    }
}
