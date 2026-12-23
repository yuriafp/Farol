namespace Farol.Host;

/// <summary>Sent to clients at connection time; most agents inject it into their system prompt, so keep it short.</summary>
internal static class ServerInstructions
{
    public const string Text = """
        Farol answers from the C# and VB compiler, for .NET Framework (classic projects, packages.config, WebForms, WCF, WinForms, WPF) and modern .NET solutions.
        - Who uses, calls or implements a symbol, and where it is declared: dotnet_find_references, dotnet_call_hierarchy, dotnet_hierarchy and dotnet_find_symbols resolve overloads and same-named members, cover VB, every target framework and WebForms/XAML markup, and skip comments and strings, which grep cannot.
        - Change code with these tools instead of by hand, even for a handful of uses: dotnet_rename, dotnet_change_signature and dotnet_move_type (every C#, VB and markup use in one call), dotnet_extract_method, dotnet_inline_method, dotnet_introduce (an expression into a variable or parameter), dotnet_extract_interface, dotnet_pull_members_up (to a base type). Each previews the diff; apply=true writes it and checks the result.
        - Modernize with dotnet_convert_project (SDK-style, PackageReference, other target frameworks), dotnet_appsettings (web.config to appsettings.json, secrets left out), dotnet_upgrade_package (and the API it breaks) and dotnet_replace_api (obsolete cryptography types).
        - When your edits are done, one dotnet_check lists the errors they introduced, dependent projects included, in seconds rather than a build.
        - dotnet_overview maps an unfamiliar solution; dotnet_outline and dotnet_symbol show a file's members or one member's code without reading whole files; dotnet_package_api gives a package version's exact API.
        - Playbooks for modernizing .NET Framework code, maintaining legacy code and refactoring: the resources farol://skills/modernize, farol://skills/maintain-legacy and farol://skills/refactor, or the prompts skill_modernize, skill_maintain_legacy and skill_refactor.
        - Symbols: a name, Type.Member, an id from a result, path:line, or path:code. Paths are relative to the root, as responses write them, or to the workspace's folder.
        """;

    private const string ReadOnlyNote = "\n- This server runs read-only: dotnet_code_actions and the refactoring tools (dotnet_rename, dotnet_change_signature, dotnet_move_type, dotnet_extract_method, dotnet_inline_method, dotnet_introduce, dotnet_extract_interface, dotnet_pull_members_up), dotnet_convert_project, dotnet_appsettings, dotnet_upgrade_package and dotnet_replace_api return diffs but cannot apply them, dotnet_migration_plan cannot write its documents, and dotnet_build and dotnet_test are refused.";

    private const string OfflineNote = "\n- This server runs offline: dotnet_packages does not ask the feeds, and dotnet_package_api and dotnet_upgrade_package use only packages already in the local NuGet caches.";

    public static string For(bool readOnly, bool offline) => Text + (readOnly ? ReadOnlyNote : string.Empty) + (offline ? OfflineNote : string.Empty);
}
