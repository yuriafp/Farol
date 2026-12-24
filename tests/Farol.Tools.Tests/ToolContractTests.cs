using Farol.Testing;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Conventions every tool must keep: agents and gateways depend on them.</summary>
public sealed class ToolContractTests
{
    [Fact]
    public async Task Every_tool_is_prefixed_annotated_and_mirrors_the_workspace_into_a_header()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await McpHarness.StartAsync(TestPaths.ModernDirectory, ct);

        var tools = await harness.Client.ListToolsAsync(cancellationToken: ct);

        Assert.Contains(tools, t => t.Name == "dotnet_workspace");
        Assert.Contains(tools, t => t.Name == "dotnet_overview");
        Assert.True(tools.Single(t => t.Name == "dotnet_check").ProtocolTool.Annotations?.ReadOnlyHint);
        var codeActions = tools.Single(t => t.Name == "dotnet_code_actions").ProtocolTool.Annotations;
        Assert.False(codeActions?.ReadOnlyHint);
        Assert.True(codeActions?.DestructiveHint);
        Assert.All(tools.Where(t => t.Name is "dotnet_build" or "dotnet_test"), t => Assert.False(t.ProtocolTool.Annotations?.ReadOnlyHint));
        Assert.All(tools.Where(t => t.Name is "dotnet_packages" or "dotnet_package_api"), t =>
        {
            Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.True(t.ProtocolTool.Annotations?.OpenWorldHint);
        });
        Assert.Equal(2, tools.Count(t => t.Name is "dotnet_packages" or "dotnet_package_api"));
        var migrationPlan = tools.Single(t => t.Name == "dotnet_migration_plan").ProtocolTool.Annotations;
        Assert.False(migrationPlan?.ReadOnlyHint);
        Assert.True(migrationPlan?.DestructiveHint);
        Assert.All(tools.Where(t => t.Name is "dotnet_legacy_inventory" or "dotnet_config_inspect" or "dotnet_portability"), t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
        Assert.All(tools.Where(t => t.Name is "dotnet_rename" or "dotnet_change_signature" or "dotnet_move_type" or "dotnet_extract_method" or "dotnet_inline_method" or "dotnet_introduce" or "dotnet_extract_interface" or "dotnet_pull_members_up"), t =>
        {
            Assert.False(t.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.False(t.ProtocolTool.Annotations?.DestructiveHint);
            Assert.False(t.ProtocolTool.Annotations?.IdempotentHint);
        });
        Assert.Equal(8, tools.Count(t => t.Name is "dotnet_rename" or "dotnet_change_signature" or "dotnet_move_type" or "dotnet_extract_method" or "dotnet_inline_method" or "dotnet_introduce" or "dotnet_extract_interface" or "dotnet_pull_members_up"));
        var convert = tools.Single(t => t.Name == "dotnet_convert_project").ProtocolTool.Annotations;
        Assert.False(convert?.ReadOnlyHint);
        Assert.True(convert?.DestructiveHint);
        Assert.True(convert?.OpenWorldHint);
        Assert.Equal(30, tools.Count);

        // Spec 006, AC-136: a new refactoring tool's description is no longer than dotnet_rename's.
        var rename = tools.Single(t => t.Name == "dotnet_rename").Description.Length;
        Assert.All(tools.Where(t => t.Name is "dotnet_inline_method" or "dotnet_introduce" or "dotnet_extract_interface" or "dotnet_pull_members_up" or "dotnet_appsettings" or "dotnet_upgrade_package" or "dotnet_replace_api"), t => Assert.True(t.Description.Length <= rename, $"{t.Name}: {t.Description.Length} > {rename}"));
        Assert.All(tools, tool =>
        {
            Assert.StartsWith("dotnet_", tool.Name, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.NotNull(tool.ProtocolTool.Annotations?.ReadOnlyHint);
            var workspace = tool.JsonSchema.GetProperty("properties").GetProperty("workspace");
            Assert.Equal("Workspace", workspace.GetProperty("x-mcp-header").GetString());

            // One primitive type: clients over HTTP drop a tool whose header argument also allows null (spec 006).
            Assert.Equal("string", workspace.GetProperty("type").ToString());
        });
    }

    [Fact]
    public async Task A_missing_argument_or_one_of_the_wrong_type_is_an_error_that_names_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await McpHarness.StartAsync(TestPaths.ModernDirectory, ct);
        using var nested = System.Text.Json.JsonDocument.Parse("""{ "a": { "b": [1, 2] } }""");

        var wrongType = await harness.CallAsync("dotnet_outline", new() { ["path"] = nested.RootElement.Clone() }, ct);
        var wrongNumber = await harness.CallAsync("dotnet_outline", new() { ["path"] = "src/A.cs", ["maxTokens"] = "many" }, ct);
        var missing = await harness.CallAsync("dotnet_symbol", new() { ["name"] = "PriceCalculator" }, ct);
        var fraction = await harness.CallAsync("dotnet_call_hierarchy", new() { ["symbol"] = "PriceCalculator.Total", ["depth"] = 2.5 }, ct);

        // What the SDK binds still reaches the tool: a number written as a string, and null for an optional argument.
        var numberAsString = await harness.CallAsync("dotnet_find_symbols", new() { ["query"] = "PriceCalculator", ["maxTokens"] = "500" }, ct);
        var nullFormat = await harness.CallAsync("dotnet_check", new() { ["format"] = null }, ct);
        var badWorkspace = await harness.CallAsync("dotnet_overview", new() { ["workspace"] = "Modern\0.slnx" }, ct);

        Assert.True(wrongType.IsError);
        Assert.Equal("'path' takes a string, not an object. Pass each argument with the type the tool's input schema gives.", wrongType.Text);
        Assert.True(wrongNumber.IsError);
        Assert.StartsWith("'maxTokens' takes a whole number, not a string.", wrongNumber.Text, StringComparison.Ordinal);
        Assert.True(missing.IsError);
        Assert.Equal("dotnet_symbol needs 'symbol'; it does not take 'name'.", missing.Text);
        Assert.True(fraction.IsError);
        Assert.StartsWith("'depth' takes a whole number, not 2.5.", fraction.Text, StringComparison.Ordinal);
        Assert.False(numberAsString.IsError, numberAsString.Text);
        Assert.Contains("PriceCalculator", numberAsString.Text, StringComparison.Ordinal);
        Assert.False(nullFormat.IsError, nullFormat.Text);
        Assert.True(badWorkspace.IsError);
        Assert.Contains("Workspace 'Modern\\0.slnx' contains a null character.", badWorkspace.Text, StringComparison.Ordinal);
    }
}
