using System.Text.Json.Nodes;
using Farol.Core.Execution;
using Farol.Engine.Toolchain;
using Farol.Testing;
using Farol.Tools.Tests.Tasks;
using Xunit;

namespace Farol.Tools.Tests.Http;

/// <summary>Spec 006, 0.8.0: tasks of the real Farol executable over HTTP, in both forms (AC-148).</summary>
public sealed class HttpTaskTests
{
    private const string Unknown = "0123456789abcdef0123456789abcdef";
    private const int MaxListens = 16;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AC148_a_sessions_tasks_are_its_own_and_are_cancelled_with_it()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        using var directory = new TempDirectory();
        var log = directory.PathOf("usage");
        await using var server = await StartAsync(copy, directory, "0", log);
        using var owner = new RawHttpMcpClient(server, modern: false);
        using var other = new RawHttpMcpClient(server, modern: false);
        await owner.InitializeAsync(Ct);
        await other.InitializeAsync(Ct);
        Assert.NotEqual(owner.Session, other.Session);
        using var stream = await owner.ListenAsync(Ct);

        var load = await CreateClassicAsync(owner, "dotnet_workspace", new JsonObject { ["action"] = "load" });
        Assert.NotNull((await other.RequestAsync("tasks/get", Id(load), Ct))["error"]);
        Assert.NotNull((await other.RequestAsync("tasks/cancel", Id(load), Ct))["error"]);

        // Its request has closed: the state comes on the session's own stream.
        await UntilAsync(stream, m => (string?)m["method"] == "notifications/tasks/status" && (string?)m["params"]?["taskId"] == load && (string?)m["params"]?["status"] == "completed");
        Assert.NotNull((await owner.ResultAsync("tasks/result", Id(load), Ct))["content"]);

