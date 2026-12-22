using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>What the tests of dotnet_inline_method and dotnet_introduce share: a C# file and a VB one, and calls over MCP.</summary>
public abstract class MovedCodeTests
{
    protected const string Till = "src/Modern.Core/Till.cs";
    protected const string Shipping = "Legacy.VbLib/ShippingCalculator.vb";

    protected const string Code = """
        namespace Modern.Core;

        public interface IFee { decimal Fee(int n); }

        public class Till : IFee
        {
            private readonly int price = 2;
            private static readonly int rate = 3;
            private int next;

            // Adds the tax.
            public decimal WithTax(decimal amount) => amount * 1.2m;

            public decimal First(decimal a) { return WithTax(a) + 1; }

            public decimal Second(decimal b)
            {
                var total = this.WithTax(b);
                return total + WithTax(b + 1);
            }

            private decimal Half(decimal d) => d / 2;
            public decimal CallHalf() => Half(5);

            private int Priced(int q) => price * q;
            public int Shadowed(int price) => Priced(price);
            public int OnOther(Till other) => other.Priced(1);

            private static int Rated() => rate;
            private sealed class Drawer { private readonly int rate = 9; public int Get() => Rated() + rate; }

            private static string Name(object o) => "object";
            private static string Name(int i) => "int";
            private static string Named(object x) => Name(x);
            public string CallNamed() => Named(3);

            private static int Down(int n) => n < 1 ? 0 : Down(n - 1);
            public int CallDown() => Down(3);

            private static int Twice(int n) => n * 2;
            public Func<int, int> Delegated() => Twice;
            public int CallTwice() => Twice(4);

            private static int Steps(int n) { n++; return n; }
            public int CallSteps() => Steps(1);

            private static bool Conditional() =>
        #if NET
                true;
        #else
                false;
        #endif
            public bool CallConditional() => Conditional();

            public virtual int Virtual() => 1;
            public decimal Fee(int n) => n;

            public int Unused() => 1;
            internal static int Outside() => 7;

            private int Next() => ++next;
            private int Same(int v) => v;
            public int CallSame() => Same(Next());

            private static async Task<int> LaterAsync() => await Task.FromResult(1);
            public async Task<int> AwaitsAsync() => await LaterAsync();
            private static async Task<int> LooseAsync() => await Task.FromResult(1);
            public Task<int> CallLoose() => LooseAsync();
        }

        public class Lane
        {
            private readonly int fee = 4;

            public int Cost(int items)
            {
                var first = items * 3;
                return first + (items * 3);
            }

            public int CallCost() => Cost(5);

            public decimal Share(decimal sum) { return sum / 4; }
            public decimal CallShare() => Share(10);

            public int Own(int n) { return n + fee; }
            public int CallOwn(Lane other) => other.Own(1);

            public int Outer() => Till.Outside();

            public int Loop(int left)
            {
                var steps = 0;
                while (left > 0) { left--; steps++; }
                return steps;
            }

            public int Late(int n) { n++; return n * 5; }
            public int CallLate() => Late(2);

            public bool Guarded(string? s) => s != null && s.Length > 6;

            public int Spread(int n)
            {
                return Math.Max(
                    n,
                    // seven of them
                    n * 7);
            }

            public int CallSpread() => Spread(2);

            public int Apart(int n)
            {
                if (n > 0)
                {
                    return n * 11;
                }

                return -(n * 11);
            }
        }

        public class OtherLane
        {
            private readonly int fee = 40;
            public int Get(Lane lane) => lane.Own(1) + fee;
        }
        """;

    protected const string VisualBasic = """
        Imports Legacy.Core.Orders

        Public Class ShippingCalculator
            Private ReadOnly _rate As Decimal = 2D

            Public Function Plus(amount As Decimal) As Decimal
                Return amount + _rate
            End Function

            Public Function TotalWithShipping(orderIds As IEnumerable(Of Integer), shipping As Decimal) As Decimal
                Dim totals = orderIds.Count()
                Return Plus(shipping) * totals
            End Function

            Public Function Other(amount As Decimal) As Decimal
                Return Plus(amount * 3D)
            End Function

            Public Function Tripled(n As Integer) As Integer
                Return n * 3 + 1
            End Function

            Public Function CallTripled() As Integer
                Return Tripled(6)
            End Function
        End Class
        """;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static void Has(string text, string expected) => Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");

