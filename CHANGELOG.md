# Changelog

All notable changes to Farol are recorded in this file. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added

- `--http` serves MCP over Streamable HTTP instead of stdio, on this machine's loopback addresses only: one server that
  stays up for several clients and sessions. Clients send a token, which Farol generates into a file only the user can
  read, or takes from `Farol__HttpToken`. `--http-port` sets the port (7400; `0` picks a free one and writes its URL to a
  file). Builds and tests run as MCP tasks over it too.

### Changed

- The schema of every tool's `workspace` argument is a plain string, where it was a string or null: over HTTP, protocol
  2026-07-28 has clients drop a tool that mirrors any other type into a header. It is still optional, and Farol still
  takes a null as its absence.

## [0.7.0] - 2026-12-24

The second release of [spec 006](docs/specs/006-phase-6.md): four more refactorings, and four steps of a modernization
done by a tool: target frameworks, `appsettings.json`, package versions and obsolete APIs.

### Added

- Four refactoring tools, each with a preview, `apply=true` and a check of what changed:
  - `dotnet_inline_method` puts a method's body in the place of its calls and removes it, or inlines one call;
  - `dotnet_introduce` turns an expression, given as `text`, into a local variable or a parameter; with `overload=true`
    the old signature stays as an overload;
  - `dotnet_extract_interface` writes an interface with a type's public instance members to a new file, and implements it;
  - `dotnet_pull_members_up` moves members to a base class or interface, or to a new base class (C# only).
- `dotnet_convert_project` takes `kind=target`: it sets the target frameworks of an SDK-style project, restores, reloads,
  and lists the new errors by framework.
- `dotnet_appsettings` writes `appsettings.json` from a `web.config` or `app.config`, and `appsettings.<Name>.json` from
  its transforms. A value it takes for a secret is left empty and listed for user secrets. The config file never changes.
- `dotnet_upgrade_package` changes a package's version where it is set (`PackageReference`, `Directory.Packages.props`, or
  `packages.config` with the project's paths and the binding redirects), and lists the new errors and the API the code
  uses that changed. It runs as an MCP task too.
- `dotnet_replace_api` replaces uses of obsolete .NET APIs whose replacement is direct, from a catalog that starts with the
  cryptography classes of SYSLIB0021 and SYSLIB0023, and lists the uses it leaves.

### Changed

- A new file that `dotnet_move_type` writes takes the style of the file the type comes from: the comment at its top (with
  the file's name changed, where it has it), usings inside the namespace, and blank lines between groups of usings.
- `dotnet_legacy_inventory` and `dotnet_portability` mark the uses `dotnet_replace_api` can replace, the migration plan's
  tasks name the tool that does each, and the `upgrade_package` prompt uses `dotnet_upgrade_package`.
- The instructions the server sends are shorter and name the new tools.

### Fixed

- `dotnet_config_inspect` masks more secrets: the user and password in a URL, a `sig=` in a query string, and `Bearer` and
  `Basic` values. An error about malformed XML gives the position and no longer quotes the file.
- On Linux and macOS, a server with more than one solution open no longer fails a call now and then with "An error
  occurred" ("database table is locked"). Roslyn's caches of the solutions shared one in-memory database there; now
  only the first solution keeps such a cache.
- A file that several target frameworks or projects compile is read in each one's C# or VB version. Roslyn's workspace
  shared one reading of it, so code only one version accepts gave false errors in the other, or hid real ones.
- `dotnet_change_signature` takes a whole `<param>` element as `doc` too, instead of nesting it in the one it writes.

## [0.6.0] - 2026-12-22

The first release of [spec 006](docs/specs/006-phase-6.md): leaner answers, code and symbols given by their text, and
sooner first answers.

### Added

- Symbols can be given as `path:code`: code copied from the file that starts with the name and occurs once in it, in the
  eight tools that take a symbol. Text that is missing, repeated, or inside a comment or a string is refused with the
  reason.
- `dotnet_code_actions` takes `text` instead of `line` and `column`; `startLine` picks one of several matches.
- `offset` in `dotnet_workspace`, for the rest of the load issues, and for the rest of the diff in the
  refactoring tools and `dotnet_convert_project`.
- `dotnet_change_signature` takes a `doc` for a new parameter and writes it as its `<param>` line wherever the
  declaration, its overrides and implementations document their parameters. Without it, the response says it is missing.

### Changed

- An answer that does not fit the token budget leads with what it would cut. `dotnet_workspace` groups load issues by
  message, with counts and example projects; `dotnet_check` counts new diagnostics by id and file, and
  `dotnet_find_references` references by project and file; the previews of the refactoring tools list the files and
  their changed lines, then page through the diff by whole files. `apply=true` still writes all of it. An answer that
  fits is as before, and the structured output carries the same counts.
- The first answers of a session come sooner. Farol runs without .NET's dynamic PGO, whose counters slowed Roslyn's
  first run: on Umbraco and DNN Platform the first `dotnet_rename` preview comes 20 to 35% sooner after the server
  starts. `DOTNET_TieredPGO=1` in the client's configuration turns it back on.
- `dotnet_rename` looks its references up while the rename is computed, and checks them without running the source
  generators again. On a warm server it is still over the 5 s I aim for on Umbraco, up to 7.6 s on a 4-core machine, and
  was in one run of five on DNN Platform. Most of it is Roslyn's own rename.

### Fixed

- `dotnet_rename` no longer refuses a symbol that a source generator's output uses, `dotnet_move_type` no longer fails on
  one, and `dotnet_change_signature` no longer tries to edit that output. The generator writes it again, and the response
  says how many uses were left to it. In a solution loaded from a binary log, that output is a
  file like any other, as before.
- `dotnet_check` runs the source generators again in the projects whose generated code uses a declaration that changed, and
  checks what they write now. Before, an error there was not reported when no other file had it.
- A symbol that only a source generator's output declares is found by its name.
- `dotnet_change_signature` drops the `<param>` of a removed parameter and reorders the others with the parameters.
- `dotnet_move_type` gives a file only the usings (`Imports` in Visual Basic) the moved type uses there, instead of
  every using of its old file. They all stay when the moved code has errors or an `#if` part no target framework
  compiles, since what it needs is then unknown.
- `dotnet_move_type` no longer leaves a blank line at the start of a file that ends up without usings.

### Known limits

- VS Code is not validated yet: `docs/smoke-tests.md` has the checks, which a person runs.

## [0.5.0] - 2026-12-18

Phase 5 of [spec 005](docs/specs/005-refactoring-adoption.md): refactoring tools the agent chooses, and a harder eval set
to measure them. The results are in [evals/results/2026-12-18-refactoring-set-haiku.md](evals/results/2026-12-18-refactoring-set-haiku.md).

### Added

- `dotnet_extract_method` takes the code to extract as `text`, copied from the file, as an alternative to `startLine`
  and `endLine`, and extracts an expression as well as whole statements, in C# and VB. Whitespace and line breaks may
  differ from the file; a text found more than once is refused with the lines of each match, and one in a comment, in a
  string or cut through an expression is refused by name.
- An eval set of 10 refactoring tasks on DNN Platform and Umbraco, chosen from 17 validated candidates (eShop
  included) by a calibration round, and a summary table of the tool each Farol run chose.

### Changed

- The server instructions say the refactoring tools are worth calling even for a handful of uses, that
  `dotnet_extract_method` takes the code as text, and that `dotnet_convert_project` compares the project before and
  after. The `refactor` playbook describes the text form.
- The preview of `dotnet_convert_project` says what each removed property or item was and why the build does not
  change, and what `apply=true` compares.
- `dotnet_change_signature` notes a Visual Basic call only when the new value does not read as the same Visual Basic
  expression.

### Fixed

- `dotnet_convert_project` keeps a classic project's `DebugType` of `full` or `pdbonly`, and keeps its reference set:
  when the SDK would add framework assemblies the classic project did not reference, it turns the implicit references
  off and keeps the project's own.
- `dotnet_move_type` keeps the usings a file writes inside its namespace block there, instead of copying them above
  the file header, and drops a using of the type's new namespace.
- `dotnet_extract_method` places the new method among the type's methods, not between its fields or properties, so
  member order rules (StyleCop SA1201) still pass.
- `dotnet_change_signature` keeps the `?` of a new parameter of a nullable reference type.

### Known limits

- In the eval rounds, the agent chose `dotnet_rename`, `dotnet_move_type` and `dotnet_convert_project` in nearly every
  task made for them, and spent 40% fewer tokens than grep + build. It did not choose `dotnet_extract_method`, nor
  `dotnet_change_signature` when the callers fit in one search: on such small edits it edits by hand.

## [0.4.0] - 2026-12-14

Phase 4 of [spec 004](docs/specs/004-tasks-extension.md): the tasks extension of MCP 2026-07-28, next to the tasks of
2025-11-25, and the review fixes below.

### Added

- The tasks extension of MCP 2026-07-28 (`io.modelcontextprotocol/tasks`), announced in `server/discover`. For a client
  that declares it on its `tools/call`, `dotnet_build`, `dotnet_test`, `dotnet_workspace` (`action=load`) and
  `dotnet_convert_project` answer synchronously when they end within `Farol:TaskAfterSeconds` (default 2 s, counted
  from the call's admission) and with a task otherwise. The client follows the task with `tasks/get`, which carries
  the result or the error once the task ends, stops it with `tasks/cancel`, and can listen for `notifications/tasks`
  through `subscriptions/listen`. A cancel of the original request stops a call that has not become a task.
- `Farol:TaskAfterSeconds` (0 to 3600) sets that threshold.
- The benchmarks time an extension task beyond the threshold, `tasks/get`, and the extra time a short call takes when
  it declares the extension.

### Changed

- A build or test that waits for another build or test of the same workspace reports "waiting for another build or test
  run" in its progress.
- The 2025-11-25 tasks are unchanged and still served to clients that ask with `task` on the call.

### Security

- `dotnet_build` and `dotnet_test` refuse a `configuration` that is not a plain name (letters, digits, `.`, `_`, `-`,
  at most 64 characters), so it can no longer carry extra MSBuild properties.
- Loading a workspace with MSBuild, or with the heuristic loader, leaves out source files outside the root and
  `Farol:TrustedPaths`, as the binlog loader already did, and says so in the load issues.
- On macOS, a case-sensitive volume is compared case-sensitively by the path sandbox.

### Fixed

- A code action that fails to write one of its files puts back the files it already wrote, and a cancelled one does
  too.
- Cancelling `dotnet_convert_project` puts the files back byte for byte, whatever their encoding, and the comparison
  after a conversion waits for a reload that reads the converted files.
- A reload no longer disposes the workspace that calls still running are using.
- The preview cache drops the oldest preview instead of all of them when it is full.
- A call that did not become a task can no longer send a late answer under an id the client never used, and a task's
  internal request id is no longer derived from its task id.
- A build or test refused because a cancelled task still holds the workspace says the task is stopping; a call whose
  turn comes after a task claimed the workspace is refused instead of running ahead of it.
- `tasks/list` pages by creation order, so a task created between pages does not repeat an item.
- Process output is capped at 4 million characters per stream, keeping its start and end; stopping a process that
  already exited no longer throws.
- The class fallback of a long test filter handles names with dots in NUnit parameters and names without a class.

### Changed

- The README says that `--read-only` still runs a workspace's build logic when it loads it.

## [0.3.0] - 2026-12-02

Phase 3 of [spec 003](docs/specs/003-phase-3.md): MCP tasks for long operations, and skills served by the server.

### Added

- MCP tasks (specification 2025-11-25, experimental): `dotnet_build`, `dotnet_test`, `dotnet_workspace` and
  `dotnet_convert_project` declare `execution.taskSupport: "optional"`, and a client that sends `task` with the call
  gets a task at once, then follows it with `tasks/get`, `tasks/list`, `tasks/result`, `tasks/cancel` and
  `notifications/tasks/status`. An ended task keeps its result in memory for `Farol:TaskRetentionMinutes` (default 60)
  or the client's shorter `ttl`; `Farol:Tasks=false` turns tasks off. Calls without `task` behave as before.
  - A task's status message is the tool's last progress message; `tasks/cancel` stops a build or test run with its
    process tree, as cancelling the call does.
  - A call refused by its checks (arguments, `--read-only`) gets the answer it gets without `task`, and no task.
  - While a build, test or convert task holds a workspace, another build or test of it, task or not, is refused with
    `conflict` naming the task, instead of waiting behind it; synchronous calls still wait for each other.
  - A load task joins a load already running (the autoload's, for one) and reports its evaluation steps; cancelling it
    leaves the load running.
  - A convert with `apply=true` cancelled after it started writing puts every file back as it was and reloads the
    workspace, task or not; `tasks/result` says so, and names any file it could not restore. While a conversion writes, a
    build or test task of the workspace is refused with `conflict`.

- Skills from the server: the plugin's playbook is now three skills, `modernize`, `maintain-legacy` and `refactor`,
  and the server serves the same files to every client, as `text/markdown` resources `farol://skills/<name>` and as
  the prompts `skill_modernize`, `skill_maintain_legacy` and `skill_refactor`. The four earlier prompts are unchanged.

### Changed

- The plugin's `farol` skill is split into the three skills above; the server instructions point at them.
- The server instructions name the refactoring tools and `dotnet_convert_project`, and when to use them; the migration
  plan's conversion tasks and the plugin's playbook point at them. In evals, the agent now moves types and converts
  packages.config through Farol in every run where those tools fit ([results](evals/results/2026-11-30-refactoring-adoption-haiku.md)).

## [0.2.0] - 2026-11-30

Phase 2 of [spec 002](docs/specs/002-phase-2.md): refactorings, project conversion, analyzers, loads without Visual
Studio, a persistent index and structured output.

### Added

- Five tools, 23 in all. Each previews a unified diff; `apply=true` writes it (refused under `--read-only`, and refused
  with `conflict` when a file changed since the preview) and returns a fresh `dotnet_check`:
  - `dotnet_rename`: a type, member, parameter or local in every C# and VB file and in WebForms and XAML markup,
    with the file named after a type (and its markup and project items); refuses a name that clashes or rebinds.
  - `dotnet_change_signature`: reorders, removes and adds parameters, updating every call in C# and VB.
  - `dotnet_move_type`: a type to its own file, another namespace or both, with the `using`/`Imports` its users need.
  - `dotnet_extract_method`: whole statements into a new method, through Roslyn's extract method.
  - `dotnet_convert_project`: a classic project to SDK-style with the same .NET Framework target (`sdk_style`), or
    packages.config to PackageReference (`package_reference`); restores, reloads and compares the project before and
    after.
- `dotnet_check` runs the projects' analyzers (CA and IDE rules, NuGet analyzers) on the edited files (the file or the
  project with `scope=file|project`) with `analyzers=true` or `Farol:CheckAnalyzers`, as the build would report them, under a time limit, and says how long they took; the plugin's
  hook reports them when the option is on.
- Loads without Visual Studio: where no MSBuild can evaluate .NET Framework projects (Linux, or the .NET SDK alone),
  a heuristic loader reads the project files, packages and markup, with reference assemblies from
  `Microsoft.NETFramework.ReferenceAssemblies`; answers say the load is heuristic, `dotnet_check` works, build and test
  need MSBuild. A `.binlog` named as the workspace (or `Farol:Binlog`) loads from the compiler calls it recorded.
- A persistent index of each workspace (SQLite, under `Farol/index` in the local application data folder), written
  after the load and kept up to date in the background. At the next start, navigation and `dotnet_overview` answer from
  it while the load runs, saying when it was written and which files changed since. `Farol:Index=false` turns it off;
  `Farol:IndexDirectory` moves it; an index unused for 30 days is deleted.
- Every tool declares an `outputSchema` and returns `structuredContent` built from the same results as its text.
- The MCP Registry lists Farol as `io.github.yuriafp/farol`, published by a workflow when a GitHub release is published.

### Changed

- The benchmarks also time `dotnet_check` with analyzers and a server's start to its first answer from the index; CI
  runs the suite on Linux too, with the legacy fixtures loaded heuristically, and smoke-tests the package there.

## [0.1.1] - 2026-11-17

### Changed

- The edit hook waits for a workspace load that is done within 20 seconds of its start, then answers with the check of
  the edit, so the first edits on a small solution are checked as they are made. A longer load still gets the note that
  the edit is checked once the load is done; since the wait counts from the load's start, later edits during that load
  are not held. `Farol:HookLoadWaitSeconds` sets the wait, up to 30 seconds; `0` never waits.

## [0.1.0] - 2026-11-17

The first release that is not an alpha: Phase 1, the MVP of [spec 001](docs/specs/001-mvp.md), is done.

### Changed

- Farol runs the compiler of .NET 11 (Microsoft.CodeAnalysis 5.12). The analyzers and source generators of the .NET 11
  SDK, such as the Razor generator, now run inside Farol from the SDK the solution builds with: they no longer come from
  an older installed SDK, and on a machine with only the .NET 11 SDK their projects no longer miss their code.

## [0.1.0-alpha.6] - 2026-10-30

### Fixed

- An edit made while the workspace loads is no longer lost. The load could read the file already edited and take the
  edit into its baseline, so no later check reported it. A C# or VB file that Farol hears of before the load is done
  (the hook's `edited`, or a `path`), or whose time on disk is later than the load's start, is now kept out of the
  baseline: the next `dotnet_check` that covers it, once the load is done, lists all of its errors and warnings as new
  and says that Farol did not see the file before the change, so some may be older. The hook still does not wait for
  the load; during it, the hook tells the agent, as added context, that the edit is checked once the load is done.

## [0.1.0-alpha.5] - 2026-10-26

Changes from two weeks of real use ([results](docs/real-use/2026-10-23.md), [investigation](docs/real-use/2026-10-25-investigation.md)).

### Changed

- A call about a file (the hook's `edited`, a `path`, or a `path:line` symbol) without `workspace`, in a root that holds
  no single solution, uses the workspace in use whose folder holds the file, else the solution nearest above the file.
  Started in a folder of repositories, the plugin's edit hook now checks each edit against its own solution.
- When the hook still cannot pick a solution, its first answer in a server tells the agent how to name one, as added
  context: Claude Code never shows an agent a hook's error. Edits to files that are not C# or VB, or that are outside
  the trusted directories, are passed over before a solution is picked.
- `dotnet_workspace` status, while a load runs, says that the other tools wait for the load, and how long the last load
  of that workspace in the same server took. Told only to call again, an agent went back to grep.

### Fixed

- Farol no longer holds the files of analyzers and source generators, nor of the libraries they use: it loads copies
  of them, under the temp directory, so a solution that builds its own generators can rebuild them while Farol runs. A
  later server removes the copies once the process that made them has exited. Analyzers that cannot be copied, such as
  ones a build is writing, load from their own files, and a load issue says so.
- An analyzer or source generator built for a newer compiler than Farol runs no longer fails without a word. When it
  comes with the .NET SDK and no `global.json` pins the SDK, Farol takes it from the newest installed SDK whose
  compiler it runs, and a load issue says so: on a .NET 11 preview SDK, the Razor generator did not run, and Blazor
  solutions loaded with hundreds of errors that a build does not have. Otherwise a load issue names the analyzer, the
  compiler version it needs and the projects missing its code, and says how to fix it.

### Security

- `System.Security.Cryptography.Pkcs`, which NuGet's libraries bring in at 8.0.1, is raised to 10.0.13, which fixes two
  denial-of-service advisories (GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7).

## [0.1.0-alpha.4] - 2026-10-13

### Changed

- A call without `workspace` uses the workspace already in use when the root holds no single solution, as when a
  client starts Farol in a folder of repositories: name the solution once, then leave it out.
- A relative path that names nothing under the root resolves from the workspace's folder, so paths written from the
  solution's folder work when the solution is not in the root. Paths still have to be inside the trusted directories.
- The tools that take a `symbol` find types from packages and the framework by name (`JsonConvert`,
  `System.Text.StringBuilder`), and their members by a name qualified with the type (`StringBuilder.Capacity`). Before,
  only the documentation comment ID found them. `dotnet_outline` of such a type is an `invalid_argument` error, since it
  has no source, and `dotnet_hierarchy` lists derived types, implementations and overrides from the workspace's code
  only, not the hundreds an interface such as `IDisposable` has in the framework.
- `dotnet_check` with a `path` reads that file first, as it does with `edited`, so a file created a moment ago is checked
  instead of refused. A file its project leaves out (`bin`, `obj`, `Compile Remove`) stays out.
- The descriptions of path parameters and the server instructions say paths are relative to the root, as responses
  write them, instead of to "the workspace root".

### Fixed

- The server no longer fails at startup when its root holds folders it may not list, as a drive or a user profile does:
  finding the workspace passes over them, and preloading it no longer delays the start.
- Editing a file its project leaves out (`Compile Remove`) no longer adds it to the workspace, and a new file still held
  by the program writing it is read again on the next call instead of dropped.
- A `workspace` folder with several solutions, or none, gets an error that writes them relative to the root, so they
  can be passed back as written, and no longer writes the folder's absolute path.
- An empty `query`, `symbol` or `path` is an `invalid_argument` error that says what to pass. Before, it was an error
  with no code or hint.
- `dotnet_find_symbols` with an unknown `project` lists the projects. Before, it answered that no declarations match.
- A path the workspace does not compile is named as given (`dotnet_check` named only the file), and the error says
  whether there is no such file, it is a folder, it is not C# or VB, or its project leaves it out, without writing an
  absolute path.
- A `path:line` position on a drive whose letter starts a documentation comment ID, such as `F:\src\A.cs:12`, is read as
  a position.
- `dotnet_config_inspect` with a relative path and no workspace to resolve it from reports why there is none, instead of
  a missing file.
- Two Farol processes building or testing the same workspace, as two clients on one repository do, no longer fail with
  an unexpected error: the second waits for the first and says so in its progress. After the build and test timeouts
  it stops waiting with a `conflict` error.
- A call made while the workspace reloads no longer fails with "failed to load" and no reason: it waits for the reload.
- A path or `workspace` with a null character, or too long to be a path, is an `invalid_argument` error that quotes
  only its start. Before, it was an unexpected error, and the server's log echoed the whole argument.
- An argument of the wrong JSON type (an object where a string goes) or a missing required argument is an
  `invalid_argument` error that names it. Before, the answer was "An error occurred invoking" with no detail.

## [0.1.0-alpha.3] - 2026-10-09

### Added

- An opt-in usage log that stays on the machine: `--usage-log`, or `Farol__UsageLog=true` in the environment. It keeps
  one JSON line per session, workspace load and warm-up, and tool call, with durations, outcomes and error codes, and
  never code, arguments, paths or names: a solution appears as a hash of its file name. `Farol:UsageLogDirectory` sets
  where it goes, and files older than 30 days are deleted.
- `--usage-report [--days N]` sums the usage log up: the days with use, each tool's calls, errors and p50/p95
  durations, the errors by code and the loads per solution.

## [0.1.0-alpha.2] - 2026-10-08

### Added

- `--help` (also `-h`, `-?` and `/?`) prints the version, how an MCP client starts Farol and every option, then exits.
  It used to start the server, which waited for a client on stdin.

## [0.1.0-alpha.1] - 2026-10-08

The first alpha.

### Added

- `Farol.Mcp` on nuget.org: an MCP server for C# and VB solutions, from classic .NET Framework projects to .NET 10, run
  with `dotnet dnx` or installed as a .NET tool.
- 18 tools:
  - workspace: `dotnet_workspace`, `dotnet_overview`;
  - navigation: `dotnet_find_symbols`, `dotnet_symbol`, `dotnet_find_references` (WebForms, ASMX/WCF and XAML markup
    included), `dotnet_hierarchy`, `dotnet_call_hierarchy`, `dotnet_outline`;
  - verification: `dotnet_check`, which reports only the diagnostics your edits introduced, and `dotnet_code_actions`;
  - build and test: `dotnet_build`, and `dotnet_test`, which can run only the tests your edits reach;
  - packages: `dotnet_packages`, `dotnet_package_api`;
  - legacy modernization: `dotnet_legacy_inventory`, `dotnet_portability`, `dotnet_config_inspect`,
    `dotnet_migration_plan`.
- Four MCP prompts: `explore`, `verify_changes`, `upgrade_package` and `modernize`.
- `--read-only` and `--offline` modes.
- A Claude Code plugin: the server, a hook that checks every `.cs` and `.vb` edit, and a .NET Framework modernization
  skill.

[Unreleased]: https://github.com/yuriafp/Farol/compare/v0.7.0...HEAD
[0.7.0]: https://github.com/yuriafp/Farol/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/yuriafp/Farol/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/yuriafp/Farol/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/yuriafp/Farol/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/yuriafp/Farol/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/yuriafp/Farol/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/yuriafp/Farol/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/yuriafp/Farol/compare/v0.1.0-alpha.6...v0.1.0
[0.1.0-alpha.6]: https://github.com/yuriafp/Farol/compare/v0.1.0-alpha.5...v0.1.0-alpha.6
[0.1.0-alpha.5]: https://github.com/yuriafp/Farol/compare/v0.1.0-alpha.4...v0.1.0-alpha.5
[0.1.0-alpha.4]: https://github.com/yuriafp/Farol/compare/v0.1.0-alpha.3...v0.1.0-alpha.4
[0.1.0-alpha.3]: https://github.com/yuriafp/Farol/compare/v0.1.0-alpha.2...v0.1.0-alpha.3
[0.1.0-alpha.2]: https://github.com/yuriafp/Farol/compare/v0.1.0-alpha.1...v0.1.0-alpha.2
[0.1.0-alpha.1]: https://github.com/yuriafp/Farol/releases/tag/v0.1.0-alpha.1
