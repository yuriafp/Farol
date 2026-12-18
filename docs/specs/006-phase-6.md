# Spec 006: Phase 6, faster, leaner and doing more of the migration

**Status:** Approved (2026-12-18, under the delegation in the process log)
**Date:** 2026-12-18

> Source: I asked on 2026-12-18 for improvements and features for Farol ("melhorias e features para o farol"), and
> answered two questioning rounds the same day. Every answer I gave is a requirement. Items marked *filled* fill gaps
> the rounds did not ask about and are confirmed at review.

## Process log

- 2026-12-18 — **Facts checked before the rounds.**
  - **Real use, last 30 days.** `farol --usage-report --days 30` (2026-11-19 to 2026-12-18) on my machine:
    - 443 tool calls on 17 days, 2.5% errors, no crash;
    - 27 answers cut by the token budget.
  - **Loads.** On the large solutions I used, loads took a long time:

    | Solution | Projects | Load p50 | Slowest load | Warm-up p50 |
    |---|---|---|---|---|
    | `57a24267` | 80 | 35.3 s | 52.3 s | 10.5 s |
    | `b189174c` | 61 | 28.0 s | 38.5 s | 35.7 s |
    | `c50e870c` | 59 | 22.2 s | 69.4 s | 23.3 s |

    The persistent index answers navigation and `dotnet_overview` while a load runs. `dotnet_check`, code actions,
    the refactorings, build and test wait for it.
  - **Refactorings are slow even after the load.**

    | Tool | p50 | p95 |
    |---|---|---|
    | `dotnet_rename` | 18.4 s | 37.6 s |
    | `dotnet_move_type` | 32.0 s | 52.6 s |
    | `dotnet_change_signature` | 23.6 s | 30.5 s |
    | `dotnet_extract_method` | 14.5 s | 30.9 s |

    These calls are mine, from writing spec 005's candidates on DNN Platform, Umbraco and eShop, each on a fresh
    server. They are slow even after the load:
    - On the 80-project solution, the rename came right after the load answered and took 18.4 s, while the 9.4 s
      warm-up ran beside it.
    - On a 25-project solution, `dotnet_move_type` took 7.4 s and 10.6 s after the load and warm-up.

    The benchmarks time `check`, symbols and references, but no refactoring.
  - **Cut answers.** The budget cut 27 answers, by tool:

    | Tool | Cut |
    |---|---|
    | `dotnet_workspace` | 11 of 30 calls |
    | `dotnet_check` | 5 |
    | `dotnet_rename` | 3 |
    | `dotnet_find_references` | 3 |
    | `dotnet_find_symbols` | 2 |
    | `dotnet_move_type` | 1 |
    | `dotnet_change_signature` | 1 |
    | `dotnet_migration_plan` | 1 |

    `dotnet_workspace` takes no `maxTokens` and no `offset`. On the 80-project solution, its 11 load errors and 21 load
    warnings made a 5,909-character answer, which was cut. A refactoring preview cut by the budget says "raise
    maxTokens to see all" and has no `offset`.
  - **Errors.** All 7 `unexpected` errors (`NullReferenceException` in `dotnet_check`) come from one session on
    0.1.0-alpha.6, on 2026-11-25. No session on 0.1.1 to 0.4.0 in the window had one.
  - **Roslyn 5.12's Features assemblies**, which Farol ships, have these providers:
    - inline method: C# and Visual Basic;
    - introduce parameter: C# and Visual Basic;
    - introduce variable: C# and Visual Basic;
    - extract interface: C# and Visual Basic, through `ExtractInterfaceOptionsService`;
    - pull members up and extract class: C# only, through `PullMemberUpOptionsService` and
      `ExtractClassOptionsService`.

    These options services are internal to Roslyn; Visual Studio implements them as dialogs.
  - **The SDK.** `ModelContextProtocol` and `ModelContextProtocol.AspNetCore` are at 2.5.0 on nuget.org, while Farol
    pins 2.4.0. Spec 004 deferred tasks through the SDK's own types "until an SDK release ships the extension".
  - **What exists to build on.**
    - `BinlogWorkspaceLoader` builds a solution from the compiler calls a binary log recorded, without MSBuild. A
      cached load needs the same shape.
    - `ConfigInspector` already computes the appsettings.json of a config file.
    - `MigrationPlanner` already computes each project's target framework and approach.
    - `dotnet_convert_project` changes a project file's format only.
    - The `upgrade_package` prompt walks an agent through a package upgrade by hand.
  - **Deferred items this spec takes up.**
    - Text selection for the other tools that take lines (spec 005).
    - HTTP transport (spec 001, "stdio today, HTTP later").
    - VS Code validation: the README says it is "not yet validated".
- 2026-12-18 — **Round 1.** My answers:
  - Plan spec 006 only. Phase 5's slices 4 and 5 (eval rounds and release 0.5.0) go on in parallel, outside this
    spec.
  - The fronts: speed on large solutions, leaner answers, new refactorings and active modernization.
  - The deferred items too: HTTP transport, text selection in the other tools and VS Code validation.
- 2026-12-18 — **Round 2.** My answers:
  - **Delivery.** One spec, released per group:
    - 0.6.0: speed, answers, text selection and VS Code;
    - 0.7.0: refactorings and modernization;
    - 0.8.0: HTTP.
  - **HTTP.** Local and for one user: loopback only, with a token. The multi-user gateway stays deferred.
  - **Refactorings.** Inline method, extract interface, introduce parameter and variable, and pull members up with
    extract base class.
  - **Modernization.** Retarget and multi-target, web.config to appsettings.json, legacy API replacement and package
    upgrade.
- 2026-12-18 — **Outline approved.** I approved the outline of this spec and of the [Phase 6 plan](../plans/phase-6.md),
  which this draft follows. It is written on its own branch, apart from Phase 5's.