    protected static void Lacks(string text, string unexpected) => Assert.False(text.Contains(unexpected, StringComparison.Ordinal), $"Unexpected: {unexpected}\n{text}");

    protected static async Task<(FixtureCopy Copy, McpHarness Harness)> ModernAsync()
    {
        var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Till.cs"), Code, Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        return (copy, harness);
    }

    protected static async Task<string> RefusedAsync(McpHarness harness, string tool, Dictionary<string, object?> arguments, params string[] reasons)
    {
        var (isError, text) = await harness.CallAsync(tool, arguments, Ct);
        Assert.True(isError, $"{string.Join(", ", arguments)} was not refused:\n{text}");
        foreach (var reason in reasons)
        {
            Has(text, reason);
        }

        return text;
    }

    protected static async Task<string> DoneAsync(McpHarness harness, string tool, Dictionary<string, object?> arguments)
    {
        var (isError, text) = await harness.CallAsync(tool, arguments, Ct);
        Assert.False(isError, text);
        return text;
    }
}

/// <summary>Spec 006, AC-131, AC-132 and AC-136: dotnet_inline_method in C#.</summary>
public sealed class InlineMethodTests : MovedCodeTests
{
    [Fact]
    public async Task AC131_AC136_a_csharp_method_is_inlined_everywhere_or_at_one_call()
    {
        var (copy, harness) = await ModernAsync();
        using var _ = copy;
        await using var __ = harness;
        var file = copy.PathOf("src", "Modern.Core", "Till.cs");

        // One call, by its text: the method stays, with its accessibility.
        var one = await DoneAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.WithTax", ["callSite"] = $"{Till}:WithTax(b + 1)" });
        Has(one, "(b + 1) * 1.2m");
        Lacks(one, "private decimal WithTax");
        Lacks(one, "-    public decimal WithTax");
        Assert.Equal(Code, await File.ReadAllTextAsync(file, Ct)); // A preview writes nothing.
        Has(await RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.WithTax", ["callSite"] = $"{Till}:9999" }, "There is no call of"), $"{Till}:14");

        var all = await DoneAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.WithTax", ["apply"] = true });
        Has(all, "new since load: none");
        Has(all, "was public");
        var code = await File.ReadAllTextAsync(file, Ct);
        Lacks(code, "WithTax");
        Lacks(code, "Adds the tax");
        Has(code, "return a * 1.2m + 1;");
        Has(code, "var total = b * 1.2m;");
        Has(code, "return total + (b + 1) * 1.2m;");

        // An argument that runs once still does; an awaited call of an async method is inlined.
        Has(await DoneAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.Same" }), "CallSame() => Next();");
        Has(await DoneAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.LaterAsync" }), "AwaitsAsync() => await Task.FromResult(1);");
    }

    [Fact]
    public async Task AC132_inlines_that_cannot_be_or_would_change_the_code_are_refused_with_their_reason()
    {
        var (copy, harness) = await ModernAsync();
        using var _ = copy;
        await using var __ = harness;
        Task<string> Refused(string method, params string[] reasons) =>
            RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = $"Till.{method}", ["apply"] = true }, reasons);

        await Refused("Virtual", "is virtual");
        await Refused("Fee", "implements");
        await Refused("Down", "calls itself");
        await Refused("Twice", "without being called");
        await Refused("Steps", "has 2 statements");
        await Refused("Conditional", "conditional directive (#if)");
        await Refused("Unused", "Nothing in the solution calls");
        await Refused("Outside", "from another type", "Till.cs:");
        await Refused("LooseAsync", "does not await it");

        // Roslyn inlines these, they compile, and they mean something else.
        await Refused("Half", "mean something else", "operator");
        await Refused("Rated", "mean something else", "Till.rate");
        await Refused("Named", "mean something else", "Till.Name(System.Object)");
        await RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.Priced", ["callSite"] = $"{Till}:Priced(price)" }, "mean something else", "Till.price");
        await RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.Priced", ["callSite"] = $"{Till}:other.Priced(1)" }, "on another object");

        // The method group does not stop one call from being inlined.
        Has(await DoneAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "Till.Twice", ["callSite"] = $"{Till}:Twice(4)" }), "CallTwice() => 4 * 2;");
        Assert.Equal(Code, await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Till.cs"), Ct));
    }
}

