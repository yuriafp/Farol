using System.Text.Json.Nodes;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>
/// Spec 004, slice 0: what SDK 2.4.0 does with a 2026-07-28 client, which the tasks extension builds on. If an SDK
/// update changes one of these, the extension's plumbing has to change with it.
/// </summary>
public sealed class ExtensionSpikeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_sdk_keeps_listen_open_and_acknowledges_with_the_request_id_as_subscription_id()
    {
        await using var client = await RawMcpClient.StartAsync(TestPaths.ModernDirectory, Ct, modern: true);
        Assert.Equal("2026-07-28", (string?)Assert.Single((JsonArray)client.Initialized["supportedVersions"]!));

        var listen = client.RequestAsync("subscriptions/listen", new JsonObject
        {
            ["notifications"] = new JsonObject { ["toolsListChanged"] = true, ["taskIds"] = new JsonArray("0123456789abcdef0123456789abcdef") },
        }, Ct);

        JsonObject? acknowledged = null;
        for (var i = 0; i < 100 && acknowledged is null; i++)
        {
            acknowledged = client.Notifications.FirstOrDefault(n => (string?)n["method"] == "notifications/subscriptions/acknowledged");
            await Task.Delay(50, Ct);
        }

        Assert.NotNull(acknowledged);
        Assert.False(listen.IsCompleted, "subscriptions/listen stays open");
        Assert.True((bool?)acknowledged["params"]?["notifications"]?["toolsListChanged"]);
        Assert.StartsWith("r", (string?)acknowledged["params"]?["_meta"]?["io.modelcontextprotocol/subscriptionId"], StringComparison.Ordinal);
    }
}