- 2026-12-18 — **Review 1 (Claude Sonnet 5.5, read-only).** It made 15 findings, and I checked each against the code
  before changing the draft. All 15 held:
  - **Symbol locations.** `path:line:column` is a valid location today (`SymbolLocator`), and only `.cs` and `.vb`
    paths are locations. The text form now applies only to what fails the location form, and markup paths with text
    are refused.
  - **Which tools take a symbol.** Seven tools take a symbol through `SymbolArgument`, not nine.
  - **`dotnet_workspace`'s structured output.** It keeps its `LoadIssues` page; groups are a new field, and the text
    groups issues only when they do not fit.
  - **`dotnet_config_inspect`.** It is annotated read-only and idempotent, so writing appsettings.json moved to
    `dotnet_convert_project kind=appsettings`. A client that auto-approves a read-only tool must never see it write.
  - **`dotnet_code_actions`** does not share `ChangeResponse`, and its `line` is required today. Its preview keeps its
    own flow, and `line` becomes optional.
  - **The cached load.** `BinlogWorkspaceLoader` loads no analyzers (`BasicAnalyzerKind.None`). A cached load loads
    them as an MSBuild load does, or every verification would differ under `analyzers=true`.
  - **Stamps.** The index stamps time and size, not content, and only some project inputs. The stamp set is now
    explicit, and adds `.editorconfig`, the SDK and MSBuild versions and the global properties. Imports from
    elsewhere are left to the verification load.
  - **Writes on an unverified cache.** They could write an incomplete rename, so `apply=true` waits for the
    verification.
  - **Secrets.** A masked connection string keeps its readable parts in `ConfigInspector`. The appsettings rule is now
    that no secret is ever written: the whole value is `""`.
  - **HTTP.** `Host` validation against DNS rebinding, a refused `Origin` by default, no CORS, a token only in the
    header and compared in constant time, its reuse and file ACL, and the listen-address settings Farol refuses.
  - **The workspace header.** The tools already declare `Mcp-Param-Workspace`, so slice 0 records what the SDK does
    with it.
  - **The remaining findings.** An AC now covers every requirement the review found without one. The two ACs that
    could not fail now can.
- 2026-12-18 — **Delegation.** While the review ran, I wrote: "Quero que vc rode em loop, faça vc mesmo os mesmo.
  Coloque o Sonnet para te ajudar e validar. Seja critico e confronte tudo." So Claude decides the open questions
  and the approval of this spec in my place, with a second review by Sonnet, and works through the slices in a loop.
  Pushing, publishing a release and paid eval rounds still wait for me.
- 2026-12-18 — **Open questions, decided under the delegation.**
  - **The text form of a symbol:** `path:text`, as the API Contract gives it. A separate `text` parameter would cost
    description tokens on seven tools and more in 0.7.0. The form cannot name a number literal, which is no symbol.
  - **The first catalog of `dotnet_replace_api`:** the obsoletions of .NET (`SYSLIB` diagnostics) whose replacement
    has the same meaning and exists on the .NET Framework versions the project targets. Examples:
    - `new SHA256Managed()` and the other SYSLIB0021 types become `SHA256.Create()` and its siblings;
    - `new RNGCryptoServiceProvider()` (SYSLIB0023) becomes `RandomNumberGenerator.Create()`.

    Slice 8 confirms each entry against the reference assemblies of `net462`, `net48` and `net10.0` before it enters
    the catalog. A replacement that is itself obsolete on the newest target does not enter. I dropped an example
    I could not confirm: `Rfc2898DeriveBytes` with an explicit `HashAlgorithmName.SHA1`, whose overload needs .NET
    Framework 4.7.2 and may be obsolete on .NET 10.

    The replacements compile on both targets of a multi-targeted library, which is the migration plan's approach for
    libraries, and `dotnet_portability` already reports these obsoletions with their diagnostic.

    I rejected the draft's two proposals:
    - `HttpUtility` to `WebUtility` changes output: `UrlEncode` writes lowercase escapes in one and uppercase in the
      other.
    - The ASP.NET MVC to ASP.NET Core map cannot bind in a .NET Framework project. It only helps code already moved
      into an ASP.NET Core project, which is the application rewrite this spec leaves out.
  - **The HTTP port:** 7400. DDS uses 7400 over UDP, and a TCP port in use is refused at start (AC-145).
- 2026-12-18 — **Review 2 (Claude Sonnet 5.5, adversarial, read-only): "do not approve".** I checked each finding in
  the code first.

  **Accepted:**
  1. **How the cache records its inputs.** `MSBuildWorkspace` returns a `Solution`, not the compiler's command lines,
     and a serializer of Farol's own would drift with each Roslyn release. `Microsoft.CodeAnalysis.Workspaces.MSBuild`
     5.12 has a `BinLogPathProvider`, so a binary log of the load's design-time builds is the first candidate. Slice 0
     chooses the mechanism under a go/no-go gate with a stop rule. Farol's and Roslyn's versions join the stamps.
  2. **Generators.** `BinlogWorkspaceLoader.Normalize` runs generators once and keeps the output as fixed
     documents. The cache keeps them live, and AC-123 edits a generator's input.
  3. **The baseline across a replacement.** Taking it afresh from the replacing solution would hide errors from edits
     made while the cache answered. It follows the load's rule: `WrittenSince` and `ChangedDuringLoad`, with the
     renames, moves and line edits carried over.
  4. **Targets.** The absolute targets had no measurement behind them, and the warm-up's compiles stay. The targets
     are now relative to 0.5.0, measured in slice 0, with the verification load running and the BuildHosts counted in
     memory.
  5. **A blocking `apply`.** It is refused at once with `workspace_not_ready`. A verification that differed gets a
     reason of its own.
  6. **`path:text`.** The declaration-header rule made `Base` in `class Order : Base` unaddressable. The text now names
     the identifier it starts on, as a position would.
  7. **`dotnet_replace_api`.**
     - A `SHA256Managed` field or a `var` breaks when the type changes. A use is replaced only when the rewritten file
       has no new diagnostic.
     - Detection is by symbol against the target's reference assemblies.
     - `RijndaelManaged` is out.
     - The FIPS difference is accepted, as it removes a failure.
  8. **HTTP.**
     - The "one port, one writer" claim was false.
     - Port `0` and a URL file for a second repository.
     - Root and trust stated as over stdio.
     - The checks run in the order `Host`, `Origin`, token.
     - Since browser clients are out of scope, any `Origin` is refused, and `Farol:HttpAllowedOrigins` is gone.
  9. **The workspace header** as an input is cut, and its spike with it. Nothing asks for it, and the header exists
     for a gateway to route on.
  10. **AC-129 can fail now:** four core checks must pass.

  **Contested, and kept:**
  - **"Defer HTTP, appsettings and the refactorings; they rest on no usage data."** I chose these fronts on
    2026-12-18. The delegation covers how they are done, not whether. The gate keeps the riskiest piece, the cache,
    from holding the leaner answers and text selection back.
  - **"Cut appsettings: nothing reads the file."** The file belongs to the new ASP.NET Core or console project of a
    migration, which does read it. It is now a tool of its own, `dotnet_appsettings`, that writes into that project,
    adds the `CopyToOutputDirectory` items a non-web SDK needs, and lists the `ConfigurationManager` reads of each key.
    `dotnet_convert_project` keeps to format changes.

  **Errors in the usage log.** Analyzed at the review's request: 11 errors in 30 days.
  - 7 `unexpected`, from the 0.1.0-alpha.6 session above.
  - 2 `read_only`: `dotnet_build` refused under `--read-only`, as designed.
  - 1 `symbol_not_found`.
  - 1 `workspace_ambiguous`.

  None points to a defect in 0.4.0.

