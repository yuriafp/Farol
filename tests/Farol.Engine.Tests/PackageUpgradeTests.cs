using Farol.Core;
using Farol.Engine.Packages;
using Farol.Testing;
using NuGet.Versioning;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 006, AC-139: where dotnet_upgrade_package writes the version.</summary>
public sealed class PackageUpgradeTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private string Write(string name, string text)
    {
        var path = _directory.PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static ProjectPackages Project(string file, PackageStyle style = PackageStyle.PackageReference, string? versions = null) =>
        new("App", file, style, ["net48"], [new InstalledPackage("Acme.Lib", new NuGetVersion("1.2.0"), true, null, [], [], false)], versions ?? file, false, null, []);

    private (IReadOnlyList<Engine.CodeActions.FileEdit> Files, IReadOnlyList<string> Notes, IReadOnlyList<(string Name, string File)> Properties) Upgrade(ProjectPackages project)
    {
        Write("new/Acme.Lib.nuspec", """
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>
              <id>Acme.Lib</id><version>2.0.0</version><authors>a</authors><description>d</description>
              <dependencies><group targetFramework=".NETFramework4.6.2"><dependency id="Acme.Base" version="3.0.0" /></group></dependencies>
            </metadata></package>
            """);
        var assembly = _directory.PathOf("new/lib/net462/Acme.Lib.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        File.Copy(typeof(NuGetVersion).Assembly.Location, assembly, overwrite: true);
        Write("new/build/net462/Acme.Lib.targets", "<Project />");
        Write("new/build/net6.0/Acme.Lib.targets", "<Project />"); // Several frameworks have it, as in MSTest.TestAdapter 3.
        Write("new/build/uap10.0/Acme.Lib.targets", "<Project />");
        Write("new/build/Acme.Lib.props", "<Project />"); // For any framework; a folder has one only for another.
        Write("new/build/net6.0/Acme.Lib.props", "<Project />");
        return PackageUpgrade.Compute([project], "acme.lib", new NuGetVersion("2.0.0"), _directory.PathOf("new"), _directory.PathOf("."), NuGetContext.Load(_directory.PathOf(".")));
    }

    [Theory]
    [InlineData("<PackageReference Include=\"Acme.Lib\" Version=\"1.2.0\" />", "<PackageReference Include=\"Acme.Lib\" Version=\"2.0.0\" />")]
    [InlineData("<PackageReference Version='1.2.0' Include='Acme.Lib'/>", "<PackageReference Version='2.0.0' Include='Acme.Lib'/>")]
    [InlineData("<PackageReference Include=\"Acme.Lib\">\r\n <Version>1.2.0</Version></PackageReference>", "<PackageReference Include=\"Acme.Lib\">\r\n <Version>2.0.0</Version></PackageReference>")]
    [InlineData("<PackageReference Include=\"Acme.Lib\" Version=\"[1.2.0]\" />", "<PackageReference Include=\"Acme.Lib\" Version=\"[2.0.0]\" />")]
    [InlineData("<PackageReference Include=\"Acme.Lib\"><Version Condition=\"'$(A)' != '' and 2 > 1\">1.2.0</Version></PackageReference>", "<PackageReference Include=\"Acme.Lib\"><Version Condition=\"'$(A)' != '' and 2 > 1\">2.0.0</Version></PackageReference>")]
    [InlineData("<PackageReference Include=\"Acme.Lib\" VersionOverride=\"1.2.0\" />", "<PackageReference Include=\"Acme.Lib\" VersionOverride=\"2.0.0\" />")]
    [InlineData("<PackageReference Include=\"Acme.Lib\" Version=\"1.*\" />", "<PackageReference Include=\"Acme.Lib\" Version=\"2.0.0\" />")]
    public void AC139_a_package_reference_changes_in_place(string item, string expected)
    {
        var text = $"<Project Sdk=\"Microsoft.NET.Sdk\">\r\n  <!-- Acme.Lib 1.2.0 -->\r\n  <ItemGroup>{item}</ItemGroup>\r\n</Project>\r\n";
        var (files, _, _) = Upgrade(Project(Write("src/App.csproj", text)));

        Assert.Equal(text.Replace(item, expected, StringComparison.Ordinal), Assert.Single(files).NewText);
    }

    [Fact]
    public void AC139_a_central_version_set_by_a_property_moves_the_property_and_says_who_shares_it()
    {
        var project = Write("src/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Acme.Lib\" /></ItemGroup></Project>");
        var props = Write("Directory.Packages.props", "<Project><PropertyGroup><AcmeVersion>1.2.0</AcmeVersion></PropertyGroup><ItemGroup><PackageVersion Include=\"Acme.Lib\" Version=\"$(AcmeVersion)\" /><PackageVersion Include=\"Acme.Extra\" Version=\"$(AcmeVersion)\" /></ItemGroup></Project>");

        var (files, notes, _) = Upgrade(Project(project, versions: props));

        var file = Assert.Single(files);
        Assert.Equal(props, file.FilePath);
        Assert.Contains("<AcmeVersion>2.0.0</AcmeVersion>", file.NewText, StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("$(AcmeVersion) also sets Acme.Extra", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<PackageReference Include=\"Acme.Lib\" />", "nor a file Farol can tell it imports")]
    [InlineData("<PackageReference Include=\"Acme.Lib\"><Version><!-- pinned -->1.2.0</Version></PackageReference>", "more than text in <Version>")]
    [InlineData("<PackageReference Include=\"Acme.Lib\"><Version><![CDATA[1.2.0]]></Version></PackageReference>", "more than text in <Version>")]
    [InlineData("<PackageReference Include=\"Acme.Lib;Acme.Extra\" Version=\"1.2.0\" />", "in one item with Acme.Extra")]
    [InlineData("<PackageReference Include=\"Acme.Lib\" Version=\"$(Elsewhere)\" />", "$(Elsewhere)")]
    [InlineData("<PackageReference Include=\"Acme.Lib\" Version=\"[$(V),)\" />", "as [$(V),)")]
    public void AC139_a_version_farol_cannot_change_alone_is_refused(string item, string reason)
    {
        var project = Project(Write("src/App.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{item}</ItemGroup></Project>"));
        Assert.Contains(reason, Assert.Throws<FarolException>(() => Upgrade(project)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AC139_packages_config_moves_the_paths_the_reference_and_the_redirects()
    {
        var identity = typeof(NuGetVersion).Assembly.GetName().Version!.ToString();
        var project = Write("App/App.csproj", """
            <Project>
              <Import Project="..\packages\Acme.Lib.1.2.0\build\net45\Acme.Lib.targets" Condition="Exists('..\packages\Acme.Lib.1.2.0\build\net45\Acme.Lib.targets')" />
              <Import Project="..\packages\Acme.Lib.1.2.0\build\net45\Acme.Lib.props" />
              <ItemGroup>
                <Reference Include="Acme.Lib, Version=1.0.0.0, Culture=neutral, PublicKeyToken=abc">
                  <HintPath>..\packages\Acme.Lib.1.2.0\lib\net45\Acme.Lib.dll</HintPath>
                </Reference>
                <Reference Include="Other"><HintPath>..\packages\My.Acme.Lib.1.2.0\lib\net45\Other.dll</HintPath></Reference>
                <Analyzer Include="..\packages\Acme.Lib.1.2.0\analyzers\Gone.dll" />
              </ItemGroup>
            </Project>
            """);
        var config = Write("App/packages.config", "<packages>\n  <package id=\"Acme.Base\" version=\"1.0.0\" targetFramework=\"net48\" />\n  <package id=\"Acme.Lib\" version=\"1.2.0\" targetFramework=\"net48\" />\n</packages>\n");
        Write("App/Web.config", "<configuration><connectionStrings><add name=\"Db\" connectionString=\"Password=hunter2\" /></connectionStrings><!-- hunter3 --><runtime><assemblyBinding xmlns=\"urn:schemas-microsoft-com:asm.v1\"><dependentAssembly><assemblyIdentity name=\"Acme.Lib\" /><bindingRedirect oldVersion=\"0.0.0.0-1.0.0.0\" newVersion=\"1.0.0.0\" /></dependentAssembly><dependentAssembly><assemblyIdentity name=\"Other\" /><bindingRedirect oldVersion=\"0.0.0.0-1.0.0.0\" newVersion=\"1.0.0.0\" /></dependentAssembly></assemblyBinding></runtime></configuration>");

        var (files, notes, _) = Upgrade(Project(project, PackageStyle.PackagesConfig, config));

        Assert.Equal(["App.csproj", "packages.config", "Web.config"], files.Select(f => Path.GetFileName(f.FilePath)).Order(StringComparer.OrdinalIgnoreCase));
        var text = files.Single(f => f.FilePath == project).NewText!;
        Assert.Contains(@"<Import Project=""..\packages\Acme.Lib.2.0.0\build\net462\Acme.Lib.targets"" Condition=""Exists('..\packages\Acme.Lib.2.0.0\build\net462\Acme.Lib.targets')""", text.Replace("acme.lib.2", "Acme.Lib.2", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains(@"<Import Project=""..\packages\Acme.Lib.2.0.0\build\Acme.Lib.props"" />", text.Replace("acme.lib.2", "Acme.Lib.2", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains($"Include=\"Acme.Lib, Version={identity}, Culture=neutral, PublicKeyToken=abc\"", text, StringComparison.Ordinal);
        Assert.Contains(@"<HintPath>..\packages\Acme.Lib.2.0.0\lib\net462\Acme.Lib.dll</HintPath>", text.Replace("acme.lib.2", "Acme.Lib.2", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains(@"..\packages\My.Acme.Lib.1.2.0\lib", text, StringComparison.Ordinal);
        Assert.Contains($"<assemblyIdentity name=\"Acme.Lib\" /><bindingRedirect oldVersion=\"0.0.0.0-{identity}\" newVersion=\"{identity}\" />", files.Single(f => f.FilePath.EndsWith("Web.config", StringComparison.Ordinal)).NewText, StringComparison.Ordinal);
        Assert.Contains("<assemblyIdentity name=\"Other\" /><bindingRedirect oldVersion=\"0.0.0.0-1.0.0.0\" newVersion=\"1.0.0.0\" />", files.Single(f => f.FilePath.EndsWith("Web.config", StringComparison.Ordinal)).NewText, StringComparison.Ordinal);
        var (shownOld, shownNew) = files.Single(f => f.FilePath.EndsWith("Web.config", StringComparison.Ordinal)).Shown!.Value;
        Assert.DoesNotContain("hunter", shownOld + shownNew, StringComparison.Ordinal);
        Assert.Contains($"newVersion=\"{identity}\"", shownNew, StringComparison.Ordinal);
        Assert.Contains("id=\"Acme.Base\" version=\"1.0.0\"", files.Single(f => f.FilePath == config).NewText, StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("has no analyzers/Gone.dll", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("needs Acme.Base", StringComparison.Ordinal) && n.Contains("has 1.0.0", StringComparison.Ordinal));
    }

    private static string CentralFile(string properties) => $"<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>{properties}</PropertyGroup><ItemGroup><PackageVersion Include=\"Acme.Lib\" Version=\"1.2.0\" /></ItemGroup></Project>";

    [Fact]
    public void AC139_only_the_files_the_project_reads_change()
    {
        Write("Directory.Packages.props", CentralFile(""));
        var near = Write("sub/Directory.Packages.props", "<Project><Import Project=\"$(MSBuildThisFileDirectory)eng/Versions.props\" /><ItemGroup><PackageVersion Include=\"Acme.Lib\" Version=\"$(acmeversion)\" /></ItemGroup></Project>");
        var versions = Write(Path.Combine("sub", "eng", "Versions.props"), "<Project><PropertyGroup><AcmeVersion>1.2.0</AcmeVersion></PropertyGroup></Project>");
        var project = Project(Write("sub/B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Acme.Lib\" /></ItemGroup></Project>"), versions: near);

        Assert.Equal(Path.GetFullPath(versions), Path.GetFullPath(Assert.Single(Upgrade(project).Files).FilePath));
    }

    [Fact]
    public void AC139_an_override_changes_and_the_central_version_stays()
    {
        Write("Directory.Packages.props", CentralFile(""));
        var file = Write("C/C.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Acme.Lib\" VersionOverride=\"1.2.0\" /></ItemGroup></Project>");
        Assert.Equal(file, Assert.Single(Upgrade(Project(file)).Files).FilePath);
    }

    [Fact]
    public void AC139_versions_pinned_by_target_framework_are_said_to_become_one()
    {
        var project = Project(Write("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup Condition=\"a\"><PackageReference Include=\"Acme.Lib\" Version=\"1.0.0\" /></ItemGroup><ItemGroup Condition=\"b\"><PackageReference Include=\"Acme.Lib\" Version=\"1.2.0\" /></ItemGroup></Project>"));
        Assert.Contains(Upgrade(project).Notes, n => n.Contains("in 2 places, to 1.0.0 and 1.2.0", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>", true)]
    [InlineData("", false)]
    public void AC139_a_transitive_package_pinned_centrally_can_be_changed(string property, bool pinned)
    {
        Write("Directory.Packages.props", CentralFile(property));
        var project = Project(Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"));
        Assert.Equal(pinned, PackageUpgrade.IsPinned(project, "acme.lib", _directory.PathOf(".")));
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public void AC139_a_path_with_an_entity_stays_valid(string line)
    {
        var project = Write("App/App.csproj", string.Join(line, "<Project>", "<!-- one -->", "<ItemGroup><Reference Include=\"Acme.Lib\"><HintPath>..\\R&amp;D\\Acme.Lib.1.2.0\\lib\\net45\\Acme.Lib.dll</HintPath></Reference></ItemGroup>", "</Project>"));
        var config = Write("App/packages.config", "<packages><package id=\"Acme.Lib\" version=\"1.2.0\" targetFramework=\"net48\" /></packages>");
        var text = Upgrade(Project(project, PackageStyle.PackagesConfig, config)).Files.Single(f => f.FilePath == project).NewText!;
        Assert.Contains("..\\R&amp;D\\Acme.Lib.2.0.0\\lib\\net462\\Acme.Lib.dll</HintPath>", text.Replace("acme.lib.2", "Acme.Lib.2", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void A_config_file_is_shown_without_cdata_or_what_follows_an_empty_binding()
    {
        const string text = "<c><runtime><assemblyBinding /></runtime><pwd><![CDATA[hunter2]]></pwd><add key=\"x\" value=\"hunter3\" /><assemblyBinding><a b=\"kept\" /></assemblyBinding></c>";
        var shown = Legacy.ShownText.OfConfig(text);
        Assert.DoesNotContain("hunter", shown, StringComparison.Ordinal);
        Assert.Contains("kept", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void AC139_an_import_that_may_not_be_followed_is_left_alone()
    {
        Write("App/old.props", "<Project><PropertyGroup><V>1.0.0</V></PropertyGroup></Project>");
        var shared = Write("Directory.Build.props", "<Project><PropertyGroup><V>1.2.0</V></PropertyGroup></Project>");
        var project = Project(Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"old.props\" Condition=\"'$(UseOld)' == 'true'\" /><ItemGroup><PackageReference Include=\"Acme.Lib\" Version=\"$(V)\" /></ItemGroup></Project>"));
        var change = Upgrade(project);
        Assert.Equal(Path.GetFullPath(shared), Path.GetFullPath(Assert.Single(change.Files).FilePath));
        Assert.Equal("V", Assert.Single(change.Properties).Name);
    }

    [Fact]
    public void AC139_a_property_with_several_values_says_that_they_become_one()
    {
        var project = Project(Write("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><V Condition=\"a\">1.0.0</V><V Condition=\"b\">1.2.0</V></PropertyGroup><ItemGroup><PackageReference Include=\"Acme.Lib\" Version=\"$(V)\" /></ItemGroup></Project>"));
        Assert.Contains(Upgrade(project).Notes, n => n.Contains("$(V) had the values 1.0.0 and 1.2.0", StringComparison.Ordinal));
    }
}
