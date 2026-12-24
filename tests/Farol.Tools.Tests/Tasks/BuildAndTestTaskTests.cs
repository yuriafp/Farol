using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Farol.Core.Execution;
using Farol.Engine.Toolchain;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>Spec 003, slice 2: build and test as tasks (AC-73 – AC-75, AC-79).</summary>
public sealed class BuildAndTestTaskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AC73_a_legacy_build_task_reports_progress_and_completes_with_the_build_result()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        Assert.SkipUnless(
            OperatingSystem.IsWindows() && (await new ToolchainProbe(new LocalProcessRunner()).ProbeAsync(copy.Root, Ct)).PreferredVisualStudio is not null,
            "Needs Windows with Visual Studio or Build Tools.");
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct);
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct);

        await BuildsAsTaskAsync(client, "build: succeeded");
    }

    [Fact]
    public async Task A_modern_build_task_reports_progress_and_completes_with_the_build_result()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct);
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct);

        await BuildsAsTaskAsync(client, "build: succeeded");
    }

    [Fact]
    public async Task AC74_cancelling_a_test_task_kills_the_test_process_within_5_seconds()
    {
        using var copy = await SlowTestCopyAsync();
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct);
        var (id, testHost) = await StartSlowTestAsync(client, copy);

        var cancelled = await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);
        var clock = Stopwatch.StartNew();

        Assert.Equal("cancelled", (string?)cancelled["status"]);
        Assert.True(testHost.WaitForExit(TimeSpan.FromSeconds(5)), "the test host still runs 5 s after tasks/cancel");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        var result = await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = id }, Ct);
        Assert.NotEmpty((JsonArray)result["content"]!);
        Assert.Equal("cancelled", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct))["status"]);
    }

    [Fact]
    public async Task AC75_a_build_or_test_while_a_task_tests_the_workspace_is_refused_with_conflict_naming_it()
    {
        using var copy = await SlowTestCopyAsync();
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct);
        var (id, testHost) = await StartSlowTestAsync(client, copy);

        try
        {
            var buildTask = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build", task: []), Ct);
            var testTask = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_test", task: []), Ct);
            var build = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build"), Ct);
            var test = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_test"), Ct);

            Assert.All(new[] { buildTask, testTask, build, test }, refusal =>
            {
                Assert.Null(refusal["task"]);
                Assert.True((bool?)refusal["isError"]);
                Assert.Contains($"Task {id} (dotnet_test) is building, testing or converting", Text(refusal), StringComparison.Ordinal);
            });
            Assert.Equal(id, (string?)Assert.Single((JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!)!["taskId"]);
        }
        finally
        {
            await client.RequestAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);
            testHost.WaitForExit(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task AC79_read_only_refuses_build_test_and_convert_tasks_at_creation()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, o => o.ReadOnly = true);

        var build = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build", task: []), Ct);
        var test = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_test", task: []), Ct);
        var convert = await client.ResultAsync("tools/call", RawMcpClient.Call(
            "dotnet_convert_project", new JsonObject { ["project"] = "Modern.Core", ["kind"] = "package_reference", ["apply"] = true }, []), Ct);

        Assert.Contains("Refused to build: Farol was started with --read-only", Text(build), StringComparison.Ordinal);
        Assert.Contains("Refused to run tests: Farol was started with --read-only", Text(test), StringComparison.Ordinal);
        Assert.Contains("Refused to write files: Farol was started with --read-only", Text(convert), StringComparison.Ordinal);
        Assert.All(new[] { build, test, convert }, refusal => Assert.Null(refusal["task"]));
        Assert.Empty((JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!);
    }

    /// <summary>
    /// Builds as a task: the task comes back working within 200 ms, shows a progress message while it builds, and ends
    /// with the result a synchronous build gives.
    /// </summary>
    private static async Task BuildsAsTaskAsync(RawMcpClient client, string expected)
    {
        var clock = Stopwatch.StartNew();
        var created = (JsonObject)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build", task: []), Ct))["task"]!;
        var creation = clock.Elapsed;
        var id = (string)created["taskId"]!;

        string? message = null;
        JsonObject task;
        while (true)
        {
            task = await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct);
            if ((string?)task["status"] != "working")
            {
                break;
            }

            message ??= (string?)task["statusMessage"];
            await Task.Delay(50, Ct);
        }

        Assert.Equal("working", (string?)created["status"]);
        // The 200 ms target (spec 003) is measured by the exit benchmark; here the suite runs hundreds of tests at once.
        Assert.True(creation < TimeSpan.FromSeconds(5), $"the task came back after {creation.TotalMilliseconds:0} ms");
        Assert.Equal("completed", (string?)task["status"]);
        Assert.False(string.IsNullOrEmpty(message ?? (string?)task["statusMessage"]), "no progress message while the task built");
        var result = await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = id }, Ct);
        Assert.Contains(expected, Text(result), StringComparison.Ordinal);
        Assert.True((bool?)result["structuredContent"]?["succeeded"]);
    }

    /// <summary>The modern fixture with one more test, which writes its process id next to the solution and then waits.</summary>
    internal static async Task<FixtureCopy> SlowTestCopyAsync()
    {
        var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        var pidFile = copy.PathOf("slow.pid").Replace("\\", "\\\\", StringComparison.Ordinal);
        await File.WriteAllTextAsync(copy.PathOf("tests", "Modern.Tests", "SlowTests.cs"), $$"""
            using Xunit;

            namespace Modern.Tests;

            public sealed class SlowTests
            {
                [Fact]
                public void Waits_two_minutes()
                {
                    // Whole at once: the test that waits for the file reads it as soon as it is there.
                    System.IO.File.WriteAllText("{{pidFile}}.draft", System.Environment.ProcessId.ToString());
                    System.IO.File.Move("{{pidFile}}.draft", "{{pidFile}}");
                    System.Threading.Thread.Sleep(System.TimeSpan.FromMinutes(2));
                }
            }
            """, Ct);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        return copy;
    }

    /// <summary>Starts the slow test as a task and returns it once its test host runs.</summary>
    private static async Task<(string Id, Process TestHost)> StartSlowTestAsync(RawMcpClient client, FixtureCopy copy)
    {
        var created = (JsonObject)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_test", new JsonObject { ["filter"] = "SlowTests" }, []), Ct))["task"]!;
        var id = (string)created["taskId"]!;
        var pid = await Eventually.MatchesAsync(
            async () => File.Exists(copy.PathOf("slow.pid")) ? await File.ReadAllTextAsync(copy.PathOf("slow.pid"), Ct) : "",
            text => text.Length > 0,
            Ct,
            timeoutMs: 180_000);
        Assert.True(pid.Length > 0, "the slow test never started");
        return (id, Process.GetProcessById(int.Parse(pid, CultureInfo.InvariantCulture)));
    }

    private static string Text(JsonObject result) =>
        string.Join('\n', ((JsonArray)result["content"]!).OfType<JsonObject>().Select(c => (string?)c["text"]));
}
