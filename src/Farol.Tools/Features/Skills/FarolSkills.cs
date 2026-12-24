using System.Collections.Frozen;
using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Skills;

/// <summary>
/// The playbooks the Claude Code plugin ships as skills, served to every client (spec 003): as resources
/// <c>farol://skills/&lt;name&gt;</c> (the file, byte for byte) and as prompts <c>skill_&lt;name&gt;</c> (its body, without
/// the front matter). The files live once, in <c>plugins/farol/skills/&lt;name&gt;/SKILL.md</c>, and are embedded at build.
/// </summary>
public static class FarolSkills
{
    public const string Modernize = "modernize";
    public const string MaintainLegacy = "maintain-legacy";
    public const string Refactor = "refactor";

    public static IReadOnlyList<string> Names { get; } = [Modernize, MaintainLegacy, Refactor];

    private static readonly FrozenDictionary<string, string> Texts = Names.ToFrozenDictionary(name => name, Load, StringComparer.Ordinal);

    /// <summary>The skill's file as the plugin ships it.</summary>
    public static string Text(string name) => Texts[name];

    /// <summary>The skill without its front matter: what its prompt returns.</summary>
    public static string Body(string name)
    {
        var text = Text(name);
        if (!text.StartsWith("---", StringComparison.Ordinal))
        {
            return text;
        }

        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        return end < 0 ? text : text[(text.IndexOf('\n', end + 4) + 1)..].TrimStart('\r', '\n');
    }

    private static string Load(string name)
    {
        using var stream = typeof(FarolSkills).Assembly.GetManifestResourceStream($"Farol.Skills.{name}.md")
            ?? throw new InvalidOperationException($"The {name} skill is not embedded in Farol.Tools.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>The skills as MCP resources, for clients that read resources (AC-82).</summary>
[McpServerResourceType]
public sealed class SkillResources
{
    private const string Markdown = "text/markdown";

    [McpServerResource(UriTemplate = "farol://skills/modernize", Name = "skill-modernize", Title = "Skill: modernize .NET Framework code", MimeType = Markdown)]
    [Description("Playbook for modernizing .NET Framework code with Farol: inventory, portability, configuration, migration plan, then project conversions.")]
    public static string Modernize() => FarolSkills.Text(FarolSkills.Modernize);

    [McpServerResource(UriTemplate = "farol://skills/maintain-legacy", Name = "skill-maintain-legacy", Title = "Skill: maintain legacy .NET code", MimeType = Markdown)]
    [Description("Playbook for changing .NET Framework code that stays on .NET Framework: find every use, check edits, build and test what changed.")]
    public static string MaintainLegacy() => FarolSkills.Text(FarolSkills.MaintainLegacy);

    [McpServerResource(UriTemplate = "farol://skills/refactor", Name = "skill-refactor", Title = "Skill: refactor C# and VB", MimeType = Markdown)]
    [Description("Playbook for Farol's refactoring tools: rename, change a signature, move a type, extract or inline a method, introduce a variable or parameter, extract an interface, pull members up, previewed and checked.")]
    public static string Refactor() => FarolSkills.Text(FarolSkills.Refactor);
}

/// <summary>The skills as MCP prompts, for clients that offer prompts as commands (AC-83).</summary>
[McpServerPromptType]
public sealed class SkillPrompts
{
    [McpServerPrompt(Name = "skill_modernize", Title = "Skill: modernize .NET Framework code")]
    [Description("Load the playbook for modernizing .NET Framework code with Farol.")]
    public static string Modernize() => FarolSkills.Body(FarolSkills.Modernize);

    [McpServerPrompt(Name = "skill_maintain_legacy", Title = "Skill: maintain legacy .NET code")]
    [Description("Load the playbook for changing .NET Framework code that stays on .NET Framework.")]
    public static string MaintainLegacy() => FarolSkills.Body(FarolSkills.MaintainLegacy);

    [McpServerPrompt(Name = "skill_refactor", Title = "Skill: refactor C# and VB")]
    [Description("Load the playbook for Farol's refactoring tools.")]
    public static string Refactor() => FarolSkills.Body(FarolSkills.Refactor);
}
