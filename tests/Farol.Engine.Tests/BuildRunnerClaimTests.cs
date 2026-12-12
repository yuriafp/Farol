using Farol.Core;
using Farol.Core.Execution;
using Farol.Engine.Building;
using Farol.Engine.Toolchain;
using Farol.Engine.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Farol.Engine.Tests;

/// <summary>How a task's claim on a workspace meets other builds and tests of it.</summary>
public sealed class BuildRunnerClaimTests
{
    private const string Holder = "Task 0123 (dotnet_test)";

    private static BuildRunner NewRunner()
    {
        var processes = new LocalProcessRunner();
        return new BuildRunner(processes, new ToolchainProbe(processes), Options.Create(new FarolEngineOptions()), NullLogger<BuildRunner>.Instance);
    }

    private static WorkspaceTarget NewTarget() =>
        new(Path.Combine(Path.GetTempPath(), "farol-claims-" + Guid.NewGuid().ToString("N"), "Shop.sln"), WorkspaceTargetKind.Solution);

    [Fact]
    public void A_cancelled_task_that_still_holds_the_workspace_is_said_to_be_stopping()
    {
        var builds = NewRunner();
        var target = NewTarget();
        using var claim = builds.ClaimForTask(target, Holder);

        Assert.DoesNotContain("stopping", Assert.Throws<FarolException>(() => builds.ThrowIfClaimed(target)).Message, StringComparison.Ordinal);

        builds.MarkStopping(Holder);
        var refused = Assert.Throws<FarolException>(() => builds.ThrowIfClaimed(target));
        Assert.Equal(ErrorCodes.Conflict, refused.Code);
        Assert.Contains("still stopping", refused.Message, StringComparison.Ordinal);

        claim.Dispose();
        builds.ThrowIfClaimed(target);
    }

    [Fact]
    public async Task A_call_whose_turn_comes_after_a_task_claimed_the_workspace_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var builds = NewRunner();
        var target = NewTarget();
        using var first = await builds.AcquireAsync(target, null, ct);

        // Passes the claim check, then waits behind the first call.
        var second = builds.AcquireAsync(target, null, ct);
        Assert.False(second.IsCompleted);
        using var claim = builds.ClaimAtSwitch(target, Holder);
        Assert.NotNull(claim);

        first.Dispose();
        var refused = await Assert.ThrowsAsync<FarolException>(() => second);

        Assert.Equal(ErrorCodes.Conflict, refused.Code);
        Assert.Contains(Holder, refused.Message, StringComparison.Ordinal);
    }
}
