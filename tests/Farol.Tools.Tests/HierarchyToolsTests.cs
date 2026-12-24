using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 006, AC-133, AC-135 and AC-136: dotnet_extract_interface and dotnet_pull_members_up.</summary>
public sealed class HierarchyToolsTests
{
    private const string Code = """
        namespace Modern.Core;

        public interface IFed { void Feed(); }

        public class Animal
        {
            protected string _name = "";
            protected int _legs = 4;

            public virtual string Name => _name;
        }

        public class Dog : Animal, IFed
        {
            private int _age = 1;
            private new int _legs = 3;

            // How old.
            public int Age() => _age;

            /// <summary>Barks.</summary>
            public string Bark()
            {
                var text = @"a


        b";
                return text + _name;
            }

            public void Feed() { }

            public int Legs() => _legs;

            public string Parent() => base.Name;

            public string Tell(int x) => "int";

            public string Tell(object x) => "object";

            public string Told() => Tell(1) + Age();

            public static int Zero() => 0;

            private int Secret() => 5;

            public int Told2() => Secret();
        }

        public class Cat : Animal
        {
            public int Lives { get; set; } = 9;

            public int Left() => Lives - 1;
        }

        public class Till
        {
            private int _total = 1;

            public int Total() => _total;

            public string Code { get; set; } = "";

            public override string ToString() => Code;

            public event System.EventHandler Closed;

            public void Close(bool now = true) => Closed?.Invoke(this, System.EventArgs.Empty);
        }

        public class Owner { public static string Ask(Dog dog) => dog.Tell(2) + new Cat().Left(); }
        """;

    private const string Path = "src/Modern.Core/Animals.cs";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Extract(string type, string name, string? members = null, bool apply = false) =>
        new() { ["type"] = type, ["name"] = name, ["members"] = members, ["apply"] = apply };

    private static Dictionary<string, object?> Pull(string members, string? to = null, string? newBaseClass = null, bool asAbstract = false, bool apply = false) =>
        new() { ["members"] = members, ["to"] = to, ["newBaseClass"] = newBaseClass, ["abstract"] = asAbstract, ["apply"] = apply };

    private static async Task<string> DoneAsync(McpHarness harness, string tool, Dictionary<string, object?> arguments, params string[] expected)
    {
        var (isError, text) = await harness.CallAsync(tool, arguments, Ct);
        text = text.Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.False(isError, text);
        Assert.All(expected, e => Assert.True(text.Contains(e, StringComparison.Ordinal), $"Missing: {e}\n{text}"));
        return text;
    }

    private static async Task RefusedAsync(McpHarness harness, string tool, Dictionary<string, object?> arguments, params string[] expected)
    {
        var (isError, text) = await harness.CallAsync(tool, arguments, Ct);
        Assert.True(isError, text);
        Assert.All(expected, e => Assert.True(text.Contains(e, StringComparison.Ordinal), $"Missing: {e}\n{text}"));
    }

    private static async Task<(FixtureCopy Copy, McpHarness Harness)> LoadModernAsync()
    {
        var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Animals.cs"), Code.Replace("\r", string.Empty, StringComparison.Ordinal), Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        return (copy, harness);
    }

