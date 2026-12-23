using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 002, AC-60 – AC-65: the refactoring tools on the legacy fixture (C#, VB, WebForms, WPF, classic projects).</summary>
public sealed class RefactoringToolsTests
{
    private const string Calculator = "Legacy.Core/Orders/OrderCalculator.cs";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Has(string text, string expected) => Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");

    [Fact]
    public async Task AC60_rename_shows_a_diff_of_the_csharp_and_vb_references_and_writes_nothing()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var before = await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb"), Ct);

        var text = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculator.GetTotal", ["newName"] = "CalculateTotal" });

        Has(text, "preview of rename decimal OrderCalculator.GetTotal(int orderId) → CalculateTotal");
        Has(text, "+        public decimal CalculateTotal(int orderId)");
        Has(text, "_calculator.CalculateTotal(id)");
        foreach (var file in new[] { "Legacy.Desktop/MainForm.cs", "Legacy.VbLib/ShippingCalculator.vb", "Legacy.Web/Default.aspx.cs", "Legacy.Wpf/MainWindow.xaml.cs", "Legacy.Tests/OrderCalculatorTests.cs" })
        {
            Has(text, $"+++ b/{file}");
        }

        // IOrderService.GetTotal is another method with the same name: it keeps it.
        Assert.DoesNotContain("+++ b/Legacy.Web/IOrderService.cs", text, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb"), Ct));
    }

    [Fact]
    public async Task AC60_rename_with_apply_writes_the_files_and_the_check_is_clean()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculator.GetTotal", ["newName"] = "CalculateTotal", ["apply"] = true });

        Has(text, "applied rename");
        Has(text, "new since load: none");
        Assert.Contains("_calculator.CalculateTotal(id)", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb"), Ct), StringComparison.Ordinal);
        Assert.Contains("public decimal CalculateTotal(int orderId)", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC60_rename_changes_webforms_and_xaml_markup_references()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var web = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "_Default.btnCalculate_Click", ["newName"] = "OnCalculate", ["apply"] = true });
        var wpf = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "MainWindow.OnCalculateClick", ["newName"] = "OnComputeClick" });

        Has(web, "+++ b/Legacy.Web/Default.aspx");
        Has(web, "new since load: none");
        Assert.Contains("OnClick=\"OnCalculate\"", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Web", "Default.aspx"), Ct), StringComparison.Ordinal);
        Assert.Contains("+        <Button Content=\"Calculate\" Click=\"OnComputeClick\" />", wpf, StringComparison.Ordinal);
        Has(wpf, "+++ b/Legacy.Wpf/MainWindow.xaml.cs");
    }

    [Fact]
    public async Task AC61_renaming_a_type_renames_its_file_and_project_item()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculator", ["newName"] = "TotalCalculator", ["apply"] = true });

        Has(text, "renames Legacy.Core/Orders/OrderCalculator.cs → Legacy.Core/Orders/TotalCalculator.cs");
        Has(text, "new since load: none");
        Assert.False(File.Exists(server.Copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs")));
        Assert.Contains("public class TotalCalculator", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "TotalCalculator.cs"), Ct), StringComparison.Ordinal);
        Assert.Contains("<Compile Include=\"Orders\\TotalCalculator.cs\" />", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Legacy.Core.csproj"), Ct), StringComparison.Ordinal);

        // The project-file change Farol wrote does not reload the workspace: the baseline still holds.
        var check = await server.CallAsync("dotnet_check", []);
        Has(check, "new since load: none");
    }

    [Fact]
    public async Task AC61_a_moved_file_keeps_its_load_diagnostics()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var before = await server.CallAsync("dotnet_check", new() { ["scope"] = "project", ["project"] = "Legacy.Tests", ["includeExisting"] = true });

        var text = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculatorTests", ["newName"] = "CalculatorTests", ["apply"] = true });
        var check = await server.CallAsync("dotnet_check", new() { ["scope"] = "project", ["project"] = "Legacy.Tests" });

        // The copy's test project has errors at load (its MSTest package is not restored): after the move they are not new.
        Has(before, "OrderCalculatorTests.cs");
        Has(text, "renames Legacy.Tests/OrderCalculatorTests.cs → Legacy.Tests/CalculatorTests.cs");
        Has(text, "new since load: none");
        Has(check, "new since load: none");
    }

    [Fact]
    public async Task AC61_renaming_a_window_moves_its_xaml_and_the_names_of_it()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "MainWindow", ["newName"] = "OrdersWindow" });

        Has(text, "renames Legacy.Wpf/MainWindow.xaml.cs → Legacy.Wpf/OrdersWindow.xaml.cs");
        Has(text, "renames Legacy.Wpf/MainWindow.xaml → Legacy.Wpf/OrdersWindow.xaml");
        Assert.Contains("+<Window x:Class=\"Legacy.Wpf.OrdersWindow\"", text, StringComparison.Ordinal);
        Assert.Contains("+             StartupUri=\"OrdersWindow.xaml\">", text, StringComparison.Ordinal);
        Has(text, "+      <DependentUpon>OrdersWindow.xaml</DependentUpon>");
    }

    [Fact]
    public async Task AC61_rename_file_false_keeps_the_file_name()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculator", ["newName"] = "TotalCalculator", ["renameFile"] = false });

        Assert.DoesNotContain("renames ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Legacy.Core.csproj", text, StringComparison.Ordinal);
        Has(text, "+    public class TotalCalculator");
    }

    [Fact]
    public async Task AC65_a_name_that_already_exists_is_a_conflict_and_nothing_is_written()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var before = await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs"), Ct);

        var (isError, text) = await server.Harness!.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculator.GetTotal", ["newName"] = "TaxRate", ["apply"] = true }, Ct);

        Assert.True(isError, text);
        Has(text, "'TaxRate' already exists");
        Has(text, $"{Calculator}:27");
        Assert.Equal(before, await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs"), Ct));
    }

    [Fact]
    public async Task AC65_apply_refuses_when_a_file_changed_since_the_diff()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var arguments = new Dictionary<string, object?> { ["symbol"] = "OrderCalculator.GetTotal", ["newName"] = "CalculateTotal" };
        await server.CallAsync("dotnet_rename", arguments);

        var form = server.Copy.PathOf("Legacy.Desktop", "MainForm.cs");
        await File.WriteAllTextAsync(form, (await File.ReadAllTextAsync(form, Ct)) + "// edited after the diff\r\n", Ct);
        await server.CallUntilAsync("dotnet_check", [], t => t.Contains("MainForm.cs", StringComparison.Ordinal) || t.Contains("changed: 1 file", StringComparison.Ordinal));
        var (isError, text) = await server.Harness!.CallAsync("dotnet_rename", new(arguments) { ["apply"] = true }, Ct);

        Assert.True(isError, text);
        Has(text, "Legacy.Desktop/MainForm.cs changed since the diff was shown");
        Assert.DoesNotContain("CalculateTotal", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC65_read_only_refuses_apply_but_still_shows_the_diff()
    {
        await using var server = await LegacyServer.StartAsync(o => o.ReadOnly = true);
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var arguments = new Dictionary<string, object?> { ["symbol"] = "OrderCalculator.GetTotal", ["newName"] = "CalculateTotal" };

        var preview = await server.CallAsync("dotnet_rename", arguments);
        var (isError, text) = await server.Harness!.CallAsync("dotnet_rename", new(arguments) { ["apply"] = true }, Ct);

        Has(preview, "preview of rename");
        Assert.True(isError, text);
        Has(text, "Refused to write files");
    }

    [Fact]
    public async Task AC65_an_invalid_name_or_a_keyword_is_refused()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var (badError, bad) = await server.Harness!.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculator.GetTotal", ["newName"] = "2total" }, Ct);
        var (keywordError, keyword) = await server.Harness!.CallAsync("dotnet_rename", new() { ["symbol"] = "OrderCalculator.GetTotal", ["newName"] = "class" }, Ct);

        Assert.True(badError, bad);
        Has(bad, "is not a valid identifier");
        Assert.True(keywordError, keyword);
        Has(keyword, "is a C# keyword");
    }

    private static Dictionary<string, object?> Parameters(params object[] parameters) => new() { ["parameters"] = parameters };

    [Fact]
    public async Task AC62_change_signature_adds_a_parameter_then_reorders_in_csharp_and_vb()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var added = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "discount", type = "decimal", value = "0" }, new { name = "orderId" })) { ["symbol"] = "OrderCalculator.GetTotal", ["apply"] = true });
        var vb = await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb"), Ct);
        var reordered = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "orderId" }, new { name = "discount" })) { ["symbol"] = "OrderCalculator.GetTotal", ["apply"] = true });

        Has(added, "+        public decimal GetTotal(decimal discount, int orderId)");
        Has(added, "new since load: none");
        Assert.Contains("_calculator.GetTotal(0, id)", vb, StringComparison.Ordinal);
        Has(reordered, "+        public decimal GetTotal(int orderId, decimal discount)");
        Has(reordered, "new since load: none");
        Assert.Contains("_calculator.GetTotal(id, 0)", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb"), Ct), StringComparison.Ordinal);
        Assert.Contains("new OrderCalculator(repository).GetTotal(1, 0)", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Tests", "OrderCalculatorTests.cs"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Change_signature_notes_a_visual_basic_call_only_when_the_new_value_may_read_differently_there()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        // Spec 005, slice 2: lm03's change. true is the same in Visual Basic, so the VB caller needs no note.
        var same = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "orderId" }, new { name = "includeTax", type = "bool", value = "true" })) { ["symbol"] = "OrderCalculator.GetTotal" });
        Assert.DoesNotContain("ShippingCalculator.vb calls GetTotal from Visual Basic", same, StringComparison.Ordinal);

        var different = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "orderId" }, new { name = "discount", type = "decimal", value = "0m" })) { ["symbol"] = "OrderCalculator.GetTotal" });
        Has(different, "ShippingCalculator.vb calls GetTotal from Visual Basic");
    }

    [Fact]
    public async Task AC62_change_signature_of_an_interface_member_changes_its_implementations()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "id" }, new { name = "includeLines", type = "bool", value = "true" })) { ["symbol"] = "IOrderRepository.Find", ["apply"] = true });

        Has(text, "+        Order Find(int id, bool includeLines);");
        Has(text, "+        public Order Find(int id, bool includeLines)");
        Has(text, "_repository.Find(orderId, true)");
        Has(text, "new since load: none");
    }

    [Fact]
    public async Task Change_signature_keeps_the_param_documentation_in_step()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            File.WriteAllText(copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), """
                namespace Legacy.Core.Orders
                {
                    public interface IOrderRepository
                    {
                        /// <summary>Finds an order.</summary>
                        /// <param name="id">
                        /// The order's id.
                        /// </param>
                        /// <returns>The order, or null.</returns>
                        Order Find(int id);

                        void Save(Order order);
                    }

                    public static class Documented
                    {
                        /// <summary>Joins.</summary>
                        /// <param name="a">First.</param>
                        /// <param name="b">Second.</param>
                        [System.Obsolete]
                        public static string Join(string a, string b) { return a; }

                        /// <summary>Counts.</summary>
                        public static int Count() { return 0; }

                        /// <summary>Same line.</summary>
                        /// <param name="a">First.</param><param name="b">Second.</param>
                        public static string Odd(string a, string b) { return a; }
                    }
                }

                """);
            var vb = copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb");
            File.WriteAllText(vb, File.ReadAllText(vb).Replace("    Public Function TotalWithShipping(", "    ''' <summary>Adds shipping.</summary>\r\n    ''' <param name=\"orderIds\">The orders.</param>\r\n    ''' <param name=\"shipping\">Its cost.</param>\r\n    Public Function TotalWithShipping(", StringComparison.Ordinal));
        });
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        async Task<string> Core() => (await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), Ct)).ReplaceLineEndings("\n");

        // Agents give the whole element as often as its text: either way there is one <param>.
        var parameters = Parameters(new { name = "tenant", type = "string", value = "null", doc = "<param name=\"tenant\">The tenant, or <c>null</c> for all, unlike <paramref name=\"id\"/>.</param>" }, new { name = "id" });
        var find = await server.CallAsync("dotnet_change_signature", new(parameters) { ["symbol"] = "IOrderRepository.Find", ["apply"] = true });
        Assert.Contains("""
                    /// <summary>Finds an order.</summary>
                    /// <param name="tenant">The tenant, or <c>null</c> for all, unlike <paramref name="id"/>.</param>
                    /// <param name="id">
                    /// The order's id.
                    /// </param>
                    /// <returns>The order, or null.</returns>
                    Order Find(string tenant, int id);
            """.ReplaceLineEndings("\n"), await Core(), StringComparison.Ordinal);
        Assert.DoesNotContain("pass doc for", find, StringComparison.Ordinal);

        // Removed and reordered; a doc that is not XML is escaped; without a doc, no line and a note.
        var join = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "max", type = "int", value = "0", doc = "Kept when length < max & not 0." }, new { name = "b" }, new { name = "c", type = "int", value = "0" })) { ["symbol"] = "Documented.Join", ["apply"] = true });
        Assert.Contains("""
                    /// <summary>Joins.</summary>
                    /// <param name="max">Kept when length &lt; max &amp; not 0.</param>
                    /// <param name="b">Second.</param>
                    [System.Obsolete]
            """.ReplaceLineEndings("\n"), await Core(), StringComparison.Ordinal);
        Has(join, "pass doc for c to write the <param> too");

        await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "from", type = "int", value = "0", doc = "/// <param name='from'>\n/// Where to start.\n/// </param>" })) { ["symbol"] = "Documented.Count", ["apply"] = true });
        Assert.Contains("/// <summary>Counts.</summary>\n            /// <param name=\"from\">Where to start.</param>\n            public static int Count(int from)".Replace("            ", "        "), await Core(), StringComparison.Ordinal);

        var empty = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "from" }, new { name = "until", type = "int", value = "0", doc = "<param name=\"until\"/>" })) { ["symbol"] = "Documented.Count", ["apply"] = true });
        Has(empty, "pass doc for until to write the <param> too");
        Assert.DoesNotContain("name=\"until\"", await Core(), StringComparison.Ordinal);

        var odd = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "b" }, new { name = "a" })) { ["symbol"] = "Documented.Odd", ["apply"] = true });
        Has(odd, "in a layout Farol does not rewrite");
        Assert.Contains("/// <param name=\"a\">First.</param><param name=\"b\">Second.</param>", await Core(), StringComparison.Ordinal);

        await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "shipping" }, new { name = "note", type = "String", value = "Nothing", doc = "A note." })) { ["symbol"] = "ShippingCalculator.TotalWithShipping", ["apply"] = true });
        var visualBasic = (await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb"), Ct)).ReplaceLineEndings("\n");
        Assert.Contains("    ''' <summary>Adds shipping.</summary>\n    ''' <param name=\"shipping\">Its cost.</param>\n    ''' <param name=\"note\">A note.</param>\n    Public Function", visualBasic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Change_signature_finds_param_documentation_apart_from_its_declaration_and_says_when_it_writes_none()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy => File.WriteAllText(copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), """
            namespace Legacy.Core.Orders
            {
                public interface IOrderRepository
                {
                    Order Find(int id);

                    void Save(Order order);
                }

                public partial class Apart
                {
                    /// <param name="a">First.</param>
                    /// <param name="b">Second.</param>

                    // A comment between them.
                    public Apart(string a, string b) { }

                    /// <param
                    /// name="a">First.</param>
                    /// <param name="b">Second.</param>
                    public static string Broken(string a, string b) { return b; }

                    partial void Part(int a, int b);

                    /// <param name="x">First.</param>
                    /// <param name="y">Second.</param>
                    partial void Part(int x, int y) { }
                }
            }

            """));
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        async Task<string> Core() => (await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), Ct)).ReplaceLineEndings("\n");

        var constructor = await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "b" }, new { name = "c", type = "int", value = "0" })) { ["symbol"] = "M:Legacy.Core.Orders.Apart.#ctor(System.String,System.String)", ["apply"] = true });
        Has(constructor, "Apart's constructor documents its parameters: pass doc for c");
        Assert.Contains("        {\n            /// <param name=\"b\">Second.</param>\n\n            // A comment between them.\n            public Apart(string b, int c)".Replace("            ", "        ").Replace("        {", "    {"), await Core(), StringComparison.Ordinal);

        Has(await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "b" })) { ["symbol"] = "Apart.Broken" }), "documents the parameters of Broken in a layout Farol does not rewrite");
        Has(await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "id" }, new { name = "x", type = "int", value = "0", doc = "A \u0001 doc." })) { ["symbol"] = "IOrderRepository.Find" }), "Find does not document its parameters: the doc given is not written");

        await server.CallAsync("dotnet_change_signature", new(Parameters(new { name = "b" })) { ["symbol"] = "Apart.Part", ["apply"] = true });
        Assert.DoesNotContain("<param name=\"x\">", await Core(), StringComparison.Ordinal);
        Assert.Contains("<param name=\"y\">Second.</param>", await Core(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC62_an_implementation_or_a_wrong_type_is_refused()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var (implementationError, implementation) = await server.Harness!.CallAsync("dotnet_change_signature", new(Parameters(new { name = "id" }, new { name = "x", type = "int", value = "0" })) { ["symbol"] = "InMemoryOrderRepository.Find" }, Ct);
        var (typeError, type) = await server.Harness!.CallAsync("dotnet_change_signature", new(Parameters(new { name = "orderId" }, new { name = "x", type = "NoSuchType", value = "0" })) { ["symbol"] = "OrderCalculator.GetTotal" }, Ct);

        Assert.True(implementationError, implementation);
        Has(implementation, "implements");
        Assert.True(typeError, type);
        Has(type, "'NoSuchType' is not a type known");
    }

    [Fact]
    public async Task AC63_move_type_to_another_namespace_adds_the_imports_and_the_check_is_clean()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "OrderCalculator", ["toNamespace"] = "Legacy.Core.Billing", ["apply"] = true });

        Has(text, "+namespace Legacy.Core.Billing");
        Has(text, "+using Legacy.Core.Billing;");
        Has(text, "+Imports Legacy.Core.Billing");
        Has(text, "new since load: none");
        var check = await server.CallAsync("dotnet_check", new() { ["scope"] = "solution" });
        Has(check, "new since load: none");
    }

    [Fact]
    public async Task AC63_move_type_to_a_new_file_of_a_classic_project_lists_it()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "OrderLine", ["toFile"] = "Legacy.Core/Orders/OrderLine.cs", ["apply"] = true });

        Has(text, "+++ b/Legacy.Core/Orders/OrderLine.cs");
        Has(text, "new since load: none");
        Assert.Contains("public class OrderLine", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "OrderLine.cs"), Ct), StringComparison.Ordinal);
        Assert.DoesNotContain("class OrderLine", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "Order.cs"), Ct), StringComparison.Ordinal);
        Assert.Contains("<Compile Include=\"Orders\\OrderLine.cs\" />", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Legacy.Core.csproj"), Ct), StringComparison.Ordinal);
        var check = await server.CallAsync("dotnet_check", new() { ["scope"] = "solution" });
        Has(check, "new since load: none");
    }

    [Fact]
    public async Task AC63_move_type_out_of_a_namespace_it_empties_does_not_import_that_namespace()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "LegacySerializer", ["toNamespace"] = "Legacy.Core.Storage", ["apply"] = true });

        Has(text, "+namespace Legacy.Core.Storage");
        Assert.DoesNotContain("+using Legacy.Core.Serialization;", text, StringComparison.Ordinal);
        Has(text, "new since load: none");
    }

    [Fact]
    public async Task AC63_move_type_keeps_the_usings_a_file_writes_inside_its_namespace_block()
    {
        // DNN's style: the usings sit inside the namespace block. Changing the namespace in place must not copy them above
        // the file's header, and a using of the new namespace itself goes away.
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            var path = copy.PathOf("Legacy.Core", "Serialization", "LegacySerializer.cs");
            var text = File.ReadAllText(path);
            text = text.Replace("using System.IO;\r\nusing System.Runtime.Serialization;\r\nusing System.Runtime.Serialization.Formatters.Binary;\r\n\r\nnamespace Legacy.Core.Serialization\r\n{\r\n", "namespace Legacy.Core.Serialization\r\n{\r\n    using System.IO;\r\n    using System.Runtime.Serialization;\r\n    using System.Runtime.Serialization.Formatters.Binary;\r\n    using Legacy.Core.Orders;\r\n\r\n", StringComparison.Ordinal)
                .Replace("using System.IO;\nusing System.Runtime.Serialization;\nusing System.Runtime.Serialization.Formatters.Binary;\n\nnamespace Legacy.Core.Serialization\n{\n", "namespace Legacy.Core.Serialization\n{\n    using System.IO;\n    using System.Runtime.Serialization;\n    using System.Runtime.Serialization.Formatters.Binary;\n    using Legacy.Core.Orders;\n\n", StringComparison.Ordinal);
            Assert.Contains("    using Legacy.Core.Orders;", text, StringComparison.Ordinal);
            File.WriteAllText(path, text);
        });
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "LegacySerializer", ["toNamespace"] = "Legacy.Core.Orders", ["apply"] = true });

        Has(text, "+namespace Legacy.Core.Orders");
        Has(text, "-    using Legacy.Core.Orders;");
        Assert.DoesNotContain("+using System.IO;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("+using Legacy.Core.Orders;", text, StringComparison.Ordinal);
        var file = await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Serialization", "LegacySerializer.cs"), Ct);
        Assert.StartsWith("namespace Legacy.Core.Orders", file.TrimStart('\uFEFF'), StringComparison.Ordinal);
        Assert.Contains("    using System.IO;", file, StringComparison.Ordinal);
        // The file was edited just before the load, so its old CS0168 warning counts as new; no error may appear.
        Assert.DoesNotContain("· error", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC63_a_new_file_gets_only_the_usings_the_moved_type_uses()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy => File.WriteAllText(copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Text;

            namespace Legacy.Core.Orders
            {
                public interface IOrderRepository
                {
                    Order Find(int id);
                }

                /// <summary>Written with <see cref="StringBuilder"/>.</summary>
                public class RepositoryNames
                {
                    public List<string> Names { get; } = new List<string>();
                }

                public class PlainName
                {
                    public string Name { get; set; }
                }
            }

            """));
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        // The cref counts as a use, although the project does not build its documentation.
        await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "RepositoryNames", ["toFile"] = "Legacy.Core/Orders/RepositoryNames.cs", ["apply"] = true });
        var names = (await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "RepositoryNames.cs"), Ct)).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        Assert.StartsWith("using System.Collections.Generic;\nusing System.Text;\n\nnamespace Legacy.Core.Orders\n{\n", names, StringComparison.Ordinal);

        await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "PlainName", ["toFile"] = "Legacy.Core/Orders/PlainName.cs", ["apply"] = true });
        var plain = (await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "PlainName.cs"), Ct)).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        Assert.StartsWith("namespace Legacy.Core.Orders\n{\n", plain, StringComparison.Ordinal);

        // An existing file keeps its own usings, used or not, and gets none it does not need.
        await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "PlainName", ["toFile"] = "Legacy.Core/Orders/IOrderRepository.cs", ["apply"] = true });
        var back = (await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), Ct)).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        Assert.StartsWith("using System;\nusing System.Collections.Generic;\nusing System.IO;\nusing System.Text;\n\nnamespace", back, StringComparison.Ordinal);
        Has(await server.CallAsync("dotnet_check", new() { ["scope"] = "solution" }), "new since load: none");
    }

    [Fact]
    public async Task AC63_a_new_visual_basic_file_gets_only_the_imports_the_moved_type_uses()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            var path = copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb");
            File.WriteAllText(path, "Imports System.IO\r\nImports System.Text\r\n" + File.ReadAllText(path) + "\r\nPublic Class Label\r\n    Public Property Text As StringBuilder\r\nEnd Class\r\n");
        });
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "Legacy.VbLib.Label", ["toFile"] = "Legacy.VbLib/Label.vb", ["apply"] = true });

        var file = (await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.VbLib", "Label.vb"), Ct)).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        Assert.StartsWith("Imports System.Text\n\nPublic Class Label\n", file, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC63_a_file_of_a_multi_target_project_gets_only_the_usings_the_moved_type_uses(bool existing)
    {
        var (copy, harness) = await ExtractByTextTests.ModernAsync(c =>
        {
            File.WriteAllText(c.PathOf("src", "Modern.Core", "Pricing", "Labels.cs"), "using System.Globalization;\nusing System.Text;\nusing Map = System.Collections.Generic.Dictionary<string,\n    System.Collections.Generic.List<int>>;\n\nnamespace Modern.Core.Pricing;\n\npublic class Label\n{\n    public StringBuilder Text { get; } = new();\n}\n\npublic class Other\n{\n    public Map Items { get; } = new();\n}\n");
            if (existing)
            {
                File.WriteAllText(c.PathOf("src", "Modern.Core", "Pricing", "Label.cs"), "using System.Net;\n\nnamespace Modern.Core.Pricing;\n\npublic class First\n{\n}\n");
            }
        });
        await using (harness)
        using (copy)
        {
            var (error, text) = await harness.CallAsync("dotnet_move_type", new() { ["symbol"] = "Label", ["toFile"] = "src/Modern.Core/Pricing/Label.cs", ["apply"] = true }, Ct);

            Assert.False(error, text);
            var file = (await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Pricing", "Label.cs"), Ct)).TrimStart('\uFEFF').ReplaceLineEndings("\n");
            Assert.StartsWith((existing ? "using System.Net;\n" : string.Empty) + "using System.Text;\n\nnamespace Modern.Core.Pricing;\n", file, StringComparison.Ordinal);
            Assert.DoesNotContain("· error", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AC63_of_two_usings_on_one_line_the_new_file_gets_the_used_one()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            var path = copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs");
            File.WriteAllText(path, "using System.IO; using System.Text;\r\nusing System.Net;\r\n" + File.ReadAllText(path).TrimStart('\uFEFF').TrimEnd().TrimEnd('}') + "    public class PlainName { public StringBuilder Text; }\r\n}\r\n");
        });
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "PlainName", ["toFile"] = "Legacy.Core/Orders/PlainName.cs", ["apply"] = true });

        var file = await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "PlainName.cs"), Ct);
        Assert.StartsWith("using System.Text;\n\nnamespace Legacy.Core.Orders\n", file.TrimStart('\uFEFF').ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC63_a_new_file_keeps_its_usings_when_the_type_has_code_no_framework_compiles()
    {
        await using var server = await LegacyServer.StartAsync(prepare: copy => File.WriteAllText(copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), """
            using System.Text;

            namespace Legacy.Core.Orders
            {
                public interface IOrderRepository
                {
                    Order Find(int id);
                }

                public class Conditional
                {
            #if NEVER_DEFINED
                    public StringBuilder Text;
            #endif
                }
            }

            """));
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "Conditional", ["toFile"] = "Legacy.Core/Orders/Conditional.cs", ["apply"] = true });

        Assert.Contains("using System.Text;", await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "Conditional.cs"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC63_a_file_without_usings_starts_as_it_did_when_the_name_ends_up_qualified()
    {
        // Legacy.Core.Kind would win over a using of the new namespace, so the users write Lookups.Kind and no using stays.
        const string Start = "// A header.\r\nnamespace Legacy.Core.Orders\r\n{\r\n";
        await using var server = await LegacyServer.StartAsync(prepare: copy =>
        {
            File.WriteAllText(copy.PathOf("Legacy.Core", "Orders", "Order.cs"), File.ReadAllText(copy.PathOf("Legacy.Core", "Orders", "Order.cs")).TrimEnd().TrimEnd('}') + "    public enum Kind { A }\r\n}\r\n\r\nnamespace Legacy.Core\r\n{\r\n    public enum Kind { Other }\r\n}\r\n");
            File.WriteAllText(copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), Start + "    public interface IOrderRepository\r\n    {\r\n        Order Find(int id);\r\n\r\n        Kind KindOf(int id);\r\n    }\r\n}\r\n", new System.Text.UTF8Encoding(true));
            File.WriteAllText(copy.PathOf("Legacy.Core", "Orders", "InMemoryOrderRepository.cs"), File.ReadAllText(copy.PathOf("Legacy.Core", "Orders", "InMemoryOrderRepository.cs")).Replace("IOrderRepository\r\n    {", "IOrderRepository\r\n    {\r\n        public Kind KindOf(int id) => Kind.A;\r\n", StringComparison.Ordinal).Replace("IOrderRepository\n    {", "IOrderRepository\n    {\n        public Kind KindOf(int id) => Kind.A;\n", StringComparison.Ordinal));
        });
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "Legacy.Core.Orders.Kind", ["toNamespace"] = "Legacy.Core.Orders.Lookups", ["toFile"] = "Legacy.Core/Orders/Lookups/Kind.cs", ["apply"] = true });

        Has(text, "Lookups.Kind KindOf(int id)");
        var file = await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "IOrderRepository.cs"), Ct);
        Assert.StartsWith(Start, file.TrimStart('\uFEFF'), StringComparison.Ordinal);
        Assert.DoesNotContain("· error", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC63_move_type_to_another_namespace_within_its_file_gives_it_its_own_block()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_move_type", new() { ["symbol"] = "OrderLine", ["toNamespace"] = "Legacy.Core.Lines", ["apply"] = true });

        Has(text, "+namespace Legacy.Core.Lines");
        Has(text, "+using Legacy.Core.Lines;");
        Has(text, "new since load: none");
        var check = await server.CallAsync("dotnet_check", new() { ["scope"] = "solution" });
        Has(check, "new since load: none");
    }

    [Fact]
    public async Task AC64_extract_method_moves_the_statements_into_a_new_method_and_calls_it()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_extract_method", new() { ["path"] = Calculator, ["startLine"] = 17, ["endLine"] = 21, ["name"] = "LoadOrder", ["apply"] = true });

        Has(text, "LoadOrder(orderId)");
        Has(text, "new since load: none");
        var code = await File.ReadAllTextAsync(server.Copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs"), Ct);
        Assert.Contains("LoadOrder(int orderId)", code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC64_extract_method_works_in_visual_basic()
    {
        await using var server = await LegacyServer.StartAsync();
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");

        var text = await server.CallAsync("dotnet_extract_method", new() { ["path"] = "Legacy.VbLib/ShippingCalculator.vb", ["startLine"] = 13, ["endLine"] = 13, ["name"] = "LoadTotals", ["apply"] = true });

        Has(text, "LoadTotals(orderIds)");
        Has(text, "new since load: none");
    }

    [Fact]
    public async Task AC65_every_write_tool_refuses_apply_in_read_only_and_still_shows_the_diff()
    {
        await using var server = await LegacyServer.StartAsync(o => o.ReadOnly = true);
        Assert.SkipUnless(server.Available, "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var calls = new (string Tool, Dictionary<string, object?> Arguments)[]
        {
            ("dotnet_change_signature", new(Parameters(new { name = "discount", type = "decimal", value = "0" }, new { name = "orderId" })) { ["symbol"] = "OrderCalculator.GetTotal" }),
            ("dotnet_move_type", new() { ["symbol"] = "OrderCalculator", ["toNamespace"] = "Legacy.Core.Billing" }),
            ("dotnet_extract_method", new() { ["path"] = Calculator, ["startLine"] = 17, ["endLine"] = 21, ["name"] = "LoadOrder" }),
        };

        foreach (var (tool, arguments) in calls)
        {
            Has(await server.CallAsync(tool, arguments), "preview of ");
            var (isError, text) = await server.Harness!.CallAsync(tool, new(arguments) { ["apply"] = true }, Ct);
            Assert.True(isError, $"{tool}: {text}");
            Has(text, "Refused to write files");
        }
    }
}
