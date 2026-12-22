using Farol.Core;
using Farol.Engine.Conversion;
using Farol.Testing;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>Spec 006, AC-137: the project file kind=target writes, and the ones it refuses.</summary>
public sealed class ProjectRetargetTests
{
    private const string Converted = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <!-- kept -->
            <TargetFramework>net48</TargetFramework>
            <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
            <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="System.Configuration" />
            <Reference Include="Vendor">
              <HintPath>lib\Vendor.dll</HintPath>
            </Reference>
          </ItemGroup>
        </Project>

        """;

    private static ProjectConversion Retarget(string text, string targets, params string[] models)
    {
        using var directory = new TempDirectory();
        var file = directory.PathOf("Lib.csproj");
        File.WriteAllText(file, text);
        return ProjectRetarget.Retarget(file, ProjectRetarget.Parse(targets), models);
    }

    [Fact]
    public void AC137_what_only_dotnet_framework_has_is_conditioned_when_multi_targeting()
    {
        var text = Retarget(Converted, "net48; net10.0").NewText;

        Assert.Contains("<!-- kept -->\n    <TargetFrameworks>net48;net10.0</TargetFrameworks>", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        const string condition = "Condition=\"$([MSBuild]::GetTargetFrameworkIdentifier('$(TargetFramework)')) == '.NETFramework'\"";
        Assert.Contains($"<DisableImplicitFrameworkReferences {condition}>true</DisableImplicitFrameworkReferences>", text, StringComparison.Ordinal);
        Assert.Contains($"<Reference Include=\"System.Configuration\" {condition} />", text, StringComparison.Ordinal);
        Assert.Contains("<AppendTargetFrameworkToOutputPath Condition=\"'$(TargetFramework)' == 'net48'\">false</AppendTargetFrameworkToOutputPath>", text, StringComparison.Ordinal);
        Assert.Contains("<Reference Include=\"Vendor\">", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AC137_what_only_dotnet_framework_has_goes_when_leaving_it()
    {
        var conversion = Retarget(Converted, "net10.0-windows", "WinForms");

        Assert.Contains("    <TargetFramework>net10.0-windows</TargetFramework>\n    <UseWindowsForms>true</UseWindowsForms>\n    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>\n  </PropertyGroup>", conversion.NewText.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("System.Configuration", conversion.NewText, StringComparison.Ordinal);
        Assert.Contains(conversion.Notes, n => n.Contains("System.Configuration", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<Project><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>", "net10.0", "classic")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\" />", "net10.0", "does not set its target framework")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>$(Tfm)</TargetFramework></PropertyGroup></Project>", "net10.0", "cannot tell")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup Condition=\"'$(X)' == ''\"><TargetFramework>net48</TargetFramework></PropertyGroup></Project>", "net10.0", "cannot tell")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net10.0;net48</TargetFrameworks></PropertyGroup></Project>", "net48;net10.0", "already targets")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>", "netten", "not a target framework")]
    public void AC137_a_project_file_farol_cannot_retarget_is_refused(string text, string targets, string reason) =>
        Assert.Contains(reason, Assert.Throws<FarolException>(() => Retarget(text, targets)).Message, StringComparison.Ordinal);

    [Fact]
    public void AC137_a_target_newer_than_the_sdk_is_refused_naming_it()
    {
        var error = Assert.Throws<FarolException>(() => ProjectRetarget.DemandSdk(ProjectRetarget.Parse("net48;net11.0"), "10.0.401"));
        Assert.Contains("10.0.401", error.Message, StringComparison.Ordinal);
        ProjectRetarget.DemandSdk(ProjectRetarget.Parse("net48;net10.0;netstandard2.0"), "10.0.401");
    }

    [Theory]
    [InlineData("net10", "net10.0")]
    [InlineData("net48;net11", "net11.0")]
    public void AC137_a_name_nuget_reads_as_another_net_framework_is_refused(string targets, string meant)
    {
        var error = Assert.Throws<FarolException>(() => ProjectRetarget.Parse(targets));
        Assert.Contains($"Pass {meant}", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void AC137_projects_that_could_not_reference_it_any_more_are_named()
    {
        (string, string)[] dependents = [("App", "net8.0"), ("Tests", "net48"), ("Web", "net10.0"), ("Desktop", "net10.0-windows7.0")];
        Assert.Equal(["App (net8.0)", "Tests (net48)"], ProjectRetarget.LostDependents(dependents, ProjectRetarget.Parse("net10.0")));
        Assert.Equal(["App (net8.0)"], ProjectRetarget.LostDependents(dependents, ProjectRetarget.Parse("net48;net10.0")));
        Assert.Empty(ProjectRetarget.LostDependents(dependents, ProjectRetarget.Parse("netstandard2.0")));
    }

    [Theory]
    [InlineData("net48;net10.0", "<MyType Condition=\"$([MSBuild]::GetTargetFrameworkIdentifier('$(TargetFramework)')) == '.NETFramework'\">Windows</MyType>")]
    [InlineData("net10.0", null)]
    [InlineData("net10.0-windows", "<MyType>Windows</MyType>")]
    public void AC137_vb_my_for_windows_stays_where_its_assemblies_are(string targets, string? expected)
    {
        var text = Retarget("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net48</TargetFramework>\n    <MyType>Windows</MyType>\n  </PropertyGroup>\n</Project>\n", targets).NewText;
        if (expected is null)
        {
            Assert.DoesNotContain("MyType", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }
    }
}
