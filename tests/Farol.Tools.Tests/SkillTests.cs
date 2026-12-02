using Farol.Testing;
using Farol.Tools.Features.Skills;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Farol.Tools.Tests;

/// <summary>Spec 003, slice 5: the plugin's skills served by the server (AC-82 – AC-84).</summary>
public sealed class SkillTests
{
    private static readonly string[] Skills = ["maintain-legacy", "modernize", "refactor"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string PluginSkill(string name) => Path.Combine(TestPaths.RepoRoot, "plugins", "farol", "skills", name, "SKILL.md");

    [Fact]
    public async Task AC82_the_skills_are_markdown_resources_whose_reads_return_each_file()
    {
        await using var harness = await McpHarness.StartAsync(TestPaths.ModernDirectory, Ct);

        var resources = await harness.Client.ListResourcesAsync(cancellationToken: Ct);

        Assert.Equal(Skills.Select(s => $"farol://skills/{s}"), resources.Select(r => r.Uri).Order(StringComparer.Ordinal));
        Assert.All(resources, r => Assert.Equal("text/markdown", r.MimeType));
        foreach (var name in Skills)
        {
            var read = await harness.Client.ReadResourceAsync($"farol://skills/{name}", cancellationToken: Ct);
            var content = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
            Assert.Equal(await File.ReadAllTextAsync(PluginSkill(name), Ct), content.Text);
            Assert.Equal("text/markdown", content.MimeType);
        }
    }

    [Fact]
    public async Task AC83_each_skill_prompt_returns_its_skill_without_the_front_matter()
    {
        await using var harness = await McpHarness.StartAsync(TestPaths.ModernDirectory, Ct);

        foreach (var name in Skills)
        {
            var prompt = await harness.Client.GetPromptAsync($"skill_{name.Replace('-', '_')}", cancellationToken: Ct);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(prompt.Messages).Content).Text;
            Assert.StartsWith("# ", text, StringComparison.Ordinal);
            Assert.EndsWith(text.TrimEnd(), (await File.ReadAllTextAsync(PluginSkill(name), Ct)).TrimEnd(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AC84_the_served_skills_are_the_plugin_files_byte_for_byte_and_the_plugin_ships_only_them()
    {
        Assert.Equal(Skills, Directory.GetDirectories(Path.Combine(TestPaths.RepoRoot, "plugins", "farol", "skills")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var name in Skills)
        {
            var file = await File.ReadAllBytesAsync(PluginSkill(name), Ct);
            Assert.Equal(file, System.Text.Encoding.UTF8.GetBytes(FarolSkills.Text(name)));
            Assert.Contains($"name: {name}\n", FarolSkills.Text(name).ReplaceLineEndings("\n"), StringComparison.Ordinal);
        }
    }
}
