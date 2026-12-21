using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 006, AC-120 – AC-122: code given by its text, in dotnet_code_actions and as a symbol (path:text).</summary>
public sealed class TextPositionTests
{
    private const string Shipping = "src/Modern.Core/Shipping.cs";
    private const string Calculator = "src/Modern.Core/Pricing/PriceCalculator.cs";

    private const string Code = """
        namespace Modern.Core;

        public class Base;

        public class Order : Base
        {
            // Speak of Phantom here.
            public string Name => "Literal text";
            public Order Rename(string to) => this;
        }

        public class Shipper
        {
            public void Ship(Order order)
            {
                order.Rename("a");
                Rename("b");
                order.Rename("a");
            }

            public Order Make(string @value)
            {
                var made = new Order();
                return made.Rename(@value + "x");
            }

            private static string Rename(string value) => value + $"{value.Length}";
        #if NET48
            public string OnlyOnFramework() => "Framework text";
        #endif
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Has(string text, string expected) => Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");

    private static async Task<(FixtureCopy Copy, McpHarness Harness)> ModernAsync()
    {
        var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Shipping.cs"), Code, Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        return (copy, harness);
    }

    [Fact]
    public async Task AC120_code_actions_take_the_code_by_its_text()
    {
        var (copy, harness) = await ModernAsync();
        using var _ = copy;
        await using var __ = harness;
        Task<(bool IsError, string Text)> Call(Dictionary<string, object?> arguments) =>
            harness.CallAsync("dotnet_code_actions", new(arguments) { ["path"] = Shipping }, Ct);

        // `value + ...` is on line 27, column 51.
        var byText = await Call(new() { ["text"] = "value+$\"{value.Length}\"" });
        var byPosition = await Call(new() { ["line"] = 27, ["column"] = 51 });
        Assert.False(byText.IsError, byText.Text);
        Has(byText.Text, $"code actions at {Shipping}:27");
        Assert.Equal(byPosition.Text, byText.Text);
        Assert.NotEqual((await Call(new() { ["line"] = 27 })).Text, byText.Text); // The column counts.

        var twice = await Call(new() { ["text"] = "order.Rename(\"a\");" });
        Assert.True(twice.IsError);
        Has(twice.Text, "occurs 2 times");
        Has(twice.Text, "on lines 16, 18.");
        Has((await Call(new() { ["text"] = "order.Rename(\"a\");", ["startLine"] = 18 })).Text, $"{Shipping}:18");

        Has((await Call(new() { ["text"] = "order.Rename(\"a\");", ["startLine"] = 17 })).Text, "not on line 17");
        Has((await Call(new() { ["text"] = "value", ["column"] = 3 })).Text, "two ways to say where");
        Has((await Call([])).Text, "There is no 'line' and no 'text'.");
        Has((await Call(new() { ["line"] = 20, ["text"] = "value" })).Text, "two ways to say where");
        Has((await Call(new() { ["line"] = 20, ["startLine"] = 20 })).Text, "'startLine' goes with 'text'.");
        Has((await Call(new() { ["text"] = "not in the file" })).Text, "or pass line.");
    }

    [Fact]
    public async Task AC121_AC122_a_text_position_names_the_symbol_of_the_identifier_it_starts_on()
    {
        var (copy, harness) = await ModernAsync();
        using var _ = copy;
        await using var __ = harness;

        foreach (var (text, id) in new[]
        {
            ("Rename(\"b\")", "M:Modern.Core.Shipper.Rename(System.String)"),
            ("Base\n{", "T:Modern.Core.Base"),
            ("Order order", "T:Modern.Core.Order"),
            ("Ship(Order", "M:Modern.Core.Shipper.Ship(Modern.Core.Order)"),
            ("Rename(string to)", "M:Modern.Core.Order.Rename(System.String)"),
            ("Shipper", "T:Modern.Core.Shipper"),
            ("made.Rename(@value", "made"),
            ("value + \"x\"", "value"),
            ("OnlyOnFramework()", "M:Modern.Core.Shipper.OnlyOnFramework"), // Code of one target framework only.
        })
        {
            var (isError, answer) = await harness.CallAsync("dotnet_symbol", new() { ["symbol"] = $"{Shipping}:{text}" }, Ct);
            Assert.False(isError, $"{text}: {answer}");
            Assert.True(answer.Contains(id + "\n", StringComparison.Ordinal) || answer.EndsWith(id, StringComparison.Ordinal) || answer.Contains(id + " ", StringComparison.Ordinal), $"{text}: {answer}");
        }

        // `order.Rename(…)` names `order`, not Rename: a parameter, as path:line:column there does.
        var parameter = await harness.CallAsync("dotnet_rename", new() { ["symbol"] = $"{Shipping}:order.Rename(\"a\");\n        Rename", ["newName"] = "parcel" }, Ct);
        Assert.False(parameter.IsError, parameter.Text);
        Has(parameter.Text, "+        parcel.Rename(\"a\");");

        foreach (var (symbol, reason) in new[]
        {
            ($"{Shipping}:Nothing(here)", "matches nothing"),
            ($"{Shipping}:order.Rename(\"a\");", "occurs 2 times"),
            ($"{Shipping}:Phantom", "is in a comment"),
            ($"{Shipping}:Literal text", "is in a string"),
            ($"{Shipping}:void Ship(", "starts with `void`, which is not an identifier"),
            ($"{Shipping}:Shippe", "ends inside the identifier `Shipper`"),
            ($"{Shipping}:var made", "starts with `var`, which names no variable"),
            ($"{Shipping}:Framework text", "is in a string"),
            ("src/Web/Default.aspx:12", "No symbol matches"),
            ($"{Shipping}:hipper", "starts inside the identifier `Shipper`"),
            ("src/Web/Default.aspx:lblTotal", "is markup"),
            ("../outside.cs:Name", "outside"),
        })
        {
            var (isError, answer) = await harness.CallAsync("dotnet_symbol", new() { ["symbol"] = symbol }, Ct);
            Assert.True(isError, $"{symbol}: {answer}");
            Has(answer, reason);
        }

        Has((await harness.CallAsync("dotnet_outline", new() { ["symbol"] = $"{Shipping}:Shipper" }, Ct)).Text, "Ship(");

        // Every tool that takes a symbol takes a text position, and answers as for the position it stands for.
        foreach (var (tool, text, position, arguments) in new (string, string, string, Dictionary<string, object?>)[]
        {
            ("dotnet_symbol", "Total(IEnumerable", "15:20", []),
            ("dotnet_find_references", "Total(IEnumerable", "15:20", []),
            ("dotnet_hierarchy", "IClock\n{\n    DateTime", "3:18", []),
            ("dotnet_call_hierarchy", "Total(IEnumerable", "15:20", []),
            ("dotnet_rename", "Total(IEnumerable", "15:20", new() { ["newName"] = "Sum" }),
            ("dotnet_change_signature", "Total(IEnumerable", "15:20", new() { ["parameters"] = new[] { new Dictionary<string, string> { ["name"] = "weekendDiscount" }, new Dictionary<string, string> { ["name"] = "prices" } } }),
            ("dotnet_move_type", "SystemClock", "8:21", new() { ["toFile"] = "src/Modern.Core/Pricing/SystemClock.cs" }),
        })
        {
            var byText = await harness.CallAsync(tool, new(arguments) { ["symbol"] = $"{Calculator}:{text}" }, Ct);
            var byPosition = await harness.CallAsync(tool, new(arguments) { ["symbol"] = $"{Calculator}:{position}" }, Ct);
            Assert.False(byText.IsError, $"{tool}: {byText.Text}");
            Assert.Equal(byPosition.Text, byText.Text);
        }
    }

    [Fact]
    public async Task AC120_AC121_AC122_text_positions_hold_in_visual_basic()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        const string Vb = "Legacy.VbLib/ShippingCalculator.vb";

        Has(await server.CallAsync("dotnet_symbol", new() { ["symbol"] = $"{Vb}:GetTotal(id)" }), "M:Legacy.Core.Orders.OrderCalculator.GetTotal(System.Int32)");
        Has(await server.CallAsync("dotnet_symbol", new() { ["symbol"] = $"{Vb}:TotalWithShipping(orderIds As" }), "ShippingCalculator.TotalWithShipping");
        Has(await server.CallAsync("dotnet_code_actions", new() { ["path"] = Vb, ["text"] = "totals.Sum() + shipping" }), $"{Vb}:14");
        foreach (var (text, reason) in new[]
        {
            ("Relies on project-level", "is in a comment"),
            ("Public Class", "starts with `Public`, which is not an identifier"),
            ("calculator", "occurs"),
            ("NotThere", "matches nothing"),
            ("TotalWithShippin", "ends inside the identifier `TotalWithShipping`"),
        })
        {
            var (isError, answer) = await server.Harness!.CallAsync("dotnet_symbol", new() { ["symbol"] = $"{Vb}:{text}" }, Ct);
            Assert.True(isError, answer);
            Has(answer, reason);
        }
    }
}
