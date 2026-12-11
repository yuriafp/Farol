using System.Text.Json.Nodes;
using Farol.Engine;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>Spec 004, slice 3: <c>notifications/tasks</c> through <c>subscriptions/listen</c> (AC-98).</summary>
public sealed class ExtensionNotificationTests
{
    private const string SubscriptionId = "io.modelcontextprotocol/subscriptionId";
    private const string Unknown = "0123456789abcdef0123456789abcdef";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Immediately(FarolEngineOptions options) => options.TaskAfterSeconds = 0;

    [Fact]
    public async Task AC98_a_listen_is_acknowledged_with_the_known_ids_and_follows_the_task_to_its_end_without_progress()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, Immediately, modern: true);
        var call = RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" });
        call["_meta"] = new JsonObject { ["progressToken"] = "load-progress" };
        var id = (string)(await client.ResultAsync("tools/call", call, Ct))["taskId"]!;

        var listen = Listen(client, id, Unknown);
        var acknowledged = await NotificationAsync(client, n => (string?)n["method"] == "notifications/subscriptions/acknowledged");

        Assert.Equal(new[] { id }, ((JsonArray)acknowledged["params"]!["notifications"]!["taskIds"]!).Select(t => (string?)t));
        Assert.True((bool?)acknowledged["params"]?["notifications"]?["toolsListChanged"]);
        var subscription = (string?)acknowledged["params"]?["_meta"]?[SubscriptionId];
        var ended = await NotificationAsync(client, n => IsTask(n, id) && (string?)n["params"]?["status"] == "completed");
        Assert.Equal(subscription, (string?)ended["params"]?["_meta"]?[SubscriptionId]);
        Assert.NotNull(ended["params"]?["result"]?["content"]);
        Assert.False(listen.IsCompleted, "subscriptions/listen stays open");
        Assert.DoesNotContain(client.Notifications, n => (string?)n["method"] == "notifications/progress" && (string?)n["params"]?["progressToken"] == "load-progress");
        Assert.DoesNotContain(client.Notifications, n => (string?)n["method"] == "notifications/tasks/status");
    }

    [Fact]
    public async Task AC98_a_task_that_ended_before_the_listen_gets_its_state_at_once()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, Immediately, modern: true);
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "status" }), Ct))["taskId"]!;
        await Eventually.MatchesAsync(() => client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct), t => (string?)t["status"] != "working", Ct);

        _ = Listen(client, id);

        var state = await NotificationAsync(client, n => IsTask(n, id));
        Assert.Equal("completed", (string?)state["params"]?["status"]);
    }

    [Fact]
    public async Task AC98_tasks_cancel_is_notified()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, Immediately, modern: true);
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "load" }), Ct))["taskId"]!;
        _ = Listen(client, id);
        await NotificationAsync(client, n => (string?)n["method"] == "notifications/subscriptions/acknowledged");

        await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);

        var cancelled = await NotificationAsync(client, n => IsTask(n, id) && (string?)n["params"]?["status"] == "cancelled");
        Assert.Null(cancelled["params"]?["result"]);
    }

    [Fact]
    public async Task AC98_a_listen_for_tasks_without_the_declaration_gets_32021()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, modern: true);
        client.DeclaresTasks = false;

        var response = await Listen(client, Unknown);

        Assert.Equal(-32021, (int?)response["error"]?["code"]);
    }

    private static Task<JsonObject> Listen(RawMcpClient client, params string[] taskIds) =>
        client.RequestAsync("subscriptions/listen", new JsonObject
        {
            ["notifications"] = new JsonObject { ["toolsListChanged"] = true, ["taskIds"] = new JsonArray([.. taskIds.Select(t => (JsonNode)t)]) },
        }, Ct);

    private static bool IsTask(JsonObject notification, string id) =>
        (string?)notification["method"] == "notifications/tasks" && (string?)notification["params"]?["taskId"] == id;

    private static async Task<JsonObject> NotificationAsync(RawMcpClient client, Func<JsonObject, bool> match)
    {
        var found = await Eventually.MatchesAsync(() => Task.FromResult(client.Notifications.FirstOrDefault(match)), n => n is not null, Ct, timeoutMs: 60_000);
        Assert.True(found is not null, "the notification never came");
        return found;
    }
}
