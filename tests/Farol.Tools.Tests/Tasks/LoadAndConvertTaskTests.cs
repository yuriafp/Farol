using System.Text.Json.Nodes;
using Farol.Core.Execution;
using Farol.Engine.Toolchain;
using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests.Tasks;

/// <summary>Spec 003, slice 3: load and convert as tasks (AC-76, AC-77).</summary>
public sealed class LoadAndConvertTaskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Load => new() { ["action"] = "load" };

    [Fact]
    public async Task AC76_a_load_task_follows_the_running_autoload_and_cancelling_it_leaves_the_load_running()
    {
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct, o => o.AutoLoad = true);

        var first = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Load, []), Ct))["task"]!["taskId"]!;
        var cancelled = await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = first }, Ct);
        var status = Text(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", new JsonObject { ["action"] = "status" }), Ct));
        var second = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Load, []), Ct))["task"]!["taskId"]!;
        var ended = await client.WaitForEndAsync(second, Ct);

        Assert.Equal("cancelled", (string?)cancelled["status"]);
        Assert.Contains("loading", status, StringComparison.Ordinal);
        Assert.Equal("completed", (string?)ended["status"]);
        Assert.Contains("loaded", Text(await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = second }, Ct)), StringComparison.Ordinal);
        Assert.Equal("cancelled", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = first }, Ct))["status"]);
    }

    [Fact]
    public async Task AC77_a_convert_task_cancelled_after_writing_started_restores_every_file_and_reloads()
    {
        using var copy = FixtureCopy.Create(TestPaths.LegacyDirectory);
        Assert.SkipUnless(
            OperatingSystem.IsWindows() && (await new ToolchainProbe(new LocalProcessRunner()).ProbeAsync(copy.Root, Ct)).PreferredVisualStudio is not null,
            "Needs Windows with Visual Studio Build Tools to load the legacy fixture.");
        var project = copy.PathOf("Legacy.Tests", "Legacy.Tests.csproj");
        var packages = copy.PathOf("Legacy.Tests", "packages.config");
        var (projectText, packagesText) = (await File.ReadAllTextAsync(project, Ct), await File.ReadAllTextAsync(packages, Ct));
        await using var client = await RawMcpClient.StartAsync(copy.Root, Ct);
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Load), Ct);
        var convert = new JsonObject { ["project"] = "Legacy.Tests", ["kind"] = "package_reference" };
        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_convert_project", (JsonObject)convert.DeepClone()), Ct);

        convert["apply"] = true;
        var id = (string)(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_convert_project", convert, []), Ct))["task"]!["taskId"]!;
        var written = await Eventually.MatchesAsync(() => Task.FromResult(!File.Exists(packages)), gone => gone, Ct, timeoutMs: 60_000);
        Assert.True(written, "the conversion never wrote its files");
        var cancelled = await client.ResultAsync("tasks/cancel", new JsonObject { ["taskId"] = id }, Ct);
        var result = await client.ResultAsync("tasks/result", new JsonObject { ["taskId"] = id }, Ct);

        Assert.Equal("cancelled", (string?)cancelled["status"]);
        Assert.Equal("cancelled", (string?)(await client.ResultAsync("tasks/get", new JsonObject { ["taskId"] = id }, Ct))["status"]);
        Assert.Contains("the project is as it was", Text(result), StringComparison.Ordinal);
        Assert.Equal(projectText, await File.ReadAllTextAsync(project, Ct));
        Assert.Equal(packagesText, await File.ReadAllTextAsync(packages, Ct));
        var status = Text(await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_workspace", Load), Ct));
        Assert.Contains("loaded", status, StringComparison.Ordinal);
    }

    private static string Text(JsonObject result) =>
        string.Join('\n', ((JsonArray)result["content"]!).OfType<JsonObject>().Select(c => (string?)c["text"]));
}
