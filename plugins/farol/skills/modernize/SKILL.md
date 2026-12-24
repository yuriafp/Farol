---
name: modernize
description: >
  Modernizing .NET Framework code with Farol: what is legacy, what breaks on modern .NET, the web.config mapping and a
  migration plan, in that order, then the project conversions.
---

# Modernizing .NET Framework code with Farol

Assess before changing anything:

1. `dotnet_legacy_inventory`: what is legacy and where (classic projects, packages.config, WebForms, ASMX, WCF,
   WinForms, WPF, BinaryFormatter, System.Configuration…), with counts and the files where it concentrates.
2. `dotnet_portability` (default target `net10.0`): the .NET Framework APIs that are missing or obsolete on the target,
   by technology, with locations and replacements. WinForms and WPF are checked against `-windows`, where they run.
3. `dotnet_config_inspect` on web.config/app.config: settings and connection strings with secrets masked, and the
   appsettings.json mapping. Never copy masked values back as real ones.
4. `dotnet_migration_plan`: steps bottom-up by project dependency, each with an approach, a size and file:line tasks.
   `write=true` saves `docs/modernization/assessment.md`, `plan.md` and `tasks.md` (ticked tasks survive regeneration).

Then, step by step:

- Convert project files with `dotnet_convert_project`: `kind=sdk_style` keeps the .NET Framework target,
  `kind=package_reference` moves packages.config. It previews a diff; `apply=true` writes it, restores, reloads and
  compares the project with before (same files, references and packages, no new error).
- Then change its target with `kind=target`: by default the plan's, `net48;net10.0` for a library, so what still runs
  on .NET Framework keeps using it. The new errors, by target framework, are the code left to port.
- Move settings with `dotnet_appsettings` into the new project (`project=`). It leaves secrets out and names them: give
  the user the `dotnet user-secrets` commands, never the values.
- Move code with the refactoring tools (see the `refactor` skill), and check each step with `dotnet_check`,
  `dotnet_build` and `dotnet_test` with `affectedBy='changes'`.
- Replace what `dotnet_portability` marks with a `dotnet_replace_api` entry with that tool, before the target changes:
  the new code runs on .NET Framework too. It lists the uses it leaves, with the reason.
- Upgrade a package with `dotnet_upgrade_package`: the preview lists the API the code uses that the new version removed
  or changed, and `apply=true` the new errors. `packages.config` projects get their paths and redirects changed too.
- Before calling a package API you are not certain about, read it with `dotnet_package_api` (the exact version's
  signatures and docs).

Classic .NET Framework projects need Windows with Visual Studio 2022+ or Build Tools for full fidelity;
`dotnet_workspace` says when they load with less.
