using System.Reflection;

namespace Farol.Tools;

/// <summary>
/// Anchor for registering every Farol prompt and resource: <c>WithPromptsFromAssembly(ToolsAssembly.Assembly)</c> and
/// <c>WithResourcesFromAssembly(ToolsAssembly.Assembly)</c>. Tools go through
/// <see cref="ToolsMcpServerBuilderExtensions.WithFarolTools"/>.
/// </summary>
public static class ToolsAssembly
{
    public static Assembly Assembly { get; } = typeof(ToolsAssembly).Assembly;
}