    [Fact]
    public async Task AC133_an_interface_is_written_as_the_type_is_and_a_name_that_clashes_is_a_conflict()
    {
        var (copy, harness) = await LoadModernAsync();
        using var _ = copy;
        await using var __ = harness;
        const string tool = "dotnet_extract_interface";

        await RefusedAsync(harness, tool, Extract("Till", "Animal"), "already has class Animal");
        await RefusedAsync(harness, tool, Extract("Till", "2x"), "is not a type name");
        await RefusedAsync(harness, tool, Extract("Dog", "IDog", "Zero"), "cannot be in an interface");
        await RefusedAsync(harness, tool, Extract("Dog", "IDog", "Secret"), "cannot be in an interface");
        await RefusedAsync(harness, tool, Extract("Dog", "IDog", "Name"), "declares no member 'Name'");
        await RefusedAsync(harness, tool, Extract("IFed", "IDog"), "cannot implement an interface");

        // Some members, an overload by its signature; the header gets no blank line.
        await DoneAsync(harness, tool, Extract("Dog", "IDog", "Tell(object),Age"), "+public class Dog : Animal, IFed, IDog\n {", "+    int Age();\n+    string Tell(object x);\n+}");
        Assert.False(File.Exists(copy.PathOf("src", "Modern.Core", "IDog.cs")));

        // All of them: no static, nothing of object's; the namespace is file-scoped, as the type's file is.
        await DoneAsync(harness, tool, Extract("Till", "ITill", apply: true), "new since load: none");
        Assert.Equal("""
            namespace Modern.Core;

            public interface ITill
            {
                string Code { get; set; }

                event EventHandler Closed;

                void Close(bool now = true);
                int Total();
            }

            """.Replace("\r", string.Empty, StringComparison.Ordinal), await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "ITill.cs"), Ct));
        Assert.Contains("public class Till : ITill\n{\n", await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Animals.cs"), Ct), StringComparison.Ordinal);

        // Roslyn's own pull-up has none of Farol's checks, so the lightbulb does not offer it.
        var (_, actions) = await harness.CallAsync("dotnet_code_actions", new() { ["path"] = Path, ["text"] = "Bark()" }, Ct);
        Assert.DoesNotContain("pull member up", actions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC135_members_move_to_a_base_or_a_new_one_and_what_would_break_or_rebind_is_refused()
    {
        var (copy, harness) = await LoadModernAsync();
        using var _ = copy;
        await using var __ = harness;
        const string tool = "dotnet_pull_members_up";

        await RefusedAsync(harness, tool, Pull("Dog.Age"), "several base types", "Animal", "IFed");
        await RefusedAsync(harness, tool, Pull("Dog.Age", "Till"), "'Till' is not a base class or an interface of class Dog");
        await RefusedAsync(harness, tool, Pull("Dog.Age", "Animal", "Pet"), "not both");
        await RefusedAsync(harness, tool, Pull("Dog.Age", newBaseClass: "Pet"), "already has the base class Modern.Core.Animal", "to=Animal");
        await RefusedAsync(harness, tool, Pull("Dog.Feed", "IFed"), "already declares void Feed()");
        await RefusedAsync(harness, tool, Pull("Dog.Zero", "IFed"), "cannot be in Modern.Core.IFed");
        await RefusedAsync(harness, tool, Pull("Dog._age", "Animal", asAbstract: true), "it is a field");
        await RefusedAsync(harness, tool, Pull("Dog.Tell(string)", "Animal"), "declares no member");

        // What would not compile, in the type, in another one below the base, or in the base.
        await RefusedAsync(harness, tool, Pull("Dog.Secret", "Animal"), "CS0122");
        await RefusedAsync(harness, tool, Pull("Dog.Age", "Animal", asAbstract: true), "CS0534", "Cat");
        await RefusedAsync(harness, tool, Pull("Dog.Age", "Animal"), "CS0103", "_age");

        // What would compile and use something else: a field hidden by a new one, base, the overload left behind.
        await RefusedAsync(harness, tool, Pull("Dog.Legs", "Animal"), "would use something else", "Modern.Core.Dog._legs");
        await RefusedAsync(harness, tool, Pull("Dog.Tell(int)", "Animal"), "would use something else", "Modern.Core.Dog.Tell(System.Int32)");

        // The comment goes with its member, no blank line is left, and the string keeps its own.
        var diff = await DoneAsync(harness, tool, Pull("Dog.Age,Bark,_age", "Animal"), "+    private int _age = 1;\n", "     // How old.\n     public int Age() => _age;\n", "+public class Dog : Animal, IFed\n+{\n+    private new int _legs = 3;\n \n     public void Feed() { }\n");
        Assert.DoesNotContain("+\n+\n", diff, StringComparison.Ordinal);
        await DoneAsync(harness, tool, Pull("Dog.Tell", "Animal"), "pull Tell(int), Tell(object) of class Dog up to class Animal");
        await DoneAsync(harness, tool, Pull("Till.Code", newBaseClass: "TillBase", asAbstract: true), "+public abstract class TillBase", "+    public abstract string Code { get; set; }", "public override string Code");
        await DoneAsync(harness, tool, Pull("Dog.Age", "IFed"), "+public interface IFed { int Age(); void Feed(); }");

        await DoneAsync(harness, tool, Pull("Cat.Lives,Left", apply: true), "new since load: none");
        await DoneAsync(harness, tool, Pull("Till.Total,_total", newBaseClass: "TillBase", apply: true), "new since load: none");
        Assert.Equal(
            "namespace Modern.Core;\n\npublic class TillBase\n{\n    private int _total = 1;\n\n    public int Total() => _total;\n}\n",
            await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "TillBase.cs"), Ct));
        var animals = await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", "Animals.cs"), Ct);
        Assert.Contains("public class Cat : Animal\n{\n}\n", animals, StringComparison.Ordinal);
        Assert.Contains("public class Till : TillBase\n{\n    public string Code", animals, StringComparison.Ordinal);
    }

    private static void HasStart(string start, string text) => Assert.True(text.StartsWith(start, StringComparison.Ordinal), text);

    [Fact]
    public async Task AC135_a_new_file_is_written_as_the_file_the_type_comes_from()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        const string Top = "// <copyright file=\"Shed.cs\">\n// Licensed under the MIT license.\n// </copyright>\nnamespace Modern.Core.Yard\n{\n    using System;\n    using System.Text;\n\n    using Modern.Core.Pricing;\n\n";
        await File.WriteAllTextAsync(
            copy.PathOf("src", "Modern.Core", "Shed.cs"),
            Top + "    public class Shed\n    {\n        /// <summary>The tools.</summary>\n        public StringBuilder Tools(PriceCalculator price) => new(price.ToString());\n\n        public DateTime Built() => DateTime.MinValue;\n    }\n\n    public class Rake\n    {\n        public StringBuilder Teeth() => new();\n    }\n}\n",
            Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Global.cs"), "// Copyright Acme.\n\nusing System.Text;\n\npublic class Loose\n{\n    public int One() => 1;\n    public StringBuilder Two() => new();\n}\n", Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Plain.cs"), "// Text stays until the API moves.\nusing System.Text;\n\nnamespace Modern.Core.Yard;\n\npublic class Plain\n{\n    public StringBuilder Two() => new();\n}\n", Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct); // Without it, net48 has no references where there is no targeting pack.
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        async Task<string> WrittenAsync(string name) => (await File.ReadAllTextAsync(copy.PathOf("src", "Modern.Core", name), Ct)).ReplaceLineEndings("\n");

        await DoneAsync(harness, "dotnet_move_type", new() { ["symbol"] = "Modern.Core.Yard.Rake", ["toFile"] = "src/Modern.Core/Rake.cs", ["apply"] = true }, "new since load: none");
        Assert.Equal(Top.Replace("Shed.cs", "Rake.cs", StringComparison.Ordinal) + "    public class Rake\n    {\n        public StringBuilder Teeth() => new();\n    }\n}\n", await WrittenAsync("Rake.cs"));

        await DoneAsync(harness, "dotnet_extract_interface", Extract("Modern.Core.Yard.Shed", "IShed", "Built", apply: true), "new since load: none");
        HasStart("// <copyright file=\"IShed.cs\">\n// Licensed under the MIT license.\n// </copyright>\nnamespace Modern.Core.Yard\n{\n    public interface IShed\n    {\n        DateTime Built();", await WrittenAsync("IShed.cs"));

        // The blank line below the header stays, the header is there once, and a comment about a using is not one.
        await DoneAsync(harness, "dotnet_extract_interface", Extract("Loose", "ILoose", "One", apply: true), "new since load: none");
        HasStart("// Copyright Acme.\n\npublic interface ILoose\n{", await WrittenAsync("ILoose.cs"));
        await DoneAsync(harness, "dotnet_extract_interface", Extract("Modern.Core.Yard.Plain", "IPlain", "Two", apply: true), "new since load: none");
        HasStart("using System.Text;\n\nnamespace Modern.Core.Yard;\n\npublic interface IPlain\n{", await WrittenAsync("IPlain.cs"));

        await DoneAsync(harness, "dotnet_pull_members_up", Pull("Modern.Core.Yard.Shed.Tools", newBaseClass: "ShedBase", apply: true), "new since load: none");
        HasStart("// <copyright file=\"ShedBase.cs\">\n// Licensed under the MIT license.\n// </copyright>\nnamespace Modern.Core.Yard\n{\n    using System.Text;\n\n    using Modern.Core.Pricing;\n\n    public class ShedBase\n    {\n        /// <summary>The tools.</summary>\n        public StringBuilder Tools(", await WrittenAsync("ShedBase.cs"));
    }

    [Fact]
    public async Task AC133_AC135_AC136_a_classic_project_lists_the_new_file_and_visual_basic_and_read_only_are_respected()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        var shipping = copy.PathOf("Legacy.VbLib", "ShippingCalculator.vb");
        await using (var harness = await McpHarness.StartAsync(copy.Root, Ct))
        {
            await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);

            await RefusedAsync(harness, "dotnet_pull_members_up", Pull("ShippingCalculator.TotalWithShipping", newBaseClass: "ShippingBase"), "Roslyn pulls members up in C# only");
            await DoneAsync(harness, "dotnet_extract_interface", Extract("ShippingCalculator", "IShipping", "totalwithshipping", apply: true), "new since load: none");
            Assert.Contains("Implements IShipping.TotalWithShipping", await File.ReadAllTextAsync(shipping, Ct), StringComparison.Ordinal);
            Assert.StartsWith("Public Interface IShipping", await File.ReadAllTextAsync(copy.PathOf("Legacy.VbLib", "IShipping.vb"), Ct), StringComparison.Ordinal);
            Assert.Contains("<Compile Include=\"IShipping.vb\" />", await File.ReadAllTextAsync(copy.PathOf("Legacy.VbLib", "Legacy.VbLib.vbproj"), Ct), StringComparison.Ordinal);

            // The namespace is a block, as the type's file has it.
            await DoneAsync(harness, "dotnet_pull_members_up", Pull("InMemoryOrderRepository.Save,Find,_orders", newBaseClass: "RepositoryBase", apply: true), "new since load: none");
            Assert.Contains("namespace Legacy.Core.Orders\n{\n    public class RepositoryBase\n    {", (await File.ReadAllTextAsync(copy.PathOf("Legacy.Core", "Orders", "RepositoryBase.cs"), Ct)).Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains("RepositoryBase.cs", await File.ReadAllTextAsync(copy.PathOf("Legacy.Core", "Legacy.Core.csproj"), Ct), StringComparison.Ordinal);

            // A file that changed since the preview is not written over.
            var extract = Extract("OrderCalculator", "IOrderCalculator");
            await DoneAsync(harness, "dotnet_extract_interface", extract, "decimal GetTotal(int orderId);");
            var calculator = copy.PathOf("Legacy.Core", "Orders", "OrderCalculator.cs");
            await File.AppendAllTextAsync(calculator, "// edited\n", Ct);
            await RefusedAsync(harness, "dotnet_extract_interface", new(extract) { ["apply"] = true }, "changed");
        }

        await using var readOnly = await McpHarness.StartAsync(copy.Root, Ct, o => o.ReadOnly = true);
        await RefusedAsync(readOnly, "dotnet_extract_interface", Extract("OrderCalculator", "IOrderCalculator", apply: true), "--read-only");
        await RefusedAsync(readOnly, "dotnet_pull_members_up", Pull("OrderCalculator.GetTotal", newBaseClass: "B", apply: true), "--read-only");
    }

    // Each file apart: what a pull changes is in files that name neither the member's type nor the base.
    private static readonly (string Name, string Text)[] Zoo =
    [
        ("Beast.cs", "namespace Zoo;\n\npublic class Beast { }\n\npublic abstract class Bird { public abstract string Call(); }\n"),
        ("Hound.cs", """
            namespace Zoo;

            public class Hound : Beast
            {
                protected int _first = Log.Next(1);
                protected int _second = Log.Next(2);
                protected int _plain = 3;

                public override string ToString() => "Woof";
                public string Bark() => "woof";
                public string Kind() => Tools.Describe(this);
                public static void Trace() { }
                public int Weight() => 3;
            #if NET48
                public void Old() { }
            #else
                public void Recent() { }
            #endif
            }
            """),
        ("Feline.cs", "namespace Zoo;\n\npublic class Feline : Beast { }\n"),
        ("Tiger.cs", "namespace Zoo;\n\npublic class Tiger : Feline\n{\n    public string Show() => $\"{this}\";\n    public string Run() => this.Bark();\n}\n"),
        ("Lynx.cs", "#if NET48\nusing static Zoo.Tools;\n\nnamespace Zoo;\n\npublic class Lynx : Feline { public void Go() => Trace(); }\n#endif\n"),
        ("Tools.cs", """
            namespace Zoo;

            public static class Tools
            {
                public static string Bark(this object o) => "extension";
                public static string Describe<T>(T value) => typeof(T).Name;
                public static void Trace() { }
            }

            public static class Log { public static int Next(int n) { System.Console.WriteLine(n); return n; } }
            """),
        ("Solid.cs", "namespace Zoo;\n\npublic interface IShape { }\n\npublic interface ISolid : IShape { }\n\npublic class Box : IShape { public int Area() => 1; }\n"),
        ("Ball.cs", "namespace Zoo;\n\npublic class Ball : ISolid { }\n"),
        ("Leaf.cs", """
            namespace Zoo;

            public class Leaf<TKey, TItem> where TItem : class
            {
                private TItem _value = default!;
                public TKey Key { get; set; }
                public TItem Get() => _value;
                public TItem Again() => Get();
            }
            """),
        ("Res.cs", "using System;\n\nnamespace Zoo;\n\npublic class Res : IDisposable { public void Dispose() { } }\n"),
        ("Notes.cs", "#nullable disable\nnamespace Zoo;\n\npublic class Notes { public string Find(string key) => key; }\n"),
    ];

    [Fact]
    public async Task AC133_AC135_what_changes_in_files_that_name_nothing_is_found_in_every_target_framework()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        foreach (var (name, text) in Zoo)
        {
            await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", name), text.Replace("\r", string.Empty, StringComparison.Ordinal), Ct);
        }

        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        const string pull = "dotnet_pull_members_up";
        const string extract = "dotnet_extract_interface";

        // No code names an override that starts to run, and only net48 has the Lynx.
        await RefusedAsync(harness, pull, Pull("Hound.ToString", "Beast"), "would run Zoo.Beast.ToString where it runs System.Object.ToString now");
        await RefusedAsync(harness, pull, Pull("Hound.Bark", "Beast"), "Zoo.Tools.Bark", "Tiger.cs");
        await RefusedAsync(harness, pull, Pull("Hound.Trace", "Beast"), "Zoo.Tools.Trace", "Lynx.cs");
        await RefusedAsync(harness, pull, Pull("Hound.Kind", "Beast"), "Zoo.Tools.Describe", "of Zoo.Hound");
        await RefusedAsync(harness, pull, Pull("Box.Area", "IShape"), "CS0535", "Ball");
        await RefusedAsync(harness, pull, Pull("Hound.Weight", "Beast", asAbstract: true), "CS0534", "Feline");

        // An #if decides whether the member exists.
        await RefusedAsync(harness, extract, Extract("Hound", "IHound", "Bark,Kind,Recent"), "Recent", "inside an #if");
        var hound = await DoneAsync(harness, extract, Extract("Hound", "IHound"), "left out, as an #if decides whether they exist: Recent");
        Assert.DoesNotContain("+    void Recent", hound, StringComparison.Ordinal);
        await RefusedAsync(harness, pull, Pull("Hound.Recent", "Beast"), "inside an #if");

        // The new type's name is one other files take from an import.
        await RefusedAsync(harness, extract, Extract("Notes", "IDisposable"), "would take the place of System.IDisposable", "Res.cs");

        await DoneAsync(harness, extract, Extract("Notes", "INotes"), "+#nullable disable\n+\n+namespace Zoo;", "+    string Find(string key);");
        await DoneAsync(harness, pull, Pull("Hound._first", "Beast"), "the initializers of _first now run with the base's");
        Assert.DoesNotContain("initializers", await DoneAsync(harness, pull, Pull("Hound._plain", "Beast")), StringComparison.Ordinal);

        // A generic base takes the type parameters its members use, here not the first.
        await DoneAsync(harness, pull, Pull("Leaf._value,Get", newBaseClass: "LeafBase", apply: true), "public class LeafBase<TItem> where TItem : class", "new since load: none");
    }

    [Fact]
    public async Task AC133_an_sdk_project_that_lists_its_files_gets_the_new_one_or_the_change_is_refused()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        var project = copy.PathOf("src", "Modern.Core", "Modern.Core.csproj");
        Directory.CreateDirectory(copy.PathOf("src", "Shared"));
        await File.WriteAllTextAsync(copy.PathOf("src", "Shared", "Linked.cs"), "namespace Shared;\n\npublic class Linked { public int One() => 1; }\n", Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Shared", "Named.cs"), "namespace Shared;\n\npublic class Named { public int One() => 1; }\n", Ct);
        var text = await File.ReadAllTextAsync(project, Ct);
        await File.WriteAllTextAsync(project, text.Replace("</Project>", "  <ItemGroup>\n    <Compile Include=\"..\\Shared\\Linked.cs\" />\n    <Compile Include=\"..\\Shared\\Named.cs\" Link=\"Named.cs\" />\n  </ItemGroup>\n</Project>", StringComparison.Ordinal), Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);

        await RefusedAsync(harness, "dotnet_extract_interface", Extract("Named", "INamed"), "Modern.Core compiles Named.cs through an item Farol cannot add a new file beside");
        await DoneAsync(harness, "dotnet_extract_interface", Extract("Linked", "ILinked", apply: true), "new since load: none");
        Assert.Contains("<Compile Include=\"..\\Shared\\ILinked.cs\" />", await File.ReadAllTextAsync(project, Ct), StringComparison.Ordinal);
    }

    private const string Unnamed = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;

        namespace Pack;

        public class Root { public string this[long i] => "long"; }

        public class Wolf : Root { }

        public class Husky : Wolf
        {
            public string this[int i] => "int";
            public IEnumerator<int> GetEnumerator() { yield return 1; }
            public void Deconstruct(out int a, out int b) { a = 1; b = 1; }
            public TaskAwaiter<int> GetAwaiter() => System.Threading.Tasks.Task.FromResult(1).GetAwaiter();
            public int Select(Func<int, int> map) => 1;
            public T Echo<T>(T x) => x;
            public int Twice() => Echo(2);
            public virtual string Speak() => "x";
        }

        public class Counter<T> : Wolf { public static int Hits; public static T Last; }

        public record Item(int Id);

        public record Priced(int Id) : Item(Id) { public int Age { get; set; } public int Price { get; set; } }

        public interface IStore<T> { }

        public class UserStore { public int Count() => 0; }
        """;

    private const string UnnamedUses = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;
        using System.Threading.Tasks;

        namespace Pack;

        public class Fox : Wolf { }

        public static class Extensions
        {
            public static IEnumerator<int> GetEnumerator(this Wolf w) { yield return 2; }
            public static void Deconstruct(this Wolf w, out int a, out int b) { a = 2; b = 2; }
            public static TaskAwaiter<int> GetAwaiter(this Wolf w) => Task.FromResult(2).GetAwaiter();
            public static int Select(this Wolf w, Func<int, int> map) => 2;
        }

        public static class Uses
        {
            public static async Task<int> All()
            {
                var fox = new Fox();
                foreach (var x in fox) { }
                var (a, b) = fox;
                var c = from x in fox select x;
                var d = fox[0].Length;
                return await fox + a + b + c + d + new Husky().Echo(1);
            }
        }
        """;

    [Fact]
    public async Task AC133_AC135_members_run_without_being_named_are_compared_and_ordinary_generics_move()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Pack.cs"), Unnamed, Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Uses.cs"), UnnamedUses, Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Api", "Poodle.cs"), "namespace Kennel;\n\npublic class Poodle : Pack.Wolf\n{\n    public int Curls => 4;\n}\n", Ct);
        var project = copy.PathOf("src", "Modern.Core", "Modern.Core.csproj");
        await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project, Ct)).Replace("</Project>", "  <ItemGroup><None Include=\"Pack.cs\" Pack=\"true\" PackagePath=\"content\" /></ItemGroup>\n</Project>", StringComparison.Ordinal), Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        await harness.CallAsync("dotnet_workspace", new() { ["action"] = "load" }, Ct);
        const string pull = "dotnet_pull_members_up";

        await RefusedAsync(harness, pull, Pull("Husky.GetEnumerator", "Wolf"), "Pack.Extensions.GetEnumerator", "Uses.cs");
        await RefusedAsync(harness, pull, Pull("Husky.Deconstruct", "Wolf"), "Pack.Extensions.Deconstruct", "Uses.cs");
        await RefusedAsync(harness, pull, Pull("Husky.GetAwaiter", "Wolf"), "Pack.Extensions.GetAwaiter", "Uses.cs");
        await RefusedAsync(harness, pull, Pull("Husky.Select", "Wolf"), "Pack.Extensions.Select", "Uses.cs");
        await RefusedAsync(harness, pull, Pull("Husky.this[]", "Wolf"), "Pack.Root.Item(System.Int64)", "Uses.cs");
        await RefusedAsync(harness, pull, Pull("Counter.Hits", "Wolf"), "is static in a generic type");
        await RefusedAsync(harness, pull, Pull("Husky.Speak", "Wolf", asAbstract: true), "is virtual", "Remove virtual");

        await DoneAsync(harness, pull, Pull("Husky.Echo,Twice", "Wolf"), "+    public T Echo<T>(T x) => x;");
        await DoneAsync(harness, pull, Pull("Priced.Price", "Item"), "Priced is a record");

        // Another arity is another type; an item of another kind does not compile the file.
        await DoneAsync(harness, "dotnet_extract_interface", Extract("UserStore", "IStore"), "+public interface IStore\n");

        // A base in another project, which compiles for two target frameworks, and in another namespace.
        var poodle = await DoneAsync(harness, pull, Pull("Poodle.Curls", "Wolf", apply: true), "+    public int Curls => 4;", "new since load: none");
        Assert.DoesNotContain("using Kennel", poodle, StringComparison.Ordinal);
    }
}
