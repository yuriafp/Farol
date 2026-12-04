using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Farol.Engine;
using Farol.Testing;
using Farol.Tools.Infrastructure.Tasks;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>
/// Spec 004, slice 1: the core of the 2026-07-28 tasks extension (AC-87, AC-92, AC-93, AC-95), on calls that become a
/// task when admitted (`Farol:TaskAfterSeconds=0`). The threshold itself is `ExtensionThresholdTests`.
/// </summary>
public sealed class ExtensionCoreTests
{
    private const string Extension = RawMcpClient.TasksExtension;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Status => new() { ["action"] = "status" };

    /// <summary>Every admitted call becomes a task at once.</summary>
    private static void Immediately(FarolEngineOptions options) => options.TaskAfterSeconds = 0;

    [Fact]
    public async Task AC87_server_discover_declares_the_extension_next_to_the_tasks_capability()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);

        var capabilities = (JsonObject)client.Initialized["capabilities"]!;
        Assert.Equal("{}", capabilities["extensions"]?[Extension]?.ToJsonString());
        Assert.IsType<JsonObject>(capabilities["tasks"]?["requests"]?["tools"]?["call"]);
    }

    [Fact]
    public async Task AC96_tasks_off_declares_no_extension_and_calls_answer_synchronously()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, o => o.Tasks = false, modern: true);

        Assert.Null(client.Initialized["capabilities"]?["extensions"]?[Extension]);
        var result = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);
        Assert.Null(result["taskId"]);
        Assert.NotEmpty((JsonArray)result["content"]!);
    }

    [Fact]
    public async Task An_extension_task_returns_its_result_inline_in_tasks_get()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);
        client.DeclaresTasksOnCalls = false;
        var synchronous = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);
        client.DeclaresTasksOnCalls = true;

        var created = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);

        Assert.Equal("task", (string?)created["resultType"]);
        var id = (string)created["taskId"]!;
        Assert.Matches("^[0-9a-f]{32}$", id);
        Assert.Equal("working", (string?)created["status"]);
        Assert.Equal(60 * 60 * 1000, (long?)created["ttlMs"]);
        Assert.Equal(1000, (long?)created["pollIntervalMs"]);
        Assert.True(DateTimeOffset.TryParse((string?)created["createdAt"], out _));
        Assert.Null(created["task"]);
        Assert.Null(created["ttl"]);

        var ended = await WaitForEndAsync(client, id);
        Assert.Equal("complete", (string?)ended["resultType"]);
        Assert.Equal("completed", (string?)ended["status"]);
        var result = (JsonObject)ended["result"]!;
        Assert.Null(result["resultType"]);
        Assert.Equal(WithoutTimes(synchronous["content"]!), WithoutTimes(result["content"]!));
        Assert.DoesNotContain(client.Notifications, n => (string?)n["method"] == "notifications/tasks/status");
    }

    [Fact]
    public async Task AC90_a_call_without_the_declaration_never_becomes_a_task()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);
        client.DeclaresTasksOnCalls = false;

        var result = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);

        Assert.Null(result["taskId"]);
        Assert.NotEqual("task", (string?)result["resultType"]);
        Assert.NotEmpty((JsonArray)result["content"]!);
    }

    [Fact]
    public async Task AC89_a_call_refused_by_its_checks_answers_synchronously()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);

        var result = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = new JsonObject() }), Ct);

        Assert.Null(result["taskId"]);
        Assert.True((bool?)result["isError"]);
    }

    [Fact]
    public async Task AC92_a_result_with_isError_completes_the_extension_task()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);

        // A convert is admitted before it looks for its project, so an unknown one fails as a tool result.
        var created = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_convert_project", new JsonObject { ["project"] = "NoSuchProject", ["kind"] = "sdk_style" }), Ct);
        var id = (string?)created["taskId"];
        Assert.True(id is not null, $"no task: {created.ToJsonString()}");

        var ended = await WaitForEndAsync(client, id);
        Assert.Equal("completed", (string?)ended["status"]);
        Assert.True((bool?)ended["result"]?["isError"], ended.ToJsonString());
        Assert.Null(ended["error"]);
    }

    [Fact]
    public void AC92_the_two_forms_map_results_and_errors_as_their_protocols_say()
    {
        var now = DateTimeOffset.UtcNow;
        var isError = new JsonObject { ["content"] = new JsonArray(), ["isError"] = true };

        var classic = NewTask(TaskForm.Classic, now);
        classic.Respond(isError.DeepClone(), now);
        Assert.Equal(FarolTask.Failed, classic.Status);

        var extension = NewTask(TaskForm.Extension, now);
        extension.Respond(isError.DeepClone(), now);
        Assert.Equal(FarolTask.Completed, extension.Status);
        Assert.True((bool?)extension.ToExtensionJson(withOutcome: true)["result"]?["isError"]);

        var failed = NewTask(TaskForm.Extension, now);
        failed.Fail(new JsonRpcErrorDetail { Code = -32603, Message = "boom" }, now);
        var json = failed.ToExtensionJson(withOutcome: true);
        Assert.Equal(FarolTask.Failed, (string?)json["status"]);
        Assert.Equal(-32603, (int?)json["error"]?["code"]);
        Assert.Equal("boom", (string?)json["error"]?["message"]);
        Assert.Null(json["result"]);
    }

    [Fact]
    public async Task AC93_tasks_requests_without_the_declaration_get_32021()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct))["taskId"]!;
        client.DeclaresTasks = false;

        foreach (var method in new[] { "tasks/get", "tasks/cancel", "tasks/update" })
        {
            var response = await client.RequestAsync(method, new JsonObject { ["taskId"] = id }, Ct);
            Assert.Equal(-32021, (int?)response["error"]?["code"]);
            Assert.Equal("{}", response["error"]?["data"]?["requiredCapabilities"]?["extensions"]?[Extension]?.ToJsonString());
        }
    }

    [Fact]
    public async Task AC93_tasks_result_and_tasks_list_do_not_exist_in_the_extension()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct))["taskId"]!;

        Assert.Equal(-32601, (int?)(await client.RequestAsync("tasks/result", new JsonObject { ["taskId"] = id }, Ct))["error"]?["code"]);
        Assert.Equal(-32601, (int?)(await client.RequestAsync("tasks/list", null, Ct))["error"]?["code"]);
    }

    [Fact]
    public async Task AC93_unknown_ids_and_the_other_forms_tasks_get_32602()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately);
        var classic = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status, []), Ct))["task"]!["taskId"]!;
        client.Modern = true;
        var extension = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct))["taskId"]!;

        foreach (var id in new[] { "0123456789abcdef0123456789abcdef", classic })
        {
            var response = await client.RequestAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct);
            Assert.Equal(-32602, (int?)response["error"]?["code"]);
            Assert.Contains("Unknown task", (string?)response["error"]?["message"]);
        }

        client.Modern = false;
        Assert.Equal(-32602, (int?)(await client.RequestAsync("tasks/get", new JsonObject { ["taskId"] = extension }, Ct))["error"]?["code"]);
        var listed = (JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!;
        Assert.Equal(classic, (string?)Assert.Single(listed)!["taskId"]);
    }

    [Fact]
    public async Task AC95_tasks_update_acknowledges_and_leaves_the_task_unchanged()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct))["taskId"]!;
        var before = await WaitForEndAsync(client, id);

        var update = await client.ResultAsync("tasks/update", new JsonObject { ["taskId"] = id, ["inputResponses"] = new JsonObject() }, Ct);

        AssertAcknowledgement(update);
        var after = await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct);
        Assert.Equal(before.ToJsonString(), after.ToJsonString());
    }

    [Fact]
    public async Task Tasks_cancel_acknowledges_cancels_a_working_task_and_leaves_an_ended_one()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);
        var load = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct))["taskId"]!;

        var cancel = await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = load }, Ct);

        AssertAcknowledgement(cancel);
        var cancelled = await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = load }, Ct);
        Assert.Equal("cancelled", (string?)cancelled["status"]);
        Assert.Null(cancelled["result"]);

        var status = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct))["taskId"]!;
        await WaitForEndAsync(client, status);
        AssertAcknowledgement(await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = status }, Ct));
        Assert.Equal("completed", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = status }, Ct))["status"]);
    }

    [Fact]
    public void AC93_an_extension_task_expires_its_ttl_after_creation_and_one_minute_after_a_late_end()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        using var registry = new TaskRegistry(Options.Create(new FarolEngineOptions()), clock);

        var quick = Track(registry, clock);
        End(quick, clock);
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Same(quick, registry.Find("", quick.Id, out _, TaskForm.Extension));
        Assert.Null(registry.Find("", quick.Id, out var otherForm, TaskForm.Classic));
        Assert.False(otherForm);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(registry.Find("", quick.Id, out var expired, TaskForm.Extension));
        Assert.True(expired);

        var slow = Track(registry, clock);
        clock.Advance(TimeSpan.FromMinutes(70));
        End(slow, clock);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Same(slow, registry.Find("", slow.Id, out _, TaskForm.Extension));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(registry.Find("", slow.Id, out expired, TaskForm.Extension));
        Assert.True(expired);
    }

    private static FarolTask Track(TaskRegistry registry, TimeProvider clock)
    {
        var task = new FarolTask(TaskRegistry.NewId(), "", "dotnet_build", registry.Ttl(null), TaskRegistry.PollInterval, clock.GetUtcNow(), null!, null, TaskForm.Extension);
        registry.Track(task);
        registry.Publish(task);
        return task;
    }

    private static void End(FarolTask task, TimeProvider clock)
    {
        task.Respond(new JsonObject { ["content"] = new JsonArray() }, clock.GetUtcNow());
        task.MarkFinished(clock.GetUtcNow());
    }

    private static FarolTask NewTask(TaskForm form, DateTimeOffset now) =>
        new(TaskRegistry.NewId(), "", "dotnet_build", TimeSpan.FromMinutes(1), TaskRegistry.PollInterval, now, null!, null, form);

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

    /// <summary>An empty acknowledgement: <c>resultType</c>, plus the <c>_meta</c> the SDK adds to every result.</summary>
    private static void AssertAcknowledgement(JsonObject result)
    {
        Assert.Equal("complete", (string?)result["resultType"]);
        Assert.DoesNotContain(result.Select(p => p.Key), k => k is not "resultType" and not "_meta");
    }

    private static string WithoutTimes(JsonNode content) => Regex.Replace(content.ToJsonString(), @"[0-9.]+s elapsed", "elapsed");

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