- 2026-12-18 — **Review 3 (Claude Sonnet 5.5, read-only): "approve after these fixes".**
  - It found review 2's findings fixed, except three that were fixed only in part:
    - **candidate A's claim:** that the BuildHost writes a log keeping the compiler's command lines. I softened it to
      what slice 0 must confirm;
    - **`dotnet_replace_api`'s gate:** a missing diagnostic does not show an overload change or a type test. Uses are
      now replaced in two allowed shapes only;
    - **the secret rule:** it rests on names. It is now stated as best effort, and the preview names every
      credential-like value it writes.
  - It also found ten new problems, all local, and I applied each fix:
    - a leftover "open for review";
    - memory joins the gate;
    - same-size edits named as a risk;
    - "says so once" made per tool and session;
    - the catalog's diagnostic id is a label;
    - URL files carry a process id, and stale ones are removed at start;
    - a port taken on either loopback address counts as in use;
    - the verification states `agreed`, `differed` and `failed` in the ACs.
  - It found the contested points soundly argued.
- 2026-12-18 — **Approved** under the delegation, after review 3's fixes. Slice 0 starts.

## Problem

Farol answers from the compiler for legacy and modern .NET, refactors, and plans a migration. Real use on large
solutions and the open items of the last phases show four limits.

- **Speed.**
  - On those solutions, every session waits 20 to 70 s for the load before `dotnet_check` or a refactoring answers.
  - A refactoring then takes 10 to 50 s more, because it compiles what it touches for the first time.
  - The index helps navigation only.
- **Answer size.**
  - On a large solution, a third of the `dotnet_workspace` answers are cut, and the cut part is the list of load
    issues.
  - A refactoring preview cut by the budget can only be seen whole with a bigger budget.
- **Reach of the tools.**
  - Agents name code by its text, but only `dotnet_extract_method` takes text.
  - Inline, extract interface, introduce and pull up exist in Roslyn but not in Farol.
  - The migration plan says to retarget, move configuration, upgrade packages and replace APIs, and nothing does it.
- **Clients.** Farol speaks stdio only, and VS Code was never checked.

## Scope

### In

- **0.6.0.**
  - A cached load that answers every tool at start, checked by an MSBuild load in the background. The refactorings'
    first-call cost is measured and cut.
  - Summary-first answers for `dotnet_workspace`, `dotnet_check`, the write tools' previews and
    `dotnet_find_references`.
  - Code by text in `dotnet_code_actions` and in symbol arguments.
  - VS Code validated by smoke tests.
- **0.7.0.**
  - Four refactoring tools: `dotnet_inline_method`, `dotnet_extract_interface`, `dotnet_introduce` and
    `dotnet_pull_members_up`.
  - Retarget in `dotnet_convert_project`.
  - Three new tools: `dotnet_appsettings`, `dotnet_upgrade_package` and `dotnet_replace_api`.
  - An eval round for them.
- **0.8.0.** A Streamable HTTP transport, on loopback, for one user, with a token.

### Out

- The multi-user gateway: OAuth, several users, routing between workers.
- Refactorings other than the four above. Replacing a type's uses with the extracted interface is also out. *filled*
- Rewriting a System.Web application into ASP.NET Core: `Program.cs`, middleware, controllers' plumbing, and the
  ASP.NET MVC to ASP.NET Core type map. `dotnet_replace_api` only applies mechanical maps that bind on both targets.
- Changing the SDK a solution uses (`global.json`) or its build scripts.
- F#, semantic search, runtime diagnostics.
- Sonnet rounds. Retiring the 2025-11-25 tasks.

## Domain Model

- **Compiler inputs.** What a project's compilation is made of:
  - command-line arguments: options, defines, language version, nullable, warnings;
  - source, additional and analyzer config documents;
  - metadata references;
  - project references;
  - analyzer and generator paths.
- **Input stamps.** Each file below, stamped by time and size, as the index stamps files today (`IndexWriter`), not by
  content:
  - the solution;
  - the project files;
  - each project's `obj/project.assets.json`;
  - the analyzer config files the compilations use (`.editorconfig`, `.globalconfig`);
  - the files the index already stamps as project inputs, found in each project's folder and above it up to the
    solution's folder: `Directory.Build.props`, `Directory.Build.targets`, `Directory.Build.rsp`,
    `Directory.Packages.props`, `global.json`, `nuget.config` and `packages.config`.

  Five more inputs are kept with the stamps: Farol's and Roslyn's versions, the .NET SDK and Visual Studio MSBuild
  versions the load used, and the load's global properties. *filled*

  MSBuild files imported from elsewhere are not stamped. The verification load catches a change in them.
- **Cached load.** A solution built from the compiler inputs that the last MSBuild load of the workspace recorded in
  its index. It is used when every input stamp is unchanged.
  - **How the inputs are recorded.** `MSBuildWorkspace` returns a `Solution`, not the compiler's command lines, so
    slice 0 chooses the mechanism. The two candidates:
    - a binary log of the load's own design-time builds, read as `BinlogWorkspaceLoader` reads a log. `OpenSolutionAsync`
      takes an MSBuild logger. Slice 0 confirms two things: that a `BinaryLogger` reaches the out-of-process BuildHost,
      and that its log keeps the compiler's command lines;
    - a serializer of Farol's own over each project's options, documents and references.

    The spike has a go/no-go gate (Integrations).
  - **Analyzers and generators** are live, loaded from their recorded paths as `MSBuildWorkspaceLoader.PrepareAsync`
    loads them. A generator runs on every edit, as after an MSBuild load. `BinlogWorkspaceLoader` instead runs
    generators once and keeps their output as fixed documents; the cache must not.
  - Only MSBuild loads are cached. Heuristic and binary-log loads are fast already, or come from their own log.
    *filled*
