using Farol.Core.Execution;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 006, slice 3: a source generator's output that uses the refactored code is the generator's to write again.</summary>
public sealed class GeneratedReferencesTests
{
    // Calls Greeter.Greet from generated code, by whatever names the compilation has, as DNN's DnnDeprecated generator does.
    private const string Generator = """
        using System.Linq;
        using Microsoft.CodeAnalysis;

        namespace Greeting.Generator;

        [Generator]
        public sealed class GreetingGenerator : IIncrementalGenerator
        {
            public void Initialize(IncrementalGeneratorInitializationContext context)
            {
                context.RegisterPostInitializationOutput(output => output.AddSource("Generated.g.cs", $"namespace Greeting;\n\npublic static class Generated\n{{\n    public const string Text = \"{Words.Words.Hello()}\";\n}}\n"));
                context.RegisterSourceOutput(context.CompilationProvider, (output, compilation) =>
                {
                    var method = compilation.GetSymbolsWithName(n => n is "Greet" or "Welcome", SymbolFilter.Member).OfType<IMethodSymbol>().First();
                    var arguments = string.Join(", ", method.Parameters.Select(p => p.Type.SpecialType == SpecialType.System_String ? "\"x\"" : "default"));
                    output.AddSource("Calls.g.cs", $"public static class Calls\n{{\n    public static string Call() => global::{method.ContainingType.ToDisplayString()}.{method.Name}({arguments});\n}}\n");
                });
            }
        }
        """;

