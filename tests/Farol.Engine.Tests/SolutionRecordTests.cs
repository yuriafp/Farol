using System.Reflection;
using System.Text.Json;
using Farol.Engine.CodeActions;
using Farol.Engine.Loading;
using Farol.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.VisualBasic;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 006, AC-123: what a cached load is built from is what MSBuild gave the compiler.</summary>
public sealed class SolutionRecordTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task AC123_the_modern_fixture_built_from_its_record_is_the_one_msbuild_loads() => SameAsync(TestPaths.ModernDirectory, "Modern.slnx", expected: 4);

    [Fact]
    public Task AC123_the_generators_fixture_built_from_its_record_is_the_one_msbuild_loads() => SameAsync(TestPaths.GeneratorsDirectory, "Generators.slnx", expected: 3);

    [Fact]
    public async Task AC123_the_legacy_fixture_built_from_its_record_is_the_one_msbuild_loads()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Classic .NET Framework projects need Windows.");
        await using var engine = EngineHarness.Create(TestPaths.LegacyDirectory);
        Assert.SkipWhen((await engine.Toolchain.ProbeAsync(TestPaths.LegacyDirectory, Ct)).PreferredVisualStudio is null, "Visual Studio or Build Tools MSBuild is not installed.");
        await SameAsync(TestPaths.LegacyDirectory, "Legacy.sln", expected: 6);
    }

    [Fact]
    public void AC123_every_compiler_option_survives_the_record()
    {
        var directory = Path.GetFullPath("project");
        var project = new ProjectRecord
        {
            Name = "P",
            AssemblyName = "P",
            Language = LanguageNames.CSharp,
            FilePath = Path.Combine(directory, "P.csproj"),
            Options = new OptionsRecord(),
            Parse = ParseRecord.Of(CSharpParseOptions.Default),
            Documents = [],
            AdditionalDocuments = [],
            AnalyzerConfigs = [],
            ProjectReferences = [],
            References = [],
            Analyzers = [],
        };

        var csharp = new CSharpCompilationOptions(
            OutputKind.WindowsApplication, reportSuppressedDiagnostics: true, "module", "Main", "Script", ["System", "System.Linq"], OptimizationLevel.Release, checkOverflow: true, allowUnsafe: true,
            "container", "key.snk", [1, 2, 3], delaySign: true, Platform.X86, ReportDiagnostic.Error, warningLevel: 7,
            [KeyValuePair.Create("CS0618", ReportDiagnostic.Suppress), KeyValuePair.Create("CA1000", ReportDiagnostic.Error)], concurrentBuild: false, deterministic: true,
            publicSign: true, metadataImportOptions: MetadataImportOptions.All, nullableContextOptions: NullableContextOptions.Warnings);
        AssertSame(csharp, OptionsRecord.Of(csharp), project, CSharpParseOptions.Default);

        var parse = new VisualBasicParseOptions(
            Microsoft.CodeAnalysis.VisualBasic.LanguageVersion.VisualBasic15, DocumentationMode.Diagnose, SourceCodeKind.Regular,
            [new("DEBUG", true), new("LEVEL", 3), new("RATE", 1.5d), new("NAME", "a,b"), new("NOTHING", null!), new("DAY", new DateTime(2026, 12, 22))]).WithFeatures([KeyValuePair.Create("strict", "true")]);
        var basic = new VisualBasicCompilationOptions(
            OutputKind.ConsoleApplication, "module", "Main", "Script", [GlobalImport.Parse("System"), GlobalImport.Parse("Texts = System.Text"), GlobalImport.Parse("<xmlns:x=\"urn:x\">")], "Root.Space",
            OptionStrict.Custom, optionInfer: false, optionExplicit: false, optionCompareText: true, parse, embedVbCoreRuntime: true, OptimizationLevel.Release, checkOverflow: false,
            "container", "key.snk", [4, 5], delaySign: false, Platform.X64, ReportDiagnostic.Warn, [KeyValuePair.Create("BC42024", ReportDiagnostic.Hidden)], concurrentBuild: false, deterministic: true,
            publicSign: true, reportSuppressedDiagnostics: true, metadataImportOptions: MetadataImportOptions.Internal);
        var parseRecord = RoundTrip(ParseRecord.Of(parse));
        Assert.Equal(parse, parseRecord.ToOptions(LanguageNames.VisualBasic));
        AssertSame(basic, OptionsRecord.Of(basic), project with { Language = LanguageNames.VisualBasic }, parse);

        var script = new CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp9, DocumentationMode.None, SourceCodeKind.Script, ["A", "B"]).WithFeatures([KeyValuePair.Create("x", "y")]);
        Assert.Equal(script, RoundTrip(ParseRecord.Of(script)).ToOptions(LanguageNames.CSharp));
    }

    private static void AssertSame(CompilationOptions original, OptionsRecord record, ProjectRecord project, ParseOptions parse)
    {
        // The options as MSBuildWorkspace completes them, which the record makes again.
        var directory = Path.GetDirectoryName(project.FilePath)!;
        var expected = original
            .WithXmlReferenceResolver(new XmlFileResolver(directory))
            .WithSourceReferenceResolver(new SourceFileResolver([], directory))
            .WithStrongNameProvider(new DesktopStrongNameProvider([directory], Path.GetTempPath()))
            .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default);
        var read = RoundTrip(record);
        Assert.True(record.Same(read));
        Assert.Equal(expected, read.ToOptions(project, parse));

        // An option Roslyn adds must join the record: each public property that can be set is compared by name.
        foreach (var property in expected.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0 && p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
        {
            Assert.Equal(property.GetValue(expected)?.ToString(), property.GetValue(read.ToOptions(project, parse))?.ToString());
        }
    }

    private static T RoundTrip<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    private static async Task SameAsync(string fixture, string solutionName, int expected)
    {
        using var copy = FixtureCopy.Create(fixture);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf(solutionName), Ct);
        using var workspace = MSBuildWorkspace.Create(RoslynHost.Services);
        var loaded = await workspace.OpenSolutionAsync(copy.PathOf(solutionName), cancellationToken: Ct);
        Assert.Equal(expected, loaded.ProjectIds.Count);

        var (record, problem) = await SolutionRecord.FromAsync(loaded, Ct);
        Assert.Null(problem);
        var read = RoundTrip(record!);
        using var adhoc = new AdhocWorkspace(RoslynHost.Services);
        var built = read.AddTo(adhoc, loaded.FilePath);

        var (again, _) = await SolutionRecord.FromAsync(built, Ct);
        Assert.Empty(record!.DifferencesFrom(read));
        Assert.Empty(record.DifferencesFrom(again!));

        // A file the projects gained is a difference, named.
        var first = built.Projects.First();
        var more = first.AddDocument("New.cs", "class New { }", filePath: Path.Combine(copy.Root, "New.cs")).Project.Solution;
        var (changed, _) = await SolutionRecord.FromAsync(more, Ct);
        var difference = Assert.Single(record.DifferencesFrom(changed!));
        Assert.Contains("1 source file(s) added and 0 removed (e.g. New.cs)", difference, StringComparison.Ordinal);

        (loaded, _) = await MSBuildWorkspaceLoader.PrepareAsync(loaded, copy.Root, Ct);
        (built, _) = await MSBuildWorkspaceLoader.PrepareAsync(built, copy.Root, Ct);
        foreach (var (original, rebuilt) in loaded.Projects.Zip(built.Projects))
        {
            Assert.Equal(original.Name, rebuilt.Name);
            Assert.Equal(original.ParseOptions, rebuilt.ParseOptions);
            Assert.Equal(Values(original.CompilationOptions!), Values(rebuilt.CompilationOptions!));
            Assert.Equal(original.Documents.Select(d => (d.Name, d.FilePath, string.Join('/', d.Folders))), rebuilt.Documents.Select(d => (d.Name, d.FilePath, string.Join('/', d.Folders))));
            Assert.Equal(await CompiledAsync(original), await CompiledAsync(rebuilt));
        }
    }

    // Without what the workspace adds by itself, and the resolver of #r, which only scripts have.
    private static CompilationOptions Comparable(CompilationOptions options) =>
        options.WithSyntaxTreeOptionsProvider(null).WithStrongNameProvider(null).WithMetadataReferenceResolver(null);

    // Each option by name, Roslyn's internal ones too, so a failure says which differs. DebugPlusMode
    // (/debug+) only changes the code a compiler writes, and Farol writes none.
    private static IEnumerable<string> Values(CompilationOptions options) =>
        Comparable(options).GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(p => p.GetIndexParameters().Length == 0 && p.CanRead && p.Name is not ("DebugPlusMode" or "Features"))
            .Select(p => (p.Name, Value: p.GetValue(Comparable(options))))
            .Where(p => p.Value is null or string || p.Value.GetType().IsValueType && p.Value is not System.Collections.IEnumerable || p.Value is XmlReferenceResolver or SourceReferenceResolver)
            .Select(p => $"{p.Name}={(p.Value is XmlFileResolver x ? x.BaseDirectory : p.Value is SourceFileResolver f ? $"{f.BaseDirectory} {string.Join(',', f.SearchPaths)} {string.Join(',', f.PathMap)}" : p.Value)}");

    private static async Task<List<string>> CompiledAsync(Project project)
    {
        var compilation = (await project.GetCompilationAsync(Ct))!;
        return [.. compilation.GetDiagnostics(Ct).Select(d => d.ToString()).Order(StringComparer.Ordinal), .. compilation.SyntaxTrees.Select(t => t.FilePath)];
    }
}
