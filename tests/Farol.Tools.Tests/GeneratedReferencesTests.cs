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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rename_change_signature_and_move_type_leave_generated_uses_to_the_generator()
    {
        using var copy = FixtureCopy.Create(TestPaths.GeneratorsDirectory);
        await File.WriteAllTextAsync(copy.PathOf("src", "Greeting.Generator", "GreetingGenerator.cs"), Generator, Ct);
        await File.WriteAllTextAsync(copy.PathOf("src", "Greeting.App", "Use.cs"), "namespace Greeting;\n\npublic static class Use\n{\n    public static string It() => Greeter.Greet(\"it\");\n}\n", Ct);
        var build = await new LocalProcessRunner().RunAsync(
            new ProcessSpec("dotnet", ["build", copy.PathOf("Generators.slnx"), "-nodeReuse:false", "-v:q", "-nologo"], copy.Root, TimeSpan.FromMinutes(5)), Ct);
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
}
