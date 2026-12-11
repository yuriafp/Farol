using System.Text.Json.Nodes;
using Farol.Core.Execution;
using Farol.Engine.Toolchain;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>
/// AC-99: a client that speaks MCP 2026-07-28 over the real host's stdio, and declares the tasks extension on its
/// calls, gets build and test tasks, follows them by <c>tasks/get</c> and <c>notifications/tasks</c>, cancels one and
/// reads the results inline: on the legacy fixture where Visual Studio's MSBuild is (the Windows CI job), on the modern
/// one elsewhere (the Linux job).
/// </summary>
public sealed class ExtensionStdioEndToEndTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AC99_a_stdio_client_gets_follows_cancels_and_reads_build_and_test_tasks_of_the_extension()
    {
        var legacy = OperatingSystem.IsWindows()
            && (await new ToolchainProbe(new LocalProcessRunner()).ProbeAsync(TestPaths.LegacyDirectory, Ct)).PreferredVisualStudio is not null;
        using var copy = FixtureCopy.Create(legacy ? TestPaths.LegacyDirectory : TestPaths.ModernDirectory);
        if (!legacy)
        {
            await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        }

        await using var client = await RawMcpClient.StartProcessAsync(
            ["--root", copy.Root, "--autoload", "false", "--Farol:TaskAfterSeconds", "0.5"], Ct, modern: true);
        Assert.Equal("{}", client.Initialized["capabilities"]?["extensions"]?[RawMcpClient.TasksExtension]?.ToJsonString());
        client.DeclaresTasksOnCalls = false;
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct);
        client.DeclaresTasksOnCalls = true;

        // A build task, followed by notifications and tasks/get, its result read inline.
        var build = await CreateAsync(client, "dotnet_build");
        _ = client.RequestAsync("subscriptions/listen", new JsonObject { ["notifications"] = new JsonObject { ["taskIds"] = new JsonArray(build) } }, Ct);
        var built = await WaitForEndAsync(client, build);
        Assert.Equal("completed", (string?)built["status"]);
        Assert.True((bool?)built["result"]?["structuredContent"]?["succeeded"], built.ToJsonString());
        Assert.True(
            await Eventually.MatchesAsync(
                () => Task.FromResult(client.Notifications.Any(n => (string?)n["method"] == "notifications/tasks" && (string?)n["params"]?["taskId"] == build && (string?)n["params"]?["status"] == "completed")),
                found => found,
                Ct),
            "no notifications/tasks for the build's end");

        // A test task, cancelled while it builds the tests.
        var cancelled = await CreateAsync(client, "dotnet_test");
        Assert.Equal("complete", (string?)(await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = cancelled }, Ct))["resultType"]);
        Assert.Equal("cancelled", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = cancelled }, Ct))["status"]);

        // A test task run to its end: completed whether the tests pass or not, with the result inline. The cancelled
        // task reads "cancelled" at once but holds the workspace until its call has stopped (AC-91 gives it 5 s), and a
        // test asked for meanwhile is refused with conflict (AC-94): ask again until that call has let it go.
        var tested = await CreateWhenFreeAsync(client, "dotnet_test", cancelled);
        var ended = await WaitForEndAsync(client, tested);
        Assert.Equal("completed", (string?)ended["status"]);
        Assert.True((int?)ended["result"]?["structuredContent"]?["passed"] > 0, ended.ToJsonString());
        Assert.DoesNotContain(client.Notifications, n => (string?)n["method"] == "notifications/tasks/status");
    }

    private static async Task<string> CreateAsync(RawMcpClient client, string tool)
    {
        var created = await client.ResultAsync("tools/call", RawMcpClient.Call(tool), Ct);
        Assert.True((string?)created["resultType"] == "task", $"{tool} answered without a task: {created.ToJsonString()}");
        Assert.Equal("working", (string?)created["status"]);
        return (string)created["taskId"]!;
    }

    private static async Task<string> CreateWhenFreeAsync(RawMcpClient client, string tool, string holder)
    {
        var created = await Eventually.MatchesAsync(
            () => client.ResultAsync("tools/call", RawMcpClient.Call(tool), Ct),
            answer => !HeldBy(answer, holder),
            Ct);
        Assert.True((string?)created["resultType"] == "task", $"{tool} answered without a task: {created.ToJsonString()}");
        Assert.Equal("working", (string?)created["status"]);
        return (string)created["taskId"]!;
    }

    private static bool HeldBy(JsonObject answer, string holder) =>
        (bool?)answer["isError"] == true
        && answer["content"] is JsonArray content
        && content.Any(c => ((string?)c?["text"])?.Contains($"Task {holder} (", StringComparison.Ordinal) == true);

    private static async Task<JsonObject> WaitForEndAsync(RawMcpClient client, string id)
    {
        while (true)
        {
            var task = await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct);
            if ((string?)task["status"] != "working")
            {
                return task;
            }

            await Task.Delay(100, Ct);
        }
    }
}