    // Without the shared compiler server in each build: it can keep a generator of this name from another, deleted copy.
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rename_change_signature_and_move_type_leave_generated_uses_to_the_generator()
    {
        using var copy = FixtureCopy.Create(TestPaths.GeneratorsDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Greeting.Generator", "GreetingGenerator.cs"), Generator, Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Greeting.App", "Use.cs"), "namespace Greeting;\n\npublic static class Use\n{\n    public static string It() => Greeter.Greet(\"it\");\n}\n", Ct);
        var build = await new LocalProcessRunner().RunAsync(
            new ProcessSpec("dotnet", ["build", copy.PathOf("Generators.slnx"), "-nodeReuse:false", "-p:UseSharedCompilation=false", "-v:q", "-nologo"], copy.Root, TimeSpan.FromMinutes(5)), Ct);
        Assert.True(build.ExitCode == 0, build.StandardOutput);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);
        var references = await harness.CallAsync("dotnet_find_references", new() { ["symbol"] = "Greeter.Greet" }, Ct);
        Assert.Contains("Calls.g.cs", references.Text, StringComparison.Ordinal);

        foreach (var (tool, arguments) in new (string, Dictionary<string, object?>)[]
        {
            ("dotnet_rename", new() { ["symbol"] = "Greeter", ["newName"] = "Host" }),
            ("dotnet_rename", new() { ["symbol"] = "Host.Greet", ["newName"] = "Welcome" }),
            ("dotnet_change_signature", new() { ["symbol"] = "Host.Welcome", ["parameters"] = new object[] { new { name = "name" }, new { name = "times", type = "int", value = "1" } } }),
            ("dotnet_move_type", new() { ["symbol"] = "Host", ["toNamespace"] = "Greeting.People" }),
        })
        {
            var applied = await harness.CallAsync(tool, new(arguments) { ["apply"] = true }, Ct);
            Assert.False(applied.IsError, $"{tool}: {applied.Text}");
            Assert.Contains("code a source generator writes (Calls.g.cs)", applied.Text, StringComparison.Ordinal);
            var check = await harness.CallAsync("dotnet_check", new() { ["scope"] = "solution" }, Ct);
            Assert.True(check.Text.Contains("new since load: none", StringComparison.Ordinal), $"{tool}: {check.Text}");
        }

        var call = await harness.CallAsync("dotnet_symbol", new() { ["symbol"] = "Calls.Call", ["include"] = "source" }, Ct);
        Assert.Contains("global::Greeting.People.Host.Welcome(\"x\", default)", call.Text, StringComparison.Ordinal);
    }

    // Writes Shop.Open whatever the method is called, and Bell's method by the name it has.
    private const string Stubborn = """
        using System.Linq;
        using Microsoft.CodeAnalysis;

        namespace Greeting.Generator;

        [Generator]
        public sealed class GreetingGenerator : IIncrementalGenerator
        {
            public void Initialize(IncrementalGeneratorInitializationContext context)
            {
                context.RegisterPostInitializationOutput(output => output.AddSource("Generated.g.cs", $"namespace Greeting;\n\npublic static class Generated\n{{\n    public const string Text = \"{Words.Words.Hello()}\";\n}}\n"));
                context.RegisterSourceOutput(context.CompilationProvider, (output, compilation) =>
                {
                    if (compilation.GetTypeByMetadataName("Shops.Bell") is { } bell)
                    {
                        var ring = bell.GetMembers().OfType<IMethodSymbol>().First(m => m.MethodKind == MethodKind.Ordinary).Name;
                        output.AddSource("Fixed.g.cs", "public static class Fixed\n{\n    public static int It() => Shops.Shop.Open();\n}\n");
                        output.AddSource("Follows.g.cs", $"public static class Follows\n{{\n    public static int {ring}It() => Shops.Bell.{ring}();\n}}\n");
                    }
                });
            }
        }
        """;

    [Fact]
    public async Task The_check_runs_the_generators_again_and_what_only_they_declare_is_refused()
    {
        using var copy = FixtureCopy.Create(TestPaths.GeneratorsDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Greeting.Generator", "GreetingGenerator.cs"), Stubborn, Ct);
        Directory.CreateDirectory(copy.PathOf("src", "Shops"));
        await File.WriteAllTextAsync(copy.PathOf("src", "Shops", "Shops.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n", Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Shops", "Shop.cs"), "namespace Shops;\n\npublic static class Shop\n{\n    public static int Open() => 1 + 2;\n}\n", Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Shops", "Bell.cs"), "namespace Shops;\n\npublic static class Bell\n{\n    public static int Ring() => 1;\n}\n", Ct);
        var app = copy.PathOf("src", "Greeting.App", "Greeting.App.csproj");
        await File.WriteAllTextAsync(app, (await File.ReadAllTextAsync(app, Ct)).Replace("</Project>", "  <ItemGroup>\n    <ProjectReference Include=\"..\\Shops\\Shops.csproj\" />\n  </ItemGroup>\n\n</Project>", StringComparison.Ordinal), Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Greeting.App", "Follower.cs"), "namespace Greeting;\n\npublic static class Follower\n{\n    public static int It() => Follows.RingIt();\n}\n", Ct);
        var solution = copy.PathOf("Generators.slnx");
        await File.WriteAllTextAsync(solution, (await File.ReadAllTextAsync(solution, Ct)).Replace("</Solution>", "  <Project Path=\"src/Shops/Shops.csproj\" />\n</Solution>", StringComparison.Ordinal), Ct);
        var build = await new LocalProcessRunner().RunAsync(
            new ProcessSpec("dotnet", ["build", solution, "-nodeReuse:false", "-p:UseSharedCompilation=false", "-v:q", "-nologo"], copy.Root, TimeSpan.FromMinutes(5)), Ct);
        Assert.True(build.ExitCode == 0, build.StandardOutput);
        await using var harness = await McpHarness.StartAsync(copy.Root, Ct);

        foreach (var (tool, arguments, reason) in new (string, Dictionary<string, object?>, string)[]
        {
            ("dotnet_rename", new() { ["symbol"] = "Fixed.It", ["newName"] = "That" }, "is declared only in code a source generator writes (Fixed.g.cs)"),
            ("dotnet_change_signature", new() { ["symbol"] = "Fixed.It", ["parameters"] = new object[] { new { name = "n", type = "int", value = "1" } } }, "is declared only in code a source generator writes (Fixed.g.cs)"),
            ("dotnet_move_type", new() { ["symbol"] = "Fixed", ["toNamespace"] = "Elsewhere" }, "is declared only in code a source generator writes (Fixed.g.cs)"),
            ("dotnet_inline_method", new() { ["symbol"] = "Shop.Open" }, "in code a source generator writes, so it cannot be removed"),
        })
        {
            var refused = await harness.CallAsync(tool, arguments, Ct);
            Assert.True(refused.IsError, $"{tool}: {refused.Text}");
            Assert.Contains(reason, refused.Text, StringComparison.Ordinal);
        }

        var introduced = await harness.CallAsync("dotnet_introduce", new() { ["kind"] = "parameter", ["path"] = "src/Shops/Shop.cs", ["text"] = "1 + 2", ["name"] = "count" }, Ct);
        Assert.False(introduced.IsError, introduced.Text);
        Assert.Contains("code a source generator writes (Fixed.g.cs)", introduced.Text, StringComparison.Ordinal);

        // The generator follows the new name: the load's output, which has the old one, is not what is checked.
        var followed = await harness.CallAsync("dotnet_rename", new() { ["symbol"] = "Bell.Ring", ["newName"] = "Chime", ["apply"] = true }, Ct);
        Assert.False(followed.IsError, followed.Text);
        Assert.DoesNotContain("Follows.g.cs:", followed.Text, StringComparison.Ordinal);

        // What it writes is named after the method: the file that uses that is checked too, though it names nothing edited.
        Assert.Contains("Follower.cs:5", followed.Text, StringComparison.Ordinal);
        Assert.Contains("CS0117", followed.Text, StringComparison.Ordinal);
        await File.WriteAllTextAsync(copy.PathOf("src", "Greeting.App", "Follower.cs"), "namespace Greeting;\n\npublic static class Follower\n{\n    public static int It() => Follows.ChimeIt();\n}\n", Ct);
        var whole = await Eventually.MatchesAsync(
            async () => (await harness.CallAsync("dotnet_check", new() { ["scope"] = "project", ["project"] = "Greeting.App" }, Ct)).Text,
            text => text.Contains("new since load: none", StringComparison.Ordinal),
            Ct);
        Assert.Contains("new since load: none", whole, StringComparison.Ordinal);

        // This one keeps the old name: the check after applying says so, though no file uses it.
        var broken = await harness.CallAsync("dotnet_rename", new() { ["symbol"] = "Shop.Open", ["newName"] = "Unlock", ["apply"] = true }, Ct);
        Assert.False(broken.IsError, broken.Text);
        Assert.Contains("CS0117", broken.Text, StringComparison.Ordinal);
        Assert.Contains("Fixed.g.cs", broken.Text, StringComparison.Ordinal);
    }
}
