---
name: maintain-legacy
description: >
  Changing .NET Framework code that stays on .NET Framework, with Farol: find every use (markup included) before an
  edit, check edits in seconds, build with the toolchain that works and run only the tests that reach the change.
---

# Maintaining legacy .NET code with Farol

- Map an unfamiliar solution with `dotnet_overview`; read files with `dotnet_outline` and members with `dotnet_symbol`
  instead of whole files.
- Before changing or deleting a member, run `dotnet_find_references`: WebForms markup (`OnClick="..."`), .asmx/.svc
  files and XAML event handlers reference code the compiler never sees, and grep cannot tell overloads or VB from C#.
- After each edit, `dotnet_check` lists the errors it introduced, dependent projects included, in seconds. The plugin's
  hook does this on every .cs/.vb edit and puts new errors in front of you.
- `dotnet_build` picks Visual Studio's MSBuild for classic projects (restoring packages.config), where `dotnet build`
  fails. `dotnet_test` with `affectedBy='changes'` runs only the tests that reach your edits, MSTest and vstest
  included.
- `dotnet_packages` shows resolved versions and vulnerable or deprecated packages; `dotnet_package_api` gives a
  version's exact API before you call it. `dotnet_upgrade_package` changes a version everywhere it is set, the paths and
  binding redirects of a packages.config project included, and lists the API it breaks.
- To rename, change a signature, move, extract, inline or pull up, use Farol's refactoring tools (the `refactor` skill).
- `dotnet_config_inspect` reads web.config/app.config with secrets masked; never copy masked values back.

A long build, test run or load can run as an MCP task when the client supports tasks: start it, keep working, and
fetch the result later.

Classic .NET Framework projects need Windows with Visual Studio 2022+ or Build Tools for full fidelity;
`dotnet_workspace` says when they load with less.
