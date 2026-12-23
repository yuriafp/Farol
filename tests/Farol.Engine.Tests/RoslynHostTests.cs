using Farol.Core;
using Farol.Engine.CodeActions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>
/// Spec 006, Edge Cases, "Roslyn's internal options services": the first tests to fail when a Roslyn upgrade changes the
/// internals dotnet_extract_interface and dotnet_pull_members_up need. HierarchyToolsTests then says what broke in use.
/// </summary>
public sealed class RoslynHostTests
{
    [Fact]
    public void Roslyns_options_services_are_found_and_Farols_answers_are_in_the_host()
    {
        Assert.Null(RoslynHost.Problem);

        using var workspace = new AdhocWorkspace(RoslynHost.Services);
        Assert.Contains(LanguageNames.CSharp, workspace.Services.SupportedLanguages);
        Assert.Contains(LanguageNames.VisualBasic, workspace.Services.SupportedLanguages);
    }

    /// <summary>Slice 9: Roslyn's SQLite cache threw "database table is locked" out of dotnet_symbol, under load.</summary>
    [Fact]
    public void Roslyn_gets_no_place_for_a_cache_on_disk()
    {
        using var workspace = new AdhocWorkspace(RoslynHost.Services);
        var type = RoslynHost.TypeOf(typeof(Workspace), "Microsoft.CodeAnalysis.Host.IPersistentStorageConfiguration");
        var service = typeof(HostWorkspaceServices).GetMethod(nameof(HostWorkspaceServices.GetService))!.MakeGenericMethod(type).Invoke(workspace.Services, null);

        Assert.NotNull(service);
        Assert.Null(type.GetMethod("TryGetStorageLocation")!.Invoke(service, [null]));
        Assert.Equal(false, type.GetProperty("ThrowOnFailure")!.GetValue(service));
    }

    [Fact]
    public async Task Roslyns_options_services_that_changed_answer_unexpected_and_name_what_is_missing()
    {
        var gone = await Assert.ThrowsAsync<FarolException>(() => RoslynHost.AnsweringAsync(
            (_, _) => null,
            () => Task.FromResult(RoslynHost.TypeOf(typeof(Workspace), "Microsoft.CodeAnalysis.Gone"))));
        Assert.Equal(ErrorCodes.Unexpected, gone.Code);
        Assert.Contains("Microsoft.CodeAnalysis.Gone", gone.Message, StringComparison.Ordinal);

        var changed = await Assert.ThrowsAsync<FarolException>(() => RoslynHost.AnsweringAsync(
            (_, _) => null,
            () => Task.FromResult(RoslynHost.New(typeof(Version), "1", "2", "3", "4", "5"))));
        Assert.Equal(ErrorCodes.Unexpected, changed.Code);
        Assert.Contains("Version has no constructor of 5 parameters", changed.Message, StringComparison.Ordinal);
    }
}