        await CreateClassicAsync(owner, "dotnet_test", new JsonObject { ["filter"] = "SlowTests" });
        await owner.EndSessionAsync(Ct);
        await LoggedAsync(log, "dotnet_test", "cancelled");
    }

    [Fact]
    public async Task AC148_a_task_outlives_its_request_and_its_listen_ends_with_it()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        using var directory = new TempDirectory();
        var log = directory.PathOf("usage");
        await using var server = await StartAsync(copy, directory, "0", log);
        using var client = new RawHttpMcpClient(server, modern: true);
        using var second = new RawHttpMcpClient(server, modern: true);
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct, declaresTasks: false);

        var build = await CreateAsync(client, "dotnet_build");
        using var listen = await client.OpenAsync("subscriptions/listen", Listen(build, Unknown), Ct);
        Assert.Equal("complete", (string?)(await listen.AnswerAsync(Ct))["result"]?["resultType"]);
        Assert.Null(await listen.NextAsync(Ct));

        var acknowledged = listen.Messages[0];
        Assert.Equal("notifications/subscriptions/acknowledged", (string?)acknowledged["method"]);
        Assert.Equal([build], ((JsonArray)acknowledged["params"]!["notifications"]!["taskIds"]!).Select(t => (string?)t));
        var ended = listen.Messages[^2];
        Assert.Equal("notifications/tasks", (string?)ended["method"]);
        Assert.Equal("completed", (string?)ended["params"]?["status"]);
        Assert.True((bool?)ended["params"]?["result"]?["structuredContent"]?["succeeded"], ended.ToJsonString());

        // A listen for what already ended tells it, and ends.
        var again = await client.OpenAsync("subscriptions/listen", Listen(build), Ct);
        await again.AnswerAsync(Ct);
        Assert.Contains(again.Messages, m => (string?)m["method"] == "notifications/tasks" && (string?)m["params"]?["status"] == "completed");

        // The second client holds the same token: the first one's task is its own too.
        Assert.Equal("completed", (string?)(await second.ResultAsync("tasks/get", Id(build), Ct))["status"]);
        var test = await CreateAsync(client, "dotnet_test", new JsonObject { ["filter"] = "SlowTests" });
        await second.ResultAsync("tasks/cancel", Id(test), Ct);
        Assert.Equal("cancelled", (string?)(await client.ResultAsync("tasks/get", Id(test), Ct))["status"]);
        await LoggedAsync(log, "dotnet_test", "cancelled");

        // Every request is a server of its own; the log still counts one client.
        Assert.Single(Events(log), e => (string?)e["event"] == "session");
    }

    [Fact]
    public async Task AC148_the_legacy_fixture_builds_as_a_task_in_both_forms()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        Assert.SkipUnless(
            OperatingSystem.IsWindows() && (await new ToolchainProbe(new LocalProcessRunner()).ProbeAsync(copy.Root, Ct)).PreferredVisualStudio is not null,
            "Needs Windows with Visual Studio or Build Tools.");
        using var directory = new TempDirectory();
        await using var server = await StartAsync(copy, directory, "0", directory.PathOf("usage"));
        using var modern = new RawHttpMcpClient(server, modern: true);
        using var classic = new RawHttpMcpClient(server, modern: false);
        await classic.InitializeAsync(Ct);
        await modern.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct, declaresTasks: false);

        var build = await CreateAsync(modern, "dotnet_build");
        using var listen = await modern.OpenAsync("subscriptions/listen", Listen(build), Ct);
        await listen.AnswerAsync(Ct);
        var ended = listen.Messages[^2];
        Assert.Equal("completed", (string?)ended["params"]?["status"]);
        Assert.True((bool?)ended["params"]?["result"]?["structuredContent"]?["succeeded"], ended.ToJsonString());

        // tasks/result waits for the end.
        var again = await CreateClassicAsync(classic, "dotnet_build");
        var result = await classic.ResultAsync("tasks/result", Id(again), Ct);
        Assert.True((bool?)result["structuredContent"]?["succeeded"], result.ToJsonString());
    }

    [Fact]
    public async Task AC148_closing_a_call_before_it_is_a_task_cancels_it()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        using var directory = new TempDirectory();
        var log = directory.PathOf("usage");
        await using var server = await StartAsync(copy, directory, "600", log);
        using var client = new RawHttpMcpClient(server, modern: true);
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct);

        using var closing = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        closing.CancelAfter(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var call = await client.OpenAsync("tools/call", RawMcpClient.Call("dotnet_test", new JsonObject { ["filter"] = "SlowTests" }), closing.Token);
            await call.AnswerAsync(closing.Token);
        });

        await LoggedAsync(log, "dotnet_test", "cancelled");
    }

    [Fact]
    public async Task AC148_at_most_16_listens_are_open_and_a_closed_one_leaves_its_place()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        using var directory = new TempDirectory();
        await using var server = await StartAsync(copy, directory, "0", directory.PathOf("usage"), "--Farol:TaskRetentionMinutes", "1");
        using var client = new RawHttpMcpClient(server, modern: true);
        List<RawStream> open = [];
        try
        {
            for (var i = 0; i < MaxListens; i++)
            {
                open.Add(await ListenForNothingAsync(client));
            }

            // The third leaves: the next takes its place, and nobody ends.
            open[2].Dispose();
            await Task.Delay(1000, Ct);
            open.Add(await ListenForNothingAsync(client));
            var first = open[0].AnswerAsync(Ct);
            await Task.Delay(1000, Ct);
            Assert.False(first.IsCompleted, "the oldest listen ended though there was a place");

            // The 17th ends the oldest, and only it.
            open.Add(await ListenForNothingAsync(client));
            Assert.Equal("complete", (string?)(await first.WaitAsync(TimeSpan.FromSeconds(30), Ct))["result"]?["resultType"]);
            var secondOldest = open[1].AnswerAsync(Ct);
            await Task.Delay(1000, Ct);
            Assert.False(secondOldest.IsCompleted, "a second listen ended");

            // With nothing to follow, a listen ends by itself after the time an ended task is kept: a minute here.
            Assert.Equal("complete", (string?)(await secondOldest.WaitAsync(TimeSpan.FromSeconds(80), Ct))["result"]?["resultType"]);
        }
        finally
        {
            open.ForEach(s => s.Dispose());
        }
    }

    /// <summary>Every client here numbers its requests alike, as separate clients do.</summary>
    private static async Task<RawStream> ListenForNothingAsync(RawHttpMcpClient client)
    {
        var listen = await client.OpenAsync("subscriptions/listen", Listen(Unknown), Ct, id: "same");
        var acknowledged = await listen.NextAsync(Ct);
        Assert.Equal("notifications/subscriptions/acknowledged", (string?)acknowledged?["method"]);
        Assert.Empty((JsonArray)acknowledged!["params"]!["notifications"]!["taskIds"]!);
        return listen;
    }

    private static Task<FarolHttpServer> StartAsync(FixtureCopy copy, TempDirectory directory, string taskAfter, string log, params string[] more) =>
        FarolHttpServer.StartAsync(copy.Root, directory.PathOf("http"), Ct, null,
            ["--Farol:TaskAfterSeconds", taskAfter, "--usage-log", "true", "--Farol:UsageLogDirectory", log, .. more]);

    private static JsonObject Id(string task) => new() { ["taskId"] = task };

    private static JsonObject Listen(params string[] tasks) =>
        new() { ["notifications"] = new JsonObject { ["taskIds"] = new JsonArray([.. tasks.Select(t => (JsonNode)t)]) } };

    private static async Task<string> CreateAsync(RawHttpMcpClient client, string tool, JsonObject? arguments = null)
    {
        var created = await client.ResultAsync("tools/call", RawMcpClient.Call(tool, arguments), Ct);
        Assert.True((string?)created["resultType"] == "task", $"{tool} answered without a task: {created.ToJsonString()}");
        return (string)created["taskId"]!;
    }

    private static async Task<string> CreateClassicAsync(RawHttpMcpClient client, string tool, JsonObject? arguments = null)
    {
        var created = await client.ResultAsync("tools/call", RawMcpClient.Call(tool, arguments, []), Ct);
        Assert.True(created["task"] is not null, $"{tool} answered without a task: {created.ToJsonString()}");
        return (string)created["task"]!["taskId"]!;
    }

    private static async Task UntilAsync(RawStream stream, Func<JsonObject, bool> match)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        while (await stream.NextAsync(limit.Token) is { } message)
        {
            if (match(message))
            {
                return;
            }
        }

        Assert.Fail("The stream closed first.");
    }

    /// <summary>The usage log tells how a call ended, whether or not its client is still there.</summary>
    private static async Task LoggedAsync(string log, string tool, string outcome)
    {
        var call = await Eventually.MatchesAsync(
            () => Task.FromResult(Events(log).LastOrDefault(e => (string?)e["tool"] == tool)), e => e is not null, Ct, timeoutMs: 30_000);
        Assert.True((string?)call?["outcome"] == outcome, $"{tool}: {call?.ToJsonString() ?? "not logged"}");
    }

    private static List<JsonObject> Events(string log)
    {
        List<JsonObject> events = [];
        foreach (var file in Directory.Exists(log) ? Directory.GetFiles(log) : [])
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            events.AddRange(reader.ReadToEnd().Split('\n').Where(l => l.EndsWith('}') || l.EndsWith("}\r", StringComparison.Ordinal)).Select(l => (JsonObject)JsonNode.Parse(l)!));
        }

        return events;
    }
}