- **Verification load.** The MSBuild load that runs in the background after a cached load. It **agrees** when the
  projects, compiler inputs (analyzers included) and load issues match the cache, and **differs** otherwise.
- **Unverified answer.** An answer from a cached load before its verification load has agreed. Each such answer says
  so in one line.
  - A preview says when the verification is expected to end, from the last MSBuild load's time.
  - `apply=true` before then is refused at once with `workspace_not_ready`, saying how long is left. It does not
    block: a load can take 70 s, longer than clients wait for a call.
- **Summary-first answer.** An answer that, when its list does not fit the budget, writes the counts and groups first
  and then as many items as fit, with an `offset` for the rest.
- **Text position.** `path:text`, for the one match of `text` in a C# or VB file, found as in spec 005's text match.
  It names the symbol of the identifier the match starts on, as `path:line:column` at that identifier would:
  - the declared symbol, when the identifier is a declaration's own name;
  - otherwise the symbol the identifier binds to.

  So `Rename(x)` names `Rename`, `order.Rename(x)` names `order`, and `Base` in `class Order : Base` names `Base`.
  *filled*
- **Mechanical replacement.** A catalog entry that maps an old type, member or namespace to a new one, with the package
  the new one needs, and that keeps the code's meaning when applied as written.
  - The replacement must exist on every target framework of the project.
  - An entry lists the old symbols and their replacements. It carries, as a label, the diagnostic id that .NET's
    `ObsoleteAttribute` gives them (`SYSLIB0021`, for instance). Uses are found by the entry's symbols, so a project
    that targets only .NET Framework, which never gets the diagnostic, is covered too.
  - A use is replaced only in two shapes:
    - an expression whose converted type is not the old type, such as `HashAlgorithm h = new SHA256Managed()` or an
      argument to a `HashAlgorithm` parameter;
    - a `var` local whose every reference is a member access to a member the new type has, or an implicit conversion
      to a type the new type converts to.

    The old type must not reach an overload chosen for it, an `is`, `as` or type pattern, `typeof` or `GetType()`. No
    diagnostic would show those changes.
  - Then the rewritten file must have no new diagnostic, checked before anything is written.
  - Every other use is left as it is and listed, with the reason.
- **Retarget.** Changing an SDK-style project's target frameworks. This includes multi-targeting the current target
  with a new one.
- **Local HTTP endpoint.** Farol's MCP endpoint served over Streamable HTTP on a loopback address. A bearer token
  admits a client.

## API Contract

Every call valid in 0.5.0 stays valid and does the same. Answers change only where this section says, and the
surface snapshot shows each change:
- answers too large for the budget lead with a summary;
- `dotnet_code_actions`'s `line` becomes optional, which changes its input schema's `required` list;
- `dotnet_portability` and `dotnet_legacy_inventory` gain an optional field;
- structured outputs only gain fields.

### 0.6.0

| Tool or setting | Change |
|---|---|
| `dotnet_workspace` | New `offset`. The answer says whether the load is cached and whether its verification is running, agreed, differed or failed. |
| `dotnet_workspace`: load issues that fit | Listed as in 0.5.0. |
| `dotnet_workspace`: load issues that do not fit | The text groups them by severity and by message. A message's parameters (a project, a package, a path) are abstracted. Each group has a count and at most three of the projects it names. The groups are ordered errors first, then by count, and `offset` pages through the groups. The structured `LoadIssues` page is unchanged, and a new `LoadIssueGroups` page carries the groups. |
| `dotnet_check` | When the new diagnostics do not fit, a counts line comes first: by diagnostic id, then by file, most first. The entries follow from `offset`. `format=hook` gets the same counts line. *filled* |
| Previews of the tools that share `ChangeResponse` | These are `dotnet_rename`, `dotnet_change_signature`, `dotnet_move_type`, `dotnet_extract_method` and `dotnet_convert_project`, and the 0.7.0 write tools. Each gets `offset`, counted in files. A preview that does not fit opens with a summary: the files it changes by project and the number of changed lines. The diff then shows whole files from `offset` while they fit, and closes with "call again with offset=N". Every page of a preview is the same diff, and `apply=true` does not need every page to have been seen. A preview that fits is unchanged. |
| `dotnet_find_references` | When the references do not fit, a line with their count by project and by file comes first. |
| `dotnet_code_actions` | New `text`: the code as the file writes it, found as spec 005's text match. `line` becomes optional: it is required without `text`, and refused with it, as `column` is. With `text`, `startLine` picks the occurrence when there are several. Its own preview and apply flow is unchanged; it does not use `ChangeResponse`. |
| Symbol arguments | The seven tools that take a symbol through `SymbolArgument` also take `path:text`: `dotnet_symbol`, `dotnet_find_references`, `dotnet_hierarchy`, `dotnet_call_hierarchy`, `dotnet_rename`, `dotnet_change_signature` and `dotnet_move_type`. The 0.7.0 tools that take a symbol take it too. The rules: |
| | 1. A symbol that matches today's location form `path.cs\|vb:line[:column]` is a location, as in 0.5.0. |
| | 2. Otherwise, a `.cs` or `.vb` path followed by `:` makes the rest the text of a text position. |
| | 3. A markup path (`.aspx`, `.xaml`, `.cshtml` and the like) followed by `:` and text is refused, with the reason. |
| `Farol:CachedLoad` | Default `true`. `false` neither reads nor writes cached loads. |
| Structured output | Each change above appears in the tool's `outputSchema`: groups, counts, `nextOffset`, the cached-load state, and whether the answer is unverified. Only fields are added. |

### 0.7.0

