using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>Spec 003, slice 1: the task protocol itself (AC-72, AC-78, AC-80), on calls that end at once.</summary>
public sealed class TaskProtocolTests
{
    private static readonly string[] TaskTools = ["dotnet_build", "dotnet_convert_project", "dotnet_test", "dotnet_upgrade_package", "dotnet_workspace"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Status => new() { ["action"] = "status" };

    [Fact]
    public async Task AC72_initialize_declares_tasks_and_four_tools_support_them()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);

        var tasks = client.Initialized["capabilities"]?["tasks"] as JsonObject;
        Assert.NotNull(tasks);
        Assert.IsType<JsonObject>(tasks["list"]);
        Assert.IsType<JsonObject>(tasks["cancel"]);
        Assert.IsType<JsonObject>(tasks["requests"]?["tools"]?["call"]);

        var tools = (JsonArray)(await client.ResultAsync("tools/list", null, Ct))["tools"]!;
        var supporting = tools.OfType<JsonObject>().Where(t => t["execution"] is not null).ToList();
        Assert.Equal(TaskTools, supporting.Select(t => (string)t["name"]!).Order(StringComparer.Ordinal));
        Assert.All(supporting, t => Assert.Equal("optional", (string?)t["execution"]!["taskSupport"]));
    }

    [Fact]
    public async Task AC80_a_task_on_a_tool_without_task_support_is_method_not_found()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);

        var response = await client.RequestAsync("tools/call", RawMcpClient.Call("dotnet_find_symbols", new JsonObject { ["query"] = "Order" }, []), Ct);

        Assert.Equal(-32601, (int?)response["error"]?["code"]);
        Assert.Contains("dotnet_build", (string?)response["error"]?["message"]);
        Assert.Empty((JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!);
    }

    [Fact]
    public async Task AC80_a_call_without_task_answers_as_before()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);

        var result = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);

        Assert.Null(result["task"]);
        Assert.NotEmpty((JsonArray)result["content"]!);
        Assert.NotEqual(true, (bool?)result["isError"]);
    }

    [Fact]
    public async Task A_task_completes_with_the_result_a_synchronous_call_returns()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);
        var synchronous = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status), Ct);

        var created = (JsonObject)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status, []), Ct))["task"]!;
        var id = (string)created["taskId"]!;
        Assert.Matches("^[0-9a-f]{32}$", id);
        Assert.Equal("working", (string?)created["status"]);
        Assert.Equal(60 * 60 * 1000, (long?)created["ttl"]);
        Assert.True((long?)created["pollInterval"] > 0);
        Assert.True(DateTimeOffset.TryParse((string?)created["createdAt"], out _));

        Assert.Equal("completed", (string?)(await client.WaitForEndAsync(id, Ct))["status"]);
        var result = await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = id }, Ct);
        Assert.Equal(WithoutTimes(synchronous["content"]!), WithoutTimes(result["content"]!));
        Assert.Equal(id, (string?)result["_meta"]?["io.modelcontextprotocol/related-task"]?["taskId"]);

        var listed = (JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!;
        Assert.Equal(id, (string?)Assert.Single(listed)!["taskId"]);
        await WaitUntilAsync(() => client.Notifications.Any(n =>
            (string?)n["method"] == "notifications/tasks/status" && (string?)n["params"]?["taskId"] == id && (string?)n["params"]?["status"] == "completed"));
    }

    [Fact]
    public async Task A_task_with_invalid_arguments_gets_the_synchronous_error_and_no_task()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);

        var result = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = new JsonObject() }, []), Ct);

        Assert.Null(result["task"]);
        Assert.True((bool?)result["isError"]);
        Assert.Contains("'action'", result["content"]![0]!["text"]!.ToString());
        Assert.Empty((JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!);
    }

    [Fact]
    public async Task AC78_an_ended_task_expires_after_its_ttl()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);
        var created = (JsonObject)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status, new JsonObject { ["ttl"] = 2000 }), Ct))["task"]!;
        var id = (string)created["taskId"]!;
        Assert.Equal(2000, (long?)created["ttl"]);

        // Until it is gone, whether or not a poll saw it ended: a busy machine can take longer than the ttl between two.
        while ((await client.RequestAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct))["error"] is null)
        {
            await Task.Delay(50, Ct);
        }

        foreach (var method in new[] { "tasks/get", "tasks/result", "tasks/cancel" })
        {
            var response = await client.RequestAsync(method, new JsonObject { ["taskId"] = id }, Ct);
            Assert.Equal(-32602, (int?)response["error"]?["code"]);
            Assert.Contains("expired", (string?)response["error"]?["message"]);
        }

        Assert.Empty((JsonArray)(await client.ResultAsync("tasks/list", null, Ct))["tasks"]!);
    }

    [Fact]
    public async Task AC78_a_longer_ttl_is_capped_at_the_retention_setting()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, o => o.TaskRetentionMinutes = 2);

        var created = (JsonObject)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status, new JsonObject { ["ttl"] = 86_400_000 }), Ct))["task"]!;

        Assert.Equal(2 * 60 * 1000, (long?)created["ttl"]);
    }

    [Fact]
    public async Task AC78_a_session_keeps_at_most_100_ended_tasks_newest_first()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);
        var ids = new List<string>();
        for (var i = 0; i < 101; i++)
        {
            var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status, []), Ct))["task"]!["taskId"]!;
            await client.WaitForEndAsync(id, Ct);
            ids.Add(id);
        }

        var listed = new List<string>();
        string? cursor = null;
        do
        {
            var page = await client.ResultAsync("tasks/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, Ct);
            listed.AddRange(((JsonArray)page["tasks"]!).Select(t => (string)t!["taskId"]!));
            cursor = (string?)page["nextCursor"];
        }
        while (cursor is not null);

        Assert.Equal(Enumerable.Reverse(ids).Take(100), listed);
        Assert.Contains("expired", (string?)(await client.RequestAsync("tasks/get", new JsonObject { ["taskId"] = ids[0] }, Ct))["error"]?["message"]);
    }

    [Fact]
    public async Task Unknown_tasks_and_ended_tasks_cannot_be_cancelled()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);
        var unknown = await client.RequestAsync("tasks/get", new JsonObject { ["taskId"] = "0123456789abcdef0123456789abcdef" }, Ct);
        Assert.Equal(-32602, (int?)unknown["error"]?["code"]);
        Assert.Contains("Unknown task", (string?)unknown["error"]?["message"]);

        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status, []), Ct))["task"]!["taskId"]!;
        await client.WaitForEndAsync(id, Ct);
        var cancel = await client.RequestAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);

        Assert.Equal(-32602, (int?)cancel["error"]?["code"]);
        Assert.Equal("completed", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct))["status"]);
        Assert.Equal(-32602, (int?)(await client.RequestAsync("tasks/list", new JsonObject { ["cursor"] = "x" }, Ct))["error"]?["code"]);
    }

    [Fact]
    public async Task A_cancelled_task_stays_cancelled_and_answers_its_result()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct);
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }, []), Ct))["task"]!["taskId"]!;

        var cancelled = await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);

        Assert.Equal("cancelled", (string?)cancelled["status"]);
        var result = await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = id }, Ct);
        Assert.NotEmpty((JsonArray)result["content"]!);
        Assert.Equal("cancelled", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct))["status"]);
    }

    [Fact]
    public async Task Tasks_off_declares_nothing_and_runs_calls_synchronously()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, o => o.Tasks = false);

        Assert.Null(client.Initialized["capabilities"]?["tasks"]);
        var tools = (JsonArray)(await client.ResultAsync("tools/list", null, Ct))["tools"]!;
        Assert.DoesNotContain(tools.OfType<JsonObject>(), t => t["execution"] is not null);

        var result = await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Status, []), Ct);
        Assert.Null(result["task"]);
        Assert.NotEmpty((JsonArray)result["content"]!);
    }

    private static string WithoutTimes(JsonNode content) => Regex.Replace(content.ToJsonString(), @"[0-9.]+s elapsed", "elapsed");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.True(condition());
    }
}
