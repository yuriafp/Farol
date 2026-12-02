using System.Text.Json.Nodes;
using Farol.Core.Execution;
using Farol.Engine.Toolchain;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>
/// AC-81: a client speaking JSON-RPC over the real host's stdio creates, follows, cancels and fetches build and test
/// tasks: on the legacy fixture where Visual Studio's MSBuild is (the Windows CI job), on the modern one elsewhere (the
/// Linux job).
/// </summary>
public sealed class TaskStdioEndToEndTests
{
    private static readonly string[] Ended = ["completed", "failed"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AC81_a_stdio_client_creates_follows_cancels_and_fetches_build_and_test_tasks()
    {
        var legacy = OperatingSystem.IsWindows()
            && (await new ToolchainProbe(new LocalProcessRunner()).ProbeAsync(TestPaths.LegacyDirectory, Ct)).PreferredVisualStudio is not null;
        using var copy = FixtureCopy.Create(legacy ? TestPaths.LegacyDirectory : TestPaths.ModernDirectory);
        if (!legacy)
        {
            await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        }

        await using var client = await RawMcpClient.StartProcessAsync(["--root", copy.Root, "--autoload", "false"], Ct);
        Assert.NotNull(client.Initialized["capabilities"]?["tasks"]);
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct);

        // A build task, followed to its end and fetched.
        var build = await CreateAsync(client, "dotnet_build");
        Assert.Equal("completed", (string?)(await client.WaitForEndAsync(build, Ct))["status"]);
        var built = await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = build }, Ct);
        Assert.True((bool?)built["structuredContent"]?["succeeded"], built.ToJsonString());

        // A test task, cancelled while it builds the tests.
        var cancelled = await CreateAsync(client, "dotnet_test");
        Assert.Equal("cancelled", (string?)(await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = cancelled }, Ct))["status"]);
        Assert.NotEmpty((JsonArray)(await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = cancelled }, Ct))["content"]!);

        // A test task run to its end: completed when the tests pass, failed (with the same result) when one fails.
        var tested = await CreateAsync(client, "dotnet_test");
        var ended = await client.WaitForEndAsync(tested, Ct);
        var results = await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = tested }, Ct);
        Assert.Contains((string?)ended["status"], Ended);
        Assert.True((int?)results["structuredContent"]?["passed"] > 0, results.ToJsonString());
        Assert.Equal(tested, (string?)results["_meta"]?["io.modelcontextprotocol/related-task"]?["taskId"]);

        var listed = ((JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!).Select(t => (string?)t!["taskId"]);
        Assert.Equal([tested, cancelled, build], listed);
        Assert.Contains(client.Notifications, n => (string?)n["method"] == "notifications/tasks/status" && (string?)n["params"]?["taskId"] == build);
    }

    private static async Task<string> CreateAsync(RawMcpClient client, string tool)
    {
        var created = await client.ResultAsync("tools/call", RawMcpClient.Call(tool, task: []), Ct);
        Assert.Equal("working", (string?)created["task"]?["status"]);
        return (string)created["task"]!["taskId"]!;
    }
}
