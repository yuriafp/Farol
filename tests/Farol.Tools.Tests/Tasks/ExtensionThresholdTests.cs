using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Farol.Core.Execution;
using Farol.Engine;
using Farol.Engine.Toolchain;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>
/// Spec 004, slice 2: the threshold after which an extension call becomes a task (AC-88 – AC-91, AC-94, AC-96), and
/// what changes at the switch: the workspace claim, and which cancel stops the call.
/// </summary>
public sealed class ExtensionThresholdTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Status => new() { ["action"] = "status" };

    private static Action<FarolEngineOptions> After(double seconds) => o => o.TaskAfterSeconds = seconds;

    [Fact]
    public async Task AC88_a_build_that_outlasts_the_threshold_becomes_a_task_with_the_synchronous_result()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, After(0.5), modern: true);
        client.DeclaresTasksOnCalls = false;
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct);
        var synchronous = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build"), Ct);
        client.DeclaresTasksOnCalls = true;

        var clock = Stopwatch.StartNew();
        var created = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build"), Ct);
        var creation = clock.Elapsed;

        Assert.Equal("task", (string?)created["resultType"]);
        Assert.Equal("working", (string?)created["status"]);
        Assert.True(creation >= TimeSpan.FromSeconds(0.5), $"the task came back after {creation.TotalMilliseconds:0} ms, before the threshold");
        // The 200 ms target is measured by the exit benchmark; here the suite runs hundreds of tests at once, and on the
        // Windows runner the answer came back after 2.7 s. "working" above already shows it came back before the build
        // ended; this bound only catches a threshold counted several times over.
        Assert.True(creation < TimeSpan.FromSeconds(5), $"the task came back after {creation.TotalMilliseconds:0} ms");
        var id = (string)created["taskId"]!;
        Assert.NotNull((string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct))["status"]);

        var ended = await WaitForEndAsync(client, id);
        Assert.Equal("completed", (string?)ended["status"]);
        Assert.Equal((bool?)synchronous["structuredContent"]?["succeeded"], (bool?)ended["result"]?["structuredContent"]?["succeeded"]);
        Assert.Contains("build: succeeded", Text((JsonObject)ended["result"]!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC89_a_call_that_ends_before_the_threshold_or_is_refused_answers_synchronously()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, o => o.ReadOnly = true, modern: true);

        var status = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);
        var build = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build"), Ct);

        Assert.Null(status["taskId"]);
        Assert.NotEmpty((JsonArray)status["content"]!);
        Assert.Null(build["taskId"]);
        Assert.Contains("Refused to build: Farol was started with --read-only", Text(build), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC90_without_the_declaration_a_call_never_becomes_a_task_even_at_threshold_0()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, After(0), modern: true);
        client.DeclaresTasksOnCalls = false;

        var result = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);

        Assert.Null(result["taskId"]);
        Assert.NotEmpty((JsonArray)result["content"]!);
    }

    [Fact]
    public async Task AC96_at_threshold_0_every_admitted_call_becomes_a_task()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, After(0), modern: true);

        var created = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);

        Assert.Equal("task", (string?)created["resultType"]);
        Assert.Equal("completed", (string?)(await WaitForEndAsync(client, (string)created["taskId"]!))["status"]);
    }

    [Fact]
    public async Task AC91_cancelling_an_extension_test_task_stops_the_test_host_within_5_seconds()
    {
        using var copy = await BuildAndTestTaskTests.SlowTestCopyAsync();
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, After(1), modern: true);
        var id = (string)(await client.ResultAsync("tools/call", SlowTest, Ct))["taskId"]!;
        var testHost = await TestHostAsync(copy);

        var cancel = await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);
        var clock = Stopwatch.StartNew();

        Assert.Equal("complete", (string?)cancel["resultType"]);
        Assert.True(testHost.WaitForExit(TimeSpan.FromSeconds(5)), "the test host still runs 5 s after tasks/cancel");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        var cancelled = await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct);
        Assert.Equal("cancelled", (string?)cancelled["status"]);
        Assert.Null(cancelled["result"]);
    }

    [Fact]
    public async Task AC91_a_convert_task_cancelled_after_writing_restores_the_files_and_says_so()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        Assert.SkipUnless(
            OperatingSystem.IsWindows() && (await new ToolchainProbe(new LocalProcessRunner()).ProbeAsync(copy.Root, Ct)).PreferredVisualStudio is not null,
            "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var project = copy.PathOf("Legacy.Tests", "Legacy.Tests.csproj");
        var packages = copy.PathOf("Legacy.Tests", "packages.config");
        var (projectText, packagesText) = (await File.ReadAllTextAsync(project, Ct), await File.ReadAllTextAsync(packages, Ct));
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, After(0), modern: true);
        client.DeclaresTasksOnCalls = false;
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct);
        var convert = new JsonObject { ["project"] = "Legacy.Tests", ["kind"] = "package_reference" };
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_convert_project", (JsonObject)convert.DeepClone()), Ct);
        client.DeclaresTasksOnCalls = true;

        convert["apply"] = true;
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_convert_project", convert), Ct))["taskId"]!;
        Assert.True(await Eventually.MatchesAsync(() => Task.FromResult(!File.Exists(packages)), gone => gone, Ct, timeoutMs: 60_000), "the conversion never wrote its files");
        await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);

        var cancelled = await Eventually.MatchesAsync(
            () => client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct),
            task => ((string?)task["statusMessage"])?.Contains("the project is as it was", StringComparison.Ordinal) == true,
            Ct,
            timeoutMs: 60_000);
        Assert.Equal("cancelled", (string?)cancelled["status"]);
        Assert.Contains("the project is as it was", (string?)cancelled["statusMessage"], StringComparison.Ordinal);
        Assert.Null(cancelled["result"]);
        Assert.Equal(projectText, await File.ReadAllTextAsync(project, Ct));
        Assert.Equal(packagesText, await File.ReadAllTextAsync(packages, Ct));
    }

    [Fact]
    public async Task AC94_an_extension_task_holds_the_workspace_against_every_build_and_test()
    {
        using var copy = await BuildAndTestTaskTests.SlowTestCopyAsync();
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, After(1));
        client.Modern = true;
        var id = (string)(await client.ResultAsync("tools/call", SlowTest, Ct))["taskId"]!;
        var testHost = await TestHostAsync(copy);

        try
        {
            var extension = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build"), Ct);
            client.Modern = false;
            var classicTask = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build", task: []), Ct);
            var synchronous = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_test"), Ct);

            Assert.All(new[] { extension, classicTask, synchronous }, refusal =>
            {
                Assert.Null(refusal["task"]);
                Assert.Null(refusal["taskId"]);
                Assert.True((bool?)refusal["isError"]);
                Assert.Contains($"Task {id} (dotnet_test) is building, testing or converting", Text(refusal), StringComparison.Ordinal);
            });
        }
        finally
        {
            client.Modern = true;
            await client.RequestAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);
            testHost.WaitForExit(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task AC94_a_call_waiting_behind_a_synchronous_test_past_the_threshold_becomes_a_task_that_says_it_waits()
    {
        using var copy = await BuildAndTestTaskTests.SlowTestCopyAsync();
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, After(1), modern: true);
        client.DeclaresTasksOnCalls = false;
        var (blockerId, blocker) = client.Send("tools/call", SlowTest, Ct);
        var testHost = await TestHostAsync(copy);
        client.DeclaresTasksOnCalls = true;
        string? id = null;

        try
        {
            var created = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build"), Ct);
            id = (string?)created["taskId"];

            Assert.True(id is not null, $"no task: {created.ToJsonString()}");
            // On a slow machine the call can still wait for the workspace at the switch, and reach the build's turn after.
            var task = await Eventually.MatchesAsync(
                () => client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct),
                t => ((string?)t["statusMessage"])?.Contains("waiting for another build or test run", StringComparison.Ordinal) == true,
                Ct,
                timeoutMs: 60_000);
            Assert.Equal("working", (string?)task["status"]);
            Assert.Contains("waiting for another build or test run", (string?)task["statusMessage"], StringComparison.Ordinal);
            Assert.False(blocker.IsCompleted);
        }
        finally
        {
            await client.NotifyAsync("notifications/cancelled", new JsonObject { ["requestId"] = blockerId }, Ct);
            if (id is not null)
            {
                await client.RequestAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);
            }

            testHost.WaitForExit(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Cancelling_the_request_before_the_threshold_stops_the_call_with_no_answer_and_no_task()
    {
        using var copy = await BuildAndTestTaskTests.SlowTestCopyAsync();
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, After(600), modern: true);
        var (requestId, response) = client.Send("tools/call", SlowTest, Ct);
        var testHost = await TestHostAsync(copy);

        await client.NotifyAsync("notifications/cancelled", new JsonObject { ["requestId"] = requestId }, Ct);

        Assert.True(testHost.WaitForExit(TimeSpan.FromSeconds(5)), "the test host still runs 5 s after the request was cancelled");
        await Task.Delay(1000, Ct);
        Assert.False(response.IsCompleted, "a cancelled request was answered");
    }

    [Fact]
    public async Task Cancelling_the_request_after_the_switch_is_ignored()
    {
        using var copy = await BuildAndTestTaskTests.SlowTestCopyAsync();
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, After(1), modern: true);
        var (requestId, response) = client.Send("tools/call", SlowTest, Ct);
        var id = (string)(await response)["result"]!["taskId"]!;
        var testHost = await TestHostAsync(copy);

        try
        {
            await client.NotifyAsync("notifications/cancelled", new JsonObject { ["requestId"] = requestId }, Ct);
            await Task.Delay(2000, Ct);

            Assert.False(testHost.HasExited, "cancelling the original request stopped the task");
            Assert.Equal("working", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct))["status"]);
        }
        finally
        {
            await client.RequestAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);
            testHost.WaitForExit(TimeSpan.FromSeconds(10));
        }
    }

    private static JsonObject SlowTest => RawMcpClient.Call("dotnet_test", new JsonObject { ["filter"] = "SlowTests" });

    /// <summary>The slow test's host, once it runs: the test writes its process id next to the solution.</summary>
    private static async Task<Process> TestHostAsync(FixtureCopy copy)
    {
        var pid = await Eventually.MatchesAsync(
            async () => File.Exists(copy.PathOf("slow.pid")) ? await File.ReadAllTextAsync(copy.PathOf("slow.pid"), Ct) : "",
            text => text.Length > 0,
            Ct,
            timeoutMs: 180_000);
        Assert.True(pid.Length > 0, "the slow test never started");
        return Process.GetProcessById(int.Parse(pid, CultureInfo.InvariantCulture));
    }

    private static async Task<JsonObject> WaitForEndAsync(RawMcpClient client, string id)
    {
        while (true)
        {
            var task = await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct);
            if ((string?)task["status"] != "working")
            {
                return task;
            }

            await Task.Delay(50, Ct);
        }
    }

    private static string Text(JsonObject result) =>
        string.Join('\n', ((JsonArray)result["content"]!).OfType<JsonObject>().Select(c => (string?)c["text"]));
}
