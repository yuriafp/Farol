using Farol.Engine.Legacy;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 006, AC-140: every entry of the catalog, against the reference assemblies of the frameworks it is for.</summary>
public sealed class ApiReplacementsTests
{
    private static string Installed(string version) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Reference Assemblies", "Microsoft", "Framework", ".NETFramework", version);

    [Theory]
    [InlineData("v4.6.2")]
    [InlineData("v4.8")]
    [InlineData("net10.0")]
    public void AC140_each_entry_keeps_the_type_family_and_its_factory_is_not_obsolete(string framework)
    {
        var modern = framework == "net10.0";
        var folder = modern ? Path.GetDirectoryName(typeof(object).Assembly.Location)! : Installed(framework);
        Assert.SkipUnless(Directory.Exists(folder), $"Needs the reference assemblies of .NET Framework {framework}.");
        string[] names = modern ? ["System.Private.CoreLib.dll", "System.Runtime.dll", "System.Security.Cryptography.dll"] : ["mscorlib.dll", "System.dll", "System.Core.dll"];
        var compilation = CSharpCompilation.Create("probe", references: names.Select(n => MetadataReference.CreateFromFile(Path.Combine(folder, n))));

        Assert.All(ApiReplacements.All, entry =>
        {
            var old = compilation.GetTypeByMetadataName(entry.OldType);
            var replacement = compilation.GetTypeByMetadataName(entry.NewType);
            Assert.NotNull(old);
            Assert.NotNull(replacement);
            Assert.True(compilation.HasImplicitConversion(old, replacement), $"{entry.Id} is not a {entry.NewName}");
            var create = replacement.GetMembers("Create").OfType<IMethodSymbol>().Single(m => m.IsStatic && m.Parameters.IsEmpty);
            Assert.Equal(replacement, create.ReturnType, SymbolEqualityComparer.Default);
            Assert.DoesNotContain(create.GetAttributes().Concat(replacement.GetAttributes()), a => a.AttributeClass?.Name == "ObsoleteAttribute");
            if (modern)
            {
                Assert.Equal(entry.Diagnostic, old.GetAttributes().Single(a => a.AttributeClass?.Name == "ObsoleteAttribute").NamedArguments.Single(a => a.Key == "DiagnosticId").Value.Value);
            }
        });
    }
}
