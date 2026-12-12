using Farol.Core;
using Farol.Engine.Building;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>The build configuration reaches MSBuild as a property (<c>-p:Configuration=…</c>): only a plain name gets there.</summary>
public sealed class BuildConfigurationTests
{
    [Theory]
    [InlineData("Debug", "Debug")]
    [InlineData(" Release ", "Release")]
    [InlineData("Release-x64_2.0", "Release-x64_2.0")]
    public void A_plain_name_is_kept(string given, string expected) =>
        Assert.Equal(expected, BuildRunner.CheckConfiguration(given));

    [Theory]
    [InlineData("Debug;CustomBeforeMicrosoftCommonTargets=/tmp/other.targets")]
    [InlineData("Debug Release")]
    [InlineData("")]
    [InlineData("Debug\"")]
    [InlineData("$(Configuration)")]
    public void Anything_else_is_refused(string given)
    {
        var error = Assert.Throws<FarolException>(() => BuildRunner.CheckConfiguration(given));
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
    }
}
