using System.IO.Compression;
using Farol.Core.Execution;
using Farol.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 006, AC-139: dotnet_upgrade_package against a folder feed with packages made here, so nothing is downloaded.</summary>
public sealed class UpgradePackageToolTests : IDisposable
{
    private const string Tool = "dotnet_upgrade_package";
    private readonly TempDirectory _directory = new();

    // The targeting pack's, as a real package is built against: the runtime's own names System.Private.CoreLib, which no project references.
    private static readonly Lazy<string> SystemRuntime = new(() =>
    {
        var packs = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "packs", "Microsoft.NETCore.App.Ref"));
        return Directory.GetFiles(packs, "System.Runtime.dll", SearchOption.AllDirectories).First(f => f.Contains($"{Path.DirectorySeparatorChar}net10.0{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _directory.Dispose();

    private void Write(string name, string text)
    {
        var path = _directory.PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
    }

    private void Pack(string version, string framework, string code, string id = "Acme.Lib")
    {
        var feed = Directory.CreateDirectory(_directory.PathOf("feed")).FullName;
        var compilation = CSharpCompilation.Create(id, [CSharpSyntaxTree.ParseText(code, cancellationToken: Ct)],
            [MetadataReference.CreateFromFile(SystemRuntime.Value)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var assembly = new MemoryStream();
        var emitted = compilation.Emit(assembly, cancellationToken: Ct);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        using var archive = ZipFile.Open(Path.Combine(feed, $"{id}.{version}.nupkg"), ZipArchiveMode.Create);
        using (var entry = new StreamWriter(archive.CreateEntry($"{id}.nuspec").Open()))
        {
            entry.Write($"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>
                  <id>{id}</id><version>{version}</version><authors>a</authors><description>d</description>
                  <dependencies><group targetFramework="{framework}" /></dependencies>
                </metadata></package>
                """);
        }

        using var library = archive.CreateEntry($"lib/{framework}/{id}.dll").Open();
        library.Write(assembly.ToArray());
    }

    private async Task<McpHarness> StartAsync(string installed = "1.0.0")
    {
        Pack("1.0.0", "net10.0", "namespace Acme { public static class Api { public static int Old() => 1; public static int Kept() => 1; public static int Typed() => 1; public const int Max = 10; } public class Root { } public class Client : Root { public void Send() { } } public class Made { public Made(int a) { } } public interface IJob { void Run(); } public class Opts { public int Size; public int this[int i] => i; public static Opts operator +(Opts a, Opts b) => a; } public abstract class Worker { public T Map<T>() where T : class => null; } public static class Ext { public static int First(this Opts o) => 1; } public enum Color { Red, Green } }");
        Pack("2.0.0", "net10.0", "namespace Acme { public static class Api { public static int Old(int x) => 1; [System.Obsolete(\"use Typed\")] public static int Kept() => 1; public static long Typed() => 1; public const int Max = 99; } public class Root { public void Send() { } } public class Client : Root { } public class Made { public Made(int a, int b) { } } public interface IJob { void Run(); void Stop(); } public sealed class Opts { public int Size { get; set; } public long this[int i] => i; public static Opts operator +(Opts a, object b) => a; } public abstract class Worker { public T Map<T>() where T : struct => default(T); public abstract void OnStart(); } public static class Ext { } public static class More { public static int First(this Opts o) => 1; } public enum Color { Green, Red } }");
        Pack("3.0.0", "net11.0", "namespace Acme { public static class Api { } }");
        Pack("4.0.0-beta", "net10.0", "namespace Acme { public static class Api { } }");
        Write("work/nuget.config", "<configuration><config><add key=\"globalPackagesFolder\" value=\"../cache\" /></config><packageSources><clear /><add key=\"local\" value=\"../feed\" /></packageSources></configuration>");
        Write("work/Directory.Build.props", "<Project />");
        Write("work/Directory.Packages.props", "<Project>\n  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>\n  <ItemGroup>\n    <!-- pinned -->\n    <PackageVersion Include=\"Acme.Lib\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n".Replace("1.0.0", installed, StringComparison.Ordinal));
        Write("work/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Acme.Lib\" /></ItemGroup></Project>");
        Write("work/App/Use.cs", "public static class Use\n{\n    public static int A() => Acme.Api.Old();\n    public static int B() => Acme.Api.Kept();\n    public static int C() => (int)Acme.Api.Typed();\n    public static int D() => Acme.Api.Max;\n    public static void E() => new Acme.Client().Send();\n    public static Acme.Color F() => Acme.Color.Red;\n    public static object G() => new Acme.Made(1);\n}\n");
        Write("work/App/Derived.cs", "using Acme;\npublic class Job : IJob { public void Run() { } }\npublic class Mine : Opts { }\npublic class Busy : Worker { public string M() => Map<string>(); }\npublic static class Reads\n{\n    public static int Size(Opts o) => o.Size;\n    public static long At(Opts o) => o[0];\n    public static Opts Add(Opts o) => o + o;\n    public static int First(Opts o) => o.First();\n}\n");
        Write("work/Work.slnx", "<Solution><Project Path=\"App/App.csproj\" /></Solution>");
        var restore = await new LocalProcessRunner().RunAsync(new ProcessSpec("dotnet", ["restore", _directory.PathOf("work/Work.slnx")], _directory.PathOf("work"), TimeSpan.FromMinutes(2)), Ct);
        Assert.True(restore.ExitCode == 0, restore.StandardOutput);
        return await McpHarness.StartAsync(_directory.PathOf("work"), Ct);
    }

    [Fact]
    public async Task AC139_the_newest_fitting_version_is_written_and_its_breaking_changes_are_listed()
    {
        await using var harness = await StartAsync();
        var props = _directory.PathOf("work/Directory.Packages.props");
        var original = await File.ReadAllTextAsync(props, Ct);

        var (failed, preview) = await harness.CallAsync(Tool, new() { ["package"] = "acme.lib" }, Ct);
        Assert.False(failed, preview);
        Has(preview, "preview of upgrade Acme.Lib to 2.0.0, from 1.0.0");
        Has(preview, "3.0.0 is newer, but does not support net10.0");
        Has(preview, "- removed: ");
        Has(preview, "Old(int x)");
        Has(preview, "App/Use.cs:3");
        Has(preview, "- now obsolete: ");
        Has(preview, "use Typed");
        Has(preview, "App/Use.cs:5");
        Has(preview, "99 (was 10)");
        Has(preview, "1 (was 0)");
        Has(preview, "Made(int a, int b)");
        Has(preview, "App/Use.cs:9");
        Has(preview, "new to implement: void IJob.Stop() · App/Derived.cs:2");
        Has(preview, "now sealed: Opts · App/Derived.cs:3");
        Has(preview, "new to implement: abstract void Worker.OnStart() · App/Derived.cs:4");
        Has(preview, "where T : struct");
        Has(preview, "now a property · App/Derived.cs:7");
        Has(preview, "long Opts.this[int i]");
        Has(preview, "App/Derived.cs:9");
        Has(preview, "moved: ");
        Assert.DoesNotContain("Send", preview, StringComparison.Ordinal);
        Has(preview, "+    <PackageVersion Include=\"Acme.Lib\" Version=\"2.0.0\" />");
        Assert.Equal(original, await File.ReadAllTextAsync(props, Ct));

        (failed, var text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib", ["version"] = "2.0.0", ["apply"] = true }, Ct);
        Assert.False(failed, text);
        Has(text, "applied upgrade Acme.Lib to 2.0.0");
        Has(text, "after reloading: 6 new error(s)");
        Has(text, "CS7036");
        Assert.Equal(original.Replace("\"1.0.0\"", "\"2.0.0\"", StringComparison.Ordinal), await File.ReadAllTextAsync(props, Ct));

        (_, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib" }, Ct);
        Has(text, "nothing to change");
        (_, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib", ["version"] = "1.0.0" }, Ct);
        Has(text, "a downgrade, from 2.0.0");
        (failed, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib", ["version"] = "9.9.9" }, Ct);
        Assert.True(failed);
        Has(text, "9.9.9 is neither in the local NuGet caches nor on the feeds");
        (failed, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Other" }, Ct);
        Assert.True(failed);
        Has(text, "No project uses Acme.Other");
    }

    [Fact]
    public async Task AC139_a_property_that_sets_another_projects_package_is_said()
    {
        await using (await StartAsync())
        {
        }

        Pack("1.0.0", "net10.0", "namespace Other { public class Thing { } }", "Acme.Other");
        File.Delete(_directory.PathOf("work/Directory.Packages.props"));
        Write("work/Directory.Build.props", "<Project><PropertyGroup><AcmeVersion>1.0.0</AcmeVersion></PropertyGroup></Project>");
        foreach (var (name, package) in new[] { ("App", "Acme.Lib"), ("Second", "Acme.Other") })
        {
            Write($"work/{name}/{name}.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"{package}\" Version=\"$(acmeversion)\" /></ItemGroup></Project>");
        }

        Write("work/Work.slnx", "<Solution><Project Path=\"App/App.csproj\" /><Project Path=\"Second/Second.csproj\" /></Solution>");
        var restore = await new LocalProcessRunner().RunAsync(new ProcessSpec("dotnet", ["restore", _directory.PathOf("work/Work.slnx")], _directory.PathOf("work"), TimeSpan.FromMinutes(2)), Ct);
        Assert.True(restore.ExitCode == 0, restore.StandardOutput);

        await using var harness = await McpHarness.StartAsync(_directory.PathOf("work"), Ct);
        var (failed, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib", ["version"] = "2.0.0" }, Ct);
        Assert.False(failed, text);
        Has(text, "in Second, $(acmeversion) also sets Acme.Other");
    }

    [Fact]
    public async Task AC139_a_newer_prerelease_is_not_downgraded_by_default()
    {
        await using var harness = await StartAsync("4.0.0-beta");
        var (failed, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib" }, Ct);
        Assert.False(failed, text);
        Has(text, "nothing to change");
        Has(text, "no stable version above 4.0.0-beta supports net10.0");
    }

    [Fact]
    public async Task AC139_offline_offers_local_versions_and_read_only_refuses_to_write()
    {
        await using (await StartAsync())
        {
        }

        await using var harness = await McpHarness.StartAsync(_directory.PathOf("work"), Ct, o =>
        {
            o.Offline = true;
            o.ReadOnly = true;
        });
        var (failed, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib", ["version"] = "2.0.0" }, Ct);
        Assert.True(failed);
        Has(text, "Versions there: 1.0.0.");
        (failed, text) = await harness.CallAsync(Tool, new() { ["package"] = "Acme.Lib", ["apply"] = true }, Ct);
        Assert.True(failed);
        Has(text, "read-only");
    }

    private static void Has(string text, string expected) => Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Missing: {expected}\n{text}");
}
