using Farol.Core;
using Farol.Engine.CodeActions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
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

    /// <summary>
    /// Slice 9: outside Windows, Roslyn's caches of two solutions share one in-memory database, whose locks threw
    /// "database table is locked" out of dotnet_symbol.
    /// </summary>
    [Fact]
    public void Outside_Windows_only_one_solution_of_the_process_gets_Roslyns_cache_on_disk()
    {
        Assert.Null(RoslynHost.StorageProblem);

        string?[] roslyn = [LocationOf("one", MefHostServices.DefaultHost), LocationOf("two", MefHostServices.DefaultHost)];
        var claim = new RoslynHost.FirstClaim(); // The process's own may be another test's.
        string?[] farol = [LocationOf("one", RoslynHost.Services, claim), LocationOf("two", RoslynHost.Services, claim), LocationOf("one", RoslynHost.Services, claim)];

        Assert.All(roslyn, Assert.NotNull);
        Assert.Equal([roslyn[0], OperatingSystem.IsWindows() ? roslyn[1] : null, roslyn[0]], farol);
    }

    [Fact]
    public void The_first_solution_that_asks_for_a_cache_keeps_it()
    {
        var claim = new RoslynHost.FirstClaim();

        Assert.False(claim.Take(null));
        Assert.True(claim.Take("/src/A.sln"));
        Assert.False(claim.Take("/src/B.sln"));
        Assert.True(claim.Take(string.Concat("/src/", "A.sln")));
    }

    /// <summary>Where Roslyn would keep the cache of a solution with that name; it creates nothing.</summary>
    private static string? LocationOf(string name, HostServices services, RoslynHost.FirstClaim? claim = null)
    {
        using var workspace = new AdhocWorkspace(services);
        var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), Path.Combine(Path.GetTempPath(), "farol-storage", $"{name}.sln")));
        var key = RoslynHost.TypeOf(typeof(Workspace), "Microsoft.CodeAnalysis.Storage.SolutionKey").GetMethod("ToSolutionKey", [typeof(Solution)])!.Invoke(null, [solution]);
        var type = RoslynHost.TypeOf(typeof(Workspace), "Microsoft.CodeAnalysis.Host.IPersistentStorageConfiguration");
        var configuration = typeof(HostWorkspaceServices).GetMethod(nameof(HostWorkspaceServices.GetService))!.MakeGenericMethod(type).Invoke(workspace.Services, null);
        if (claim is not null && configuration is RoslynHost.OneSolutionStorageProxy proxy)
        {
            proxy.Claim = claim;
        }

        return (string?)type.GetMethod("TryGetStorageLocation")!.Invoke(configuration, [key]);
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