| Tool | Parameters | What it does |
|---|---|---|
| `dotnet_inline_method` | `symbol` (a method), `callSite?` (a `path:line` or `path:text` of one call), `apply`, `offset`, `workspace`, `maxTokens` | Without `callSite`, it inlines every call and removes the method. With `callSite`, it inlines that call and keeps the method. Works in C# and VB. |
| `dotnet_extract_interface` | `type`, `name`, `members?` (comma-separated, default every public instance member), `apply`, … | Writes the interface to a new file next to the type, makes the type implement it, and adds the file to a classic project. Works in C# and VB. |
| `dotnet_introduce` | `kind` (`variable` or `parameter`), `path`, `text`, `startLine?`, `name`, `allOccurrences?` (variable), `overload?` (parameter), `apply`, … | `variable` puts the expression in a local. `parameter` makes it a parameter: call sites pass the expression, in both languages, and with `overload=true` the old signature stays as an overload that passes it. Works in C# and VB. |
| `dotnet_pull_members_up` | `members` (of one type), `to?` (an existing base class or interface), `newBaseClass?`, `abstract?` (members pulled as abstract), `apply`, … | Moves the members to `to`, or to a new base class in a new file when `newBaseClass` is given. C# only; VB is refused, naming Roslyn's limit. |
| `dotnet_convert_project` | New `kind=target`, with `targetFramework?` (default: the migration plan's target for the project) | Sets `TargetFramework(s)` of an SDK-style project. On apply it restores, reloads, compares, and lists the new errors by target framework. A classic project is refused, naming `kind=sdk_style` as the step before. |
| `dotnet_appsettings` | `config` (a `web.config` or `app.config`), `project` (where the file goes, default the config's own project), `apply`, … | Writes `appsettings.json` into `project`. From transforms, it also writes `appsettings.<Name>.json`: `Web.Staging.config` gives `appsettings.Staging.json`. The usual target is the new ASP.NET Core or console project of a migration. Rules: |
| | 1. Values come from the same reading `dotnet_config_inspect` makes. |
| | 2. A value Farol takes for a secret is written as `""`. These are: a key `dotnet_config_inspect` masks by its name; a connection string with a password; a URL with user information. A connection string without a password (integrated security) is written as it is. The rule is best effort, so the preview names every value it writes whose key or value contains `pass`, `pwd`, `secret`, `token` or `key`, for the person to check. |
| | 3. Each such key is listed as `dotnet user-secrets set "<key>"`, without a value. An app setting's key is its name; a connection string's is `ConnectionStrings:<name>`. |
| | 4. An existing appsettings file only gains missing keys. |
| | 5. The config files are never changed. |
| | 6. A project whose SDK does not copy appsettings files to the output (any SDK but `Microsoft.NET.Sdk.Web`) gains a `CopyToOutputDirectory` item for each file. |
| | 7. The answer lists the code that reads each key through `ConfigurationManager`, with file and line, and what it becomes (`IConfiguration["Key"]`, `GetConnectionString("name")`). |
| | `dotnet_config_inspect` stays read-only. *A tool of its own since review 2.* `dotnet_convert_project` only changes a project's format, and this adds files to the build. Review 1 had moved it off `dotnet_config_inspect`, which is annotated read-only. |
| `dotnet_upgrade_package` | `package`, `version?` (default: the newest stable version on the feeds that every target framework accepts), `project?`, `apply`, … | Changes the version where it is set: `PackageReference`, `Directory.Packages.props`, or `packages.config` with the classic project's `HintPath`s and existing binding redirects. On apply it restores, reloads and checks. The answer lists the new errors and the public API the code uses that changed between the two versions. |
| `dotnet_replace_api` | `scope?` (a project or file, default the workspace), `entries?` (catalog ids, default every entry that applies), `apply`, … | Applies the catalog's mechanical replacements, adds the packages they need, and lists the uses left as they are. |
| `dotnet_portability`, `dotnet_legacy_inventory` | — | A finding that a catalog entry covers gains the entry id: one more field in the structured output, and the id in its text line. |

Every new write tool behaves like `dotnet_rename`:
- the preview is a unified diff, and no file changes;
- `apply=true` writes atomically and returns a fresh check;
- it is refused under `--read-only`, and when a file changed since the preview;
- its result has `structuredContent` that validates against its `outputSchema` in `mcp-surface.json`.

Errors use the existing codes.

### 0.8.0

| Setting | Command line | Default | Meaning |
|---|---|---|---|
| `Farol:Transport` | `--http` | `stdio` | `http` serves Streamable HTTP instead of stdio. |
| `Farol:HttpPort` | `--http-port <n>` | 7400 *filled* | The port. Farol binds 127.0.0.1 and ::1 itself. `0` picks a free port. Farol writes the URL it serves and its process id to `Farol/http/<port>.url` in the local application data folder, and removes the file when it stops. At start it removes the files whose process is no longer running. |
| `Farol:HttpToken` | — | generated | The bearer token, at least 32 characters. See the token rules below. |

- **Listening.** `ASPNETCORE_URLS`, `--urls` and Kestrel endpoint configuration are refused at start, with the
  reason. If only one of the two loopback addresses can be bound (no IPv6, for instance), Farol serves on the other
  and says so in its log.
- **The token.**
  - Without `Farol:HttpToken`, Farol generates one on first start (32 random bytes, base64url). It writes the token to
    `Farol/http/token` in the local application data folder, and reuses it on later starts. Deleting the file rotates
    it.
  - The file is readable by the user only: on Windows, an ACL that grants the current user alone, with inheritance
    removed; elsewhere, mode 0600.
  - The token is accepted only in the `Authorization: Bearer` header, never in the URL, and compared in constant
    time.
- **Sessions and tasks.** Requests are MCP Streamable HTTP. Sessions use `Mcp-Session-Id`, which must be
  unguessable; slice 0 checks how the SDK makes it. Both tasks forms work per session, and `notifications/tasks` go
  out on the `subscriptions/listen` stream.
- **Root and trust.** As over stdio: the root is `--root` or the directory Farol starts in, plus
  `Farol:TrustedPaths`, and a call names its workspace as it does today.
- **The workspace header.** Unchanged: the tools declare `Mcp-Param-Workspace` so a future gateway can route on it.
  Farol does not take the workspace from the header. *Review 2: nothing asks for it.*

## Authorization

- **Writes.** Unchanged: `apply=true` of every new tool and of `dotnet_convert_project kind=target` is refused under
  `--read-only`. Paths stay inside the root and `Farol:TrustedPaths`. The annotations of the existing tools do not
  change.
- **Cached loads.** A cached load names only files inside the trust, as the load that recorded it did. A cache that
  names a file outside the trust as it is now is not used. *filled*
- **HTTP.** Checks run in this order, and the first one that fails answers:
  1. A request whose `Host` is not `localhost`, `127.0.0.1` or `[::1]` with Farol's port gets 403. This guards against
     DNS rebinding.
  2. A request that carries an `Origin` gets 403, preflight requests included. Browsers send `Origin`, and MCP clients
     that are not browsers do not; browser clients are out of scope. *filled*
  3. A request without the right `Authorization: Bearer` token gets 401.

  More rules:
  - Farol sends no CORS headers.
  - Farol refuses to start when asked to listen anywhere but loopback.
  - The token is never logged, and the usage log does not record it.

## Edge Cases & Failure Modes

- **The cache and its stamps.**
  - **A stamp changed.** The cache is not used, and the load is the MSBuild load as today.
  - **A source file added or deleted** since the cache, with the project files unchanged (globbing). The verification
    load differs, and replaces the cache.
  - **An edit during verification.** It is seen by both solutions, since both read the file system. *filled*
  - **The verification load fails.** The cached solution stays, and `dotnet_workspace` reports the failure.
  - **The cache cannot be read.** Unreadable or corrupt: it is deleted, as an index is, and the load answers.
  - **A same-size edit within the file system's time resolution.** It escapes stamps by time and size. The cache's
    answers say they are unverified, and the verification load catches the edit.
  - **An imported MSBuild file changed elsewhere**, outside the stamps. The cache is used, its answers say they are
    unverified, and the verification load differs and replaces it.
  - **`apply=true` before the verification agrees.** Refused at once with `workspace_not_ready`, which says how long
    is left. When the verification load differed, the next `apply=true` of that preview is refused. The reason says
    the workspace was verified with differences and the preview must be made again, which is not the "file changed"
    reason. *Review 2*
- **`dotnet_check` across a replacement.** When the verification load replaces the cached solution, the new baseline
  follows the rule a load follows today.
  - Every file written since the cached load started counts as changed during the load (`WrittenSince`,
    `ChangedDuringLoad`).
  - The renames, moves and line edits recorded on the cached load carry over.

  Then a diagnostic that existed before an edit is not reported as new because of the replacement. An error that an
  edit made during the cached phase introduced still is. Taking the baseline afresh from the replacing solution
  would hide that error. *Review 2*
- **Previews.** A preview whose files change between its pages is refused, as an apply is. *filled*
- **`path:text`.** It is refused, with the reason:
  - when the text matches nothing;
  - when it matches more than once, with the lines;
  - inside a comment or a string;
  - when no identifier starts the match;
  - in a markup file, with the path:line form to use instead.
- **Inline method.** These are refused, with the reason:
  - virtual, abstract, override, interface-implementing and extern methods;
  - recursive methods;
  - a method used as a method group or delegate, or named in markup;
  - a call site in the other language;
  - a call site where Roslyn offers no inline action, named by its file and line.
- **Extract interface and pull up.** A name that clashes with a type in the target namespace is refused with
  `conflict`. A member pulled into an interface puts its declaration there and keeps its body in the type, as
  Roslyn's pull-up does. A default interface member is never written, since old target frameworks cannot run one.
  *filled*
- **Retarget.**
  - A target the SDK in use cannot build (for example `net11.0` on SDK 10) is refused, naming the SDK.
  - Package conflicts after the restore are reported, not fixed.
- **appsettings.json (`dotnet_appsettings`).**
  - A key that exists with another value is kept and listed.
  - A transform that is not plain XDT `Replace` or `Insert` of `appSettings` or `connectionStrings` is listed, not
    applied.
- **Package upgrade.**
  - Under `--offline`, only versions in the local caches are offered.
  - A version that breaks the build is still written when asked. The new errors are the answer.
  - A downgrade is allowed, and said.
- **API replacement.**
  - A use outside the two shapes the Domain Model allows is left as it is and listed: a declared variable or field of
    the old type, an argument that picks an overload taking the old type, a type test. So is a use whose rewritten
    file would have a new diagnostic.
  - `RijndaelManaged` has no entry, since `Aes` allows only 128-bit blocks.
  - Under the .NET Framework's FIPS policy, the `*Managed` hash types throw, and their `Create()` replacements may
    not. The replacement removes a failure and changes no working result, which I accept.
- **HTTP.**
  - **Port in use.** Farol exits with an error that names the port. A second repository's server needs another port, or
    `0`. A port taken on either loopback address counts as in use. Only a machine without IPv6 serves on 127.0.0.1
    alone.
  - **Two writers.** Two Farol servers, HTTP or stdio, can still write the same workspace, as two stdio servers can
    today.

## Non-Functional Requirements

- **Cached load, on both benchmark corpora** (Umbraco CMS, DNN Platform).
  - **Measured against 0.5.0.** The targets are relative to 0.5.0, which slice 0 measures on the same machine. The
    process log had no measurement of a cache, and the compiles of the warm-up stay. *Review 2*

    | Measure, p95 | Target |
    |---|---|
    | Server start to the first `dotnet_check` answer after an edit | at most 40% of 0.5.0's |
    | Server start to the first `dotnet_rename` preview | at most 50% of 0.5.0's |
    | A `dotnet_rename` preview on a warm server | set by slice 0 from its profile, logged before slice 3 starts |

  - **Under load.** The start measures run while the verification load runs, so its CPU is included.
  - **Memory.** The sum of the peak working sets of the Farol process and its BuildHost processes stays within 1.5×
    the same sum in 0.5.0.
  - Every earlier target still holds.
- **Answers.** The default budget of 1,500 tokens is unchanged. On a workspace with 100 load issues in 20 distinct
  messages, `dotnet_workspace`'s first page shows every group within it.
- **Tool descriptions.** Each new tool's description is no longer than `dotnet_rename`'s. The surface snapshot
  reports the total. *filled*
- **HTTP.** A call over HTTP is at most 20 ms slower than over stdio at p95, on the fixtures. *filled*

## Integrations

- **The cached load's gate.** Slice 0 says go when two things hold:
  - one of the two mechanisms rebuilds the MSBuild solution on both fixtures and both corpora (the same projects,
    documents, references, options and analyzers, and no difference in a full compile's diagnostics);
  - a prototype meets the first two NFR targets and the memory one on one corpus.

  Otherwise it says no-go. The cached load then moves to Deferred Decisions with the spike's numbers, AC-123 – AC-127
  and the cache's part of AC-128 leave 0.6.0, and the rest of 0.6.0 ships. The spike stops at whichever comes first:
  both mechanisms tried, or three working days. *Review 2*
- **Benchmarks.** They gain the cached-load measures and a `dotnet_rename` preview, warm and from start. In 0.8.0 the
  same calls run over HTTP.
- **Evals (0.7.0).** One task per new tool or kind:
  - inline method;
  - extract interface;
  - introduce variable;
  - introduce parameter;
  - pull members up;
  - retarget;
  - appsettings.json;
  - package upgrade;
  - API replacement.

  That is nine tasks, on DNN Platform, Umbraco, eShop and the legacy fixture. Each is validated with a reference patch
  and graded by build, tests and patterns, as in spec 005. Both arms run 3 times on Haiku 5.5.
- **Plugin and server.**
  - The `refactor` skill gains the four refactoring tools. The `modernize` skill gains retarget, `dotnet_appsettings`,
    package upgrade and API replacement.
  - The server instructions and the `upgrade_package` prompt follow. AC-36 asks a person for V1–V6 at each release
    that changes them.
- **SDK.** Slice 0 checks `ModelContextProtocol` 2.5.0 for the HTTP transport, for tasks in the SDK's own types,
  and for how it makes `Mcp-Session-Id`. Moving to it is a decision logged here.
- **Registry.** `server.json` at each release.

## Acceptance Criteria

### Leaner answers (0.6.0)

- **AC-115** — Given load issues that fit, then `dotnet_workspace` lists them as 0.5.0 does.
  - Given 100 issues in 20 distinct messages, then its first page shows the 20 groups, each with its count and at
    most three projects, within the default budget.
  - `offset` pages through the groups.
  - The structured `LoadIssues` page is unchanged, and `LoadIssueGroups` carries the groups.
- **AC-116** — Given new diagnostics that do not fit, then `dotnet_check` leads with their counts by id and by file,
  in both formats, and `offset` gives the rest.
- **AC-117** — Given a preview of a tool that shares `ChangeResponse`, when it does not fit, then:
  - it leads with the files by project and the number of changed lines;
  - it shows whole files, and gives `offset`;
  - every page is the same diff, and `apply=true` after the first page writes all of it.

  Given one that fits, then the answer is 0.5.0's.
- **AC-118** — Given references that do not fit, then `dotnet_find_references` leads with their counts by project
  and by file.
- **AC-119** — Given any of AC-115 – AC-118, then the structured output carries the same groups and counts and
  validates against the `outputSchema` in `mcp-surface.json`, whose 0.5.0 fields are unchanged.

### Text selection (0.6.0)

- **AC-120** — Given `dotnet_code_actions` with `text` that matches once, then the answer is the one for its line
  and column. With two matches it is refused with both lines, and `startLine` picks one. A call with `line` and no
  `text` answers as in 0.5.0.
- **AC-121** — Given `path:text` as the symbol of any of the seven tools, then it names the symbol of the identifier
  the match starts on:
  - `Rename(x)` names `Rename`, and `order.Rename(x)` names `order`;
  - `Base` in `class Order : Base` names `Base`, and `Order` in `void Ship(Order o)` names `Order`;
  - a declaration's own name names the declared symbol.

  `path:line` and `path:line:column` answer as in 0.5.0.
- **AC-122** — Given any case below, then the call is refused with a reason that says which:
  - text that matches nothing, or more than once;
  - text inside a comment or a string;
  - a match no identifier starts;
  - a markup path with text.

  The same holds in Visual Basic.

### Speed (0.6.0)

- **AC-123** — Given an MSBuild load whose index was written, and a new server on unchanged input stamps, then every
  tool answers from the cached load before the MSBuild load ends, `dotnet_check` and the refactorings' previews
  included.
  - Each of those answers says it is unverified.
  - `dotnet_workspace` says the load is cached and being verified.
  - The fixture has an analyzer and a source generator: `dotnet_check analyzers=true` and the generated code answer
    as after an MSBuild load. An edit to the generator's input changes the generated code.
- **AC-124** — Given a changed input stamp, then the cache is not used and the load is MSBuild's. The changed stamp
  may be a project file, a `Directory.Build.props`, a `project.assets.json`, an `.editorconfig`, Farol's or Roslyn's
  version, the SDK version or the global properties.
- **AC-125** — Given a verification load that agrees, then the cached solution stays, `dotnet_workspace` says it was
  verified, and answers stop saying they are unverified.

  The structured output's verification state is `agreed`.

  Given one that differs (a source file added since the cache), then:
  - it replaces the cached solution, and the state is `differed`;
  - in a session, the first answer of each tool after the replacement says so, and that tool's later answers do not;
  - `dotnet_check` reports no diagnostic as new that existed before the edit;
  - an error introduced by an edit made while the cache answered is still reported as new.
- **AC-126** — Given `apply=true` while the verification runs, then it is refused at once with `workspace_not_ready`,
  saying how long is left. Given a verification that differed, then the next `apply=true` of an earlier preview is
  refused with the reason that the workspace was verified with differences.
- **AC-127** — Given the cases below, then the load answers as an MSBuild load does, and no cache is used:
  - a cache that cannot be read: it is deleted;
  - a cache that names a file outside the trust as it is now;
  - `Farol:CachedLoad=false`;
  - a heuristic load or a binary-log load: no cache is read or written either.

  Given a verification load that fails, then the cached solution stays, the state is `failed`, and `dotnet_workspace`
  reports the failure.
- **AC-128** — Given the benchmarks of 0.6.0, then on both corpora:
  - the cached-load targets are met against slice 0's measures of 0.5.0, with the verification load running;
  - the warm rename preview meets the target slice 0 logged;
  - the memory sum is within the NFR;
  - every earlier target still holds.

  If the gate said no-go, only the warm rename preview and the earlier targets apply.

### VS Code (0.6.0)

- **AC-129** — Given VS Code with GitHub Copilot in agent mode and Farol in `.vscode/mcp.json`, then these checks run
  and are recorded with the client's version:
  - discovery;
  - a navigation call;
  - `dotnet_check` after an edit;
  - a refactoring preview;
  - prompts;
  - whether the client declares the tasks extension.

  Discovery, the navigation call, `dotnet_check` and the refactoring preview pass. The README then says VS Code is
  validated. The prompts and the tasks extension are recorded as the client shows them.

### Release 0.6.0

- **AC-130** — Given 0.6.0, then these say 0.6.0: the version, CHANGELOG, READMEs, wiki and `server.json`. The
  surface snapshot shows the new parameters, the benchmarks meet AC-128, and the smoke tests pass. If the server
  instructions or prompts changed, AC-36 asks a person for V1–V6.

### Refactorings (0.7.0)

- **AC-131** — Given a C# or VB method, then `dotnet_inline_method` without `callSite` inlines every call and removes
  the method, and with `callSite` inlines that call only. With `apply=true` the check is clean.
- **AC-132** — Given each case the Edge Cases list for inline method, then the call is refused with its reason, and
  no file changes.
- **AC-133** — Given a C# or VB type, then `dotnet_extract_interface` writes the interface with the chosen members in
  a new file, which a classic project lists, and the type implements it. A name that clashes is refused with
  `conflict`.
- **AC-134** — Given an expression by `text`, then:
  - `dotnet_introduce kind=variable` puts it in a local, every occurrence of it with `allOccurrences=true`;
  - `kind=parameter` adds the parameter and passes the expression at every call site in both languages;
  - with `overload=true`, the old signature stays as an overload.
- **AC-135** — Given C# members, then `dotnet_pull_members_up` moves them to the named base or interface, or to a new
  base class with `newBaseClass`, abstract where asked. A member pulled into an interface leaves its declaration there
  and its body in the type. Given VB, it is refused, naming the limit.
- **AC-136** — Given any new refactoring tool, then:
  - the preview writes nothing;
  - `apply=true` writes atomically and returns a fresh check;
  - it is refused under `--read-only`, and when a file changed since the preview;
  - its structured output validates against its `outputSchema`, and its description is no longer than
    `dotnet_rename`'s.

### Modernization (0.7.0)

- **AC-137** — Given an SDK-style .NET Framework library, then `dotnet_convert_project kind=target` defaults to the
  migration plan's target. With `apply=true` it restores, reloads, compares, and lists the new errors by target
  framework.
  - A classic project is refused, naming `kind=sdk_style`.
  - A target the SDK in use cannot build is refused, naming the SDK.
- **AC-138** — Given a web.config with app settings, a connection string with a password, a secret app setting and a
  `Web.Staging.config` transform, then `dotnet_appsettings` into a console project:
  - previews the files, and with `apply=true` writes `appsettings.json` and `appsettings.Staging.json`;
  - adds their `CopyToOutputDirectory` items;
  - writes the secret app setting, the connection string with a password and a URL with user information as `""`;
  - writes a connection string with integrated security as it is;
  - lists `dotnet user-secrets set "<key>"` for both, without values;
  - lists the `ConfigurationManager` reads of each key with file and line;
  - keeps an existing key's value and lists it;
  - leaves the config files unchanged.

  `dotnet_config_inspect` keeps its read-only annotation.
- **AC-139** — Given a package set by `PackageReference`, by `Directory.Packages.props` and by `packages.config`,
  then `dotnet_upgrade_package` changes the version where it is set:
  - in a classic project, its `HintPath`s and existing binding redirects too;
  - with `apply=true`, it restores, reloads and lists the new errors;
  - it lists the changed API the code uses.

  Under `--offline`, only versions in the local caches are offered.
- **AC-140** — Given code, in a project multi-targeting `net48` and `net10.0`, with these uses of catalog entries:
  - `HashAlgorithm h = new SHA256Managed()`;
  - `var h = new SHA256Managed()`, used only through `SHA256` members;
  - a field declared `SHA256Managed`;
  - `Hash(new SHA256Managed())`, where `Hash` has overloads taking `SHA256Managed` and `HashAlgorithm`;
  - `x is SHA256Managed` on a `var` local;
  - `new RNGCryptoServiceProvider()`.

  Then `dotnet_replace_api`:
  - replaces the first, second and sixth;
  - leaves the field, the overloaded call and the type test, and lists each with its reason;
  - with `apply=true`, gives a check with no new diagnostic on either target.

  `dotnet_portability` and `dotnet_legacy_inventory` give the entry id where one applies.

### Evals and release 0.7.0

- **AC-141** — Given the nine eval tasks, 3 runs per arm on Haiku 5.5, then:
  - each task's tool is chosen in at least 2 of 3 Farol runs;
  - Farol's success rate is not lower than grep + build's.
- **AC-142** — Given 0.7.0, then these say 0.7.0: the version, CHANGELOG, READMEs, wiki and `server.json`. The
  surface snapshot shows the new tools, the benchmarks hold every target, the smoke tests pass, and AC-36 asks a
  person for V1–V6.

### HTTP (0.8.0)

- **AC-143** — Given `--http`, then Farol listens on 127.0.0.1 and ::1 at the port. A client with the token lists the
  same tools, prompts and resources as over stdio, and gets the same answers.
- **AC-144** — Given any request below, then it is refused with the status given, the checks running in the order
  `Host`, `Origin`, token:

  | Request | Status |
  |---|---|
  | A `Host` other than loopback with Farol's port, with or without a token | 403 |
  | Any `Origin` header, a preflight request included, with or without a token | 403 |
  | No token, a wrong token, or the token only in the query string | 401 |

  No response carries CORS headers.
- **AC-145** — Given any setting below, then Farol does not start, and says why:
  - `ASPNETCORE_URLS`, `--urls` or a Kestrel endpoint;
  - a port in use, named in the error;
  - a configured token under 32 characters.
- **AC-146** — Given no `Farol:HttpToken`, then:
  - Farol generates a token and writes it readable by the user only (the ACL on Windows, mode 0600 elsewhere);
  - it reuses the token on the next start;
  - the token appears in no log.
- **AC-147** — Given `--http-port 0`, then Farol serves on a free loopback port, writes its URL and process id to
  `Farol/http/<port>.url`, and removes the file when it stops. Given a file left by a process that no longer runs,
  then the next start removes it.
- **AC-148** — Given the HTTP transport, then build and test run as tasks in both forms, and `notifications/tasks`
  arrive on the listen stream. This is tested end to end on the legacy fixture (Windows) and the modern one (Linux)
  in CI.
- **AC-149** — Given 0.8.0, then these say 0.8.0: the version, CHANGELOG, READMEs, wiki and `server.json`. The
  benchmarks meet the HTTP NFR and every earlier target, and the smoke tests include a client over HTTP.

## Deferred Decisions

| Decision | Fallback chosen now | Revisit when |
|---|---|---|
| The multi-user gateway (OAuth, several users, routing) | Local HTTP for one user | A team asks to share one server |
| Replacing a type's uses with an extracted interface | The interface only | A task or a user needs it |
| Pull members up in Visual Basic | Refused | Roslyn ships a VB provider |
| Caching heuristic and binary-log loads | Only MSBuild loads | A heuristic load on a large solution is measured over 10 s |
| ASP.NET Core application rewrite, and the MVC to ASP.NET Core map | Obsoletions with a same-meaning replacement only | A project already rebuilt on ASP.NET Core is in an eval task |

## Open Questions

None. The three questions of the draft were decided on 2026-12-18 (process log).
