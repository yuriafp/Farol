# Farol.Mcp

<!-- mcp-name: io.github.yuriafp/farol -->

Farol is an open-source [Model Context Protocol](https://modelcontextprotocol.io) server that gives AI coding agents (Claude Code, GitHub Copilot, Cursor, Codex) compiler-accurate understanding of C# and VB.NET solutions, including legacy .NET Framework ones: classic `.csproj`/`.vbproj`, `packages.config`, WebForms, WCF, ASMX, WinForms and WPF.

**Status:** 0.7.0 adds four refactorings (inline a method, introduce a variable or parameter, extract an interface, pull members up) and four ways to modernize code (retarget a project, write `appsettings.json` from a config file, upgrade a package, replace obsolete APIs). 0.6.0 answers with counts and groups first when a result does not fit, takes symbols and code by their text (`path:code`), and gives a session's first answers sooner. It runs build, test, workspace load, project conversion and package upgrade as MCP tasks in both forms: the tasks extension of MCP 2026-07-28, where a call that outlasts `Farol:TaskAfterSeconds` becomes a task, and the tasks of specification 2025-11-25 for clients that ask. Phase 3 serves the playbook as three skills (`modernize`, `maintain-legacy`, `refactor`) through resources and prompts. Phase 2 added refactorings, project conversion, analyzers in `dotnet_check`, loads without Visual Studio and a persistent index.

## Run it

With the .NET 10 SDK installed, any MCP client can start Farol from NuGet with `dnx`; it discovers the solution in the client's working directory:

```json
{
  "servers": {
    "farol": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["dnx", "Farol.Mcp@0.7.0", "--yes"]
    }
  }
}
```

Claude Code users can install the Farol plugin instead (server, usage skill and a hook that checks every C#/VB edit): `/plugin marketplace add yuriafp/Farol`, then `/plugin install farol@farol`.

Classic .NET Framework projects need Windows with Visual Studio 2022+ or Build Tools for full fidelity.

## What it does

- **Workspace:** `dotnet_overview`, `dotnet_workspace`: a one-call map of the solution and the build command that works.
- **Navigation:** `dotnet_find_symbols`, `dotnet_symbol`, `dotnet_find_references`, `dotnet_hierarchy`, `dotnet_call_hierarchy`, `dotnet_outline`, across C#, VB and every target framework, including WebForms, .asmx/.svc and XAML references.
- **Verify:** `dotnet_check` (only the errors your edits introduced, in about a second) and `dotnet_code_actions` (the compiler's fixes and refactorings, as diffs).
- **Refactoring:** `dotnet_rename`, `dotnet_change_signature`, `dotnet_move_type`, `dotnet_extract_method`, `dotnet_inline_method`, `dotnet_introduce`, `dotnet_extract_interface`, `dotnet_pull_members_up` and `dotnet_convert_project`, as diffs you preview before they are written.
- **Build and test:** `dotnet_build` (the toolchain that works, errors from the binary log) and `dotnet_test` (only the tests your edits reach).
- **Packages:** `dotnet_packages` (resolved versions, vulnerable and deprecated packages), `dotnet_package_api` (the exact API of a package version) and `dotnet_upgrade_package` (a version change, with the API it breaks).
- **Modernization:** `dotnet_legacy_inventory`, `dotnet_portability`, `dotnet_config_inspect`, `dotnet_migration_plan`, `dotnet_appsettings` and `dotnet_replace_api`.

Options, which go after `--` in the `dnx` arguments: `--read-only` refuses writing files, building and running tests; `--offline` never touches the network; `--workspace <path>` picks the solution; `--usage-log` keeps a usage log on the machine, which `--usage-report` sums up; `--help` lists them all.

Documentation, source and issues: [github.com/yuriafp/Farol](https://github.com/yuriafp/Farol). License: MIT.