/// <summary>Spec 006, AC-134 and AC-136: dotnet_introduce in C#.</summary>
public sealed class IntroduceTests : MovedCodeTests
{
    private static int Line(string text) => Code[..Code.IndexOf(text, StringComparison.Ordinal)].Count(c => c == '\n') + 1;

    [Fact]
    public async Task AC134_AC136_an_expression_becomes_a_variable()
    {
        var (copy, harness) = await ModernAsync();
        using var _ = copy;
        await using var __ = harness;
        Dictionary<string, object?> Variable(string text, string name) => new() { ["kind"] = "variable", ["path"] = Till, ["text"] = text, ["name"] = name };

        var twice = Variable("items * 3", "cost");
        await RefusedAsync(harness, "dotnet_introduce", twice, "occurs 2 times");
        await RefusedAsync(harness, "dotnet_introduce", Variable("first + (items * 3)", "items"), "already used");
        await RefusedAsync(harness, "dotnet_introduce", Variable("left > 0", "more"), "changes before the value is used", "left--");
        Has(await DoneAsync(harness, "dotnet_introduce", Variable("n * 5", "late")), "int late = n * 5;"); // n++ comes before the local too.
        await RefusedAsync(harness, "dotnet_introduce", new(Variable("s.Length", "length")) { ["overload"] = true }, "overload goes with");
        await RefusedAsync(harness, "dotnet_introduce", new(Variable("s.Length", "length")) { ["kind"] = "field" }, "Pass variable or parameter");

        await RefusedAsync(harness, "dotnet_introduce", Variable("s.Length", "length"), "only when the code before it");

        Has((await DoneAsync(harness, "dotnet_introduce", Variable("n * 7", "seven"))).ReplaceLineEndings("\n"), "            // seven of them\n-            n * 7);\n+            seven);");

        Has(await DoneAsync(harness, "dotnet_introduce", new(Variable("n * 11", "eleven")) { ["startLine"] = Line("n * 11;"), ["allOccurrences"] = true }), "1 of the 2 expressions written this way in the member is replaced");

        var all = new Dictionary<string, object?>(Variable("first + (items * 3)", "cost")) { ["apply"] = true };
        Has(await DoneAsync(harness, "dotnet_introduce", all), "new since load: none");
        Has(await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Till.cs"), Ct), "int cost = first + (items * 3);");
    }

    [Fact]
    public async Task AC134_AC136_an_expression_becomes_a_parameter_or_stays_behind_an_overload()
    {
        var (copy, harness) = await ModernAsync();
        using var _ = copy;
        await using var __ = harness;
        Dictionary<string, object?> Parameter(string text, string name, bool overload = false) =>
            new() { ["kind"] = "parameter", ["path"] = Till, ["text"] = text, ["name"] = name, ["overload"] = overload };

        // A caller that passes an int where the parameter is a decimal would divide integers: Roslyn writes it, and it compiles.
        await RefusedAsync(harness, "dotnet_introduce", Parameter("sum / 4", "share"), "would mean something else", "overload=true");
        // `fee` is another field at one caller, and another object's at the other.
        await RefusedAsync(harness, "dotnet_introduce", Parameter("n + fee", "total"), "overload=true");
        await RefusedAsync(harness, "dotnet_introduce", Parameter("n * 5", "late"), "changes before the value is used", "n++");
        // The primary constructor's parameter is not in scope at the caller (the test project).
        await RefusedAsync(harness, "dotnet_introduce", new(Parameter("clock.UtcNow", "now")) { ["path"] = "src/Modern.Core/Pricing/PriceCalculator.cs", ["apply"] = true }, "overload=true");

        var kept = await DoneAsync(harness, "dotnet_introduce", Parameter("sum / 4", "share", overload: true));
        Has(kept, "return Share(sum, sum / 4);");
        Has(kept, "decimal share");
        Assert.Equal(Code, await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Till.cs"), Ct));

        // The parameter stands where the expression did, with its indentation and the comment before it.
        Has((await DoneAsync(harness, "dotnet_introduce", Parameter("n * 7", "seven"))).ReplaceLineEndings("\n"), "            // seven of them\n-            n * 7);\n+            seven);");

        Has(await DoneAsync(harness, "dotnet_introduce", new(Parameter("items * 3", "cost")) { ["startLine"] = Line("items * 3;"), ["allOccurrences"] = true, ["apply"] = true }), "new since load: none");
        var code = await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Till.cs"), Ct);
        Has(code, "public int Cost(int items, int cost)");
        Has(code, "return cost + (cost);"); // `first` was the expression's own local: the parameter takes its place.
        Has(code, "CallCost() => Cost(5, 5 * 3);");
    }
}

/// <summary>Spec 006, AC-131, AC-134 and AC-136: both tools in Visual Basic, across languages, read-only and after an edit.</summary>
public sealed class MovedCodeAcrossTests : MovedCodeTests
{
    [Fact]
    public async Task AC131_AC134_visual_basic_is_inlined_and_introduced_and_a_classic_project_checks_clean()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        var file = copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb");
        await File.WriteAllTextAsync(file, VisualBasic, Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        Dictionary<string, object?> Introduce(string kind, string text, string name) => new() { ["kind"] = kind, ["path"] = Shipping, ["text"] = text, ["name"] = name, ["apply"] = true };

        Has(await DoneAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "ShippingCalculator.Plus", ["apply"] = true }), "new since load: none");
        Has(await DoneAsync(harness, "dotnet_introduce", Introduce("variable", "amount * 3D", "tripled")), "new since load: none");
        Has(await DoneAsync(harness, "dotnet_introduce", Introduce("parameter", "n * 3", "times")), "new since load: none");
        var code = await File.ReadAllTextAsync(file, Ct);
        Lacks(code, "Plus(");
        Has(code, "Return (shipping + _rate) * totals");
        Has(code, "Dim tripled As Decimal = amount * 3D");
        Has(code, "Function Tripled(n As Integer, times As Integer)");
        Has(code, "Return Tripled(6, 6 * 3)");
    }

    [Fact]
    public async Task AC134_a_caller_in_the_other_language_refuses_a_parameter_and_keeps_an_overload()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        var source = await File.ReadAllTextAsync(copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs"), Ct);
        Assert.Contains("GetTotal(int orderId)", source, StringComparison.Ordinal);
        var arguments = new Dictionary<string, object?> { ["kind"] = "parameter", ["path"] = "Legacy.Core/Orders/OrderCalculator.cs", ["text"] = "_repository.Find(orderId)", ["name"] = "found" };
        await RefusedAsync(harness, "dotnet_introduce", arguments, "from the other language", "ShippingCalculator.vb:", "overload=true");
        arguments["overload"] = true;
        Has(await DoneAsync(harness, "dotnet_introduce", arguments), "found");
    }

    [Fact]
    public async Task AC132_AC134_visual_basic_markup_events_and_the_other_language_are_refused_with_their_reason()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        var calculator = copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs");
        var core = await File.ReadAllTextAsync(calculator, Ct);
        await File.WriteAllTextAsync(calculator, core.Replace("        public decimal GetTotal(", "        public static decimal Flat(int n) { return n * 2m; }\n        public static decimal CallFlat() { return Flat(3); }\n\n        public decimal GetTotal(", StringComparison.Ordinal), Ct);
        var page = copy.PathOf("Legacy.Web", "Default.aspx.cs");
        var web = (await File.ReadAllTextAsync(page, Ct)).Replace("\r", string.Empty, StringComparison.Ordinal);
        var handler = web.IndexOf("        protected void btnCalculate_Click", StringComparison.Ordinal);
        var end = web.IndexOf("\n        }", handler, StringComparison.Ordinal);
        await File.WriteAllTextAsync(page, string.Concat(web.AsSpan(0, handler), "        protected void btnCalculate_Click(object sender, EventArgs e)\n        {\n            lblTotal.Text = string.Empty;", web.AsSpan(end)).Replace("if (!IsPostBack)\n            {", "if (!IsPostBack)\n            {\n                btnCalculate_Click(this, e);", StringComparison.Ordinal), Ct);
        await File.WriteAllTextAsync(copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb"), """
            Imports Legacy.Core.Orders

            Public Class Clock
                Public Event Ticked()
                Public Sub Tick()
                    RaiseEvent Ticked()
                End Sub
            End Class

            Public Class ShippingCalculator
                Private WithEvents _clock As New Clock()
                Private _left As Integer = 3

                Private Sub OnTicked() Handles _clock.Ticked
                    _left = 0
                End Sub

                Public Sub Force()
                    OnTicked()
                End Sub

                Public Function FlatHere() As Decimal
                    Return OrderCalculator.Flat(2)
                End Function

                Public Sub Drain(items As List(Of Integer))
                    Do While items.Count > 0
                        items.RemoveAt(0)
                    Loop
                    While _left > 1
                        _left -= 1
                    End While
                End Sub

                Public Function Guarded(s As String) As Boolean
                    Return s IsNot Nothing AndAlso s.Length > 6
                End Function

                Public Function Doubled(k As Integer) As Integer
                    Dim a = 1 + k * 9
                    Return a + (K * 9) + (k * 9)
                End Function

                Private Function Bump(ByVal x As Integer) As Integer
                    Return Raise(X)
                End Function
                Private Function Raise(ByRef y As Integer) As Integer
                    y += 1
                    Return y
                End Function
                Public Function CallBump() As Integer
                    Return Bump(_left)
                End Function
            End Class
            """, Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        Dictionary<string, object?> Variable(string text) => new() { ["kind"] = "variable", ["path"] = Shipping, ["text"] = text, ["name"] = "taken" };

        await RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "OrderCalculator.Flat" }, "from the other language", "ShippingCalculator.vb:");
        Has(await DoneAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "OrderCalculator.Flat", ["callSite"] = "Legacy.Core/Orders/OrderCalculator.cs:Flat(3)" }), "return 3 * 2m;");
        await RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "_Default.btnCalculate_Click" }, "is named in markup", "Default.aspx:12");
        await RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "ShippingCalculator.OnTicked" }, "handles an event");
        await RefusedAsync(harness, "dotnet_inline_method", new() { ["symbol"] = "ShippingCalculator.Bump" }, "changes its parameter x");
        await RefusedAsync(harness, "dotnet_introduce", Variable("items.Count > 0"), "changes before the value is used");
        await RefusedAsync(harness, "dotnet_introduce", Variable("_left > 1"), "changes before the value is used");
        await RefusedAsync(harness, "dotnet_introduce", Variable("s.Length > 6"), "only when the code before it lets it");
        Has(await DoneAsync(harness, "dotnet_introduce", new(Variable("(k * 9)")) { ["text"] = "k * 9", ["allOccurrences"] = true }), "Dim taken As Integer = k * 9");
    }

    [Fact]
    public async Task AC136_a_change_is_refused_when_its_file_changed_since_the_preview()
    {
        var (copy, harness) = await ModernAsync();
        using var _ = copy;
        await using var __ = harness;
        var file = copy.PathOf("src", "Modern.Core", "Till.cs");
        var inline = new Dictionary<string, object?> { ["symbol"] = "Till.WithTax" };
        var introduce = new Dictionary<string, object?> { ["kind"] = "variable", ["path"] = Till, ["text"] = "n * 5", ["name"] = "late" };
        await DoneAsync(harness, "dotnet_inline_method", inline);
        await DoneAsync(harness, "dotnet_introduce", introduce);

        var edited = Code.Replace("1.2m", "1.3m", StringComparison.Ordinal);
        await File.WriteAllTextAsync(file, edited, Ct);

        // Since the diff was shown, or on disk while the change was computed, when the watcher has not said so yet.
        await RefusedAsync(harness, "dotnet_inline_method", new(inline) { ["apply"] = true }, "Till.cs", " changed ");
        await RefusedAsync(harness, "dotnet_introduce", new(introduce) { ["apply"] = true }, "Till.cs", " changed ");
        Assert.Equal(edited, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task AC136_read_only_previews_and_refuses_to_write()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct, o => o.ReadOnly = true);
        var inline = new Dictionary<string, object?> { ["symbol"] = "OrderCalculator.TaxRate", ["apply"] = true };
        var introduce = new Dictionary<string, object?> { ["kind"] = "variable", ["path"] = "Legacy.Core/Orders/OrderCalculator.cs", ["text"] = "1 + TaxRate()", ["name"] = "factor" };
        await RefusedAsync(harness, "dotnet_inline_method", inline, "Refused to write files: Farol was started with --read-only");
        await RefusedAsync(harness, "dotnet_introduce", new(introduce) { ["apply"] = true }, "Refused to write files: Farol was started with --read-only");
        Has(await DoneAsync(harness, "dotnet_introduce", introduce), "decimal factor = 1 + TaxRate();");
    }
}
