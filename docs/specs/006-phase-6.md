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
- 2026-12-18 — **Slice 0: Roslyn's options services can be supplied.** A spike against Roslyn 5.12 on
  `tests/fixtures/modern/Modern.slnx`, loaded by `MSBuildWorkspace`:
  - **How.** A MEF container from `MSBuildMefHostServices.DefaultAssemblies` (read by reflection, as the type is
    internal) plus Farol's own parts. A `ConventionBuilder` exports a factory per service as an
    `IWorkspaceServiceFactory` whose `ServiceType` is the internal interface. Each factory returns a `DispatchProxy`
    of that interface, and the proxy builds the options by reflection. `MSBuildWorkspace.Create` takes the host
    services. `dotnet_extract_interface` and `dotnet_pull_members_up` are built this way, not on `SyntaxGenerator`.
  - **What ran.**
    - Extract interface wrote the interface to a new file, and the type implements it.
    - Pull-up's two direct actions need no options: to an interface (the declaration only), and to a base class (the
      member moves).
    - Its dialog action, with options of Farol's, pulled two members at once, one of them as abstract, with an
      `override` left in the type.
    - Extract class wrote a new abstract base in a new file, with one member abstract.
  - **The brittleness:** three internal interfaces and five internal constructors, read by reflection. Edge Cases says
    what a Roslyn upgrade that breaks them does.
  - **Action titles.** The spike's came out in pt-BR, as its build kept Roslyn's satellite assemblies, and the
    equivalence keys are the same text or empty. Farol builds with `SatelliteResourceLanguages=en`, so its titles are
    Roslyn's English ones. It picks an action by provider and English title, as `dotnet_extract_method` does, and
    tests fail when a Roslyn upgrade renames one.
  - **What the spike turned up** is in Edge Cases, marked *Slice 0*: inline method throws on an `#if` body;
    introduce parameter's direct form breaks callers; introduce variable names the local `d`; extract class refuses a
    type with a base class; new files are block-scoped.
- 2026-12-18 — **Slice 0: the SDK over HTTP.** A spike served Farol's tools from `ModelContextProtocol.AspNetCore`
  (`WithHttpTransport`, `MapMcp`) on a copy of the modern fixture, and drove it with raw JSON-RPC over HTTP, on
  2.4.0 and 2.5.0.
  - **Protocol 2025-11-25** works as it is. `initialize` returns a session id, 22 characters of base64url. A
    `dotnet_build` task is created, followed by `tasks/get` and read by `tasks/result`.
    `notifications/tasks/status` arrive on the `GET` stream. A second session's `tasks/get` of the first session's task
    gets "Unknown task".
  - **Protocol 2026-07-28** has no session over Streamable HTTP. A server that keeps sessions refuses it with
    `-32022`, and `StatefulForInitializeClients` serves it statelessly. Then:
    - every Farol task failed with "An error occurred.". Its call ran to the end, but the outgoing filter read the
      registry from the request's services, which the SDK had disposed;
    - with the registry from the root services, the build task completed;
    - `notifications/tasks` still never came. They were sent through the `tools/call`'s request, long closed, and
      both SDK versions answer `subscriptions/listen` at once, which unsubscribed it;
    - with the listen held open in Farol's filter and the notifications sent through it, the listen stream carried
      the acknowledgement, two progress updates and `completed`. The client's cancel ended it.

    These are the three changes "Sessions and tasks" now lists. The patches were the spike's only and are reverted.
  - **2.5.0 behaves as 2.4.0** in all of this, and ships no task types. Farol stays on 2.4.0, whose
    `ModelContextProtocol.AspNetCore` exists.
  - **Neither validates `Host` or `Origin`**, as noted before; Farol does (AC-144).
  - **A side note.** A host started by `dotnet run` passes its MSBuild environment to the builds it starts, and the
    spike's `dotnet build` then failed with `MSB4216` against the SDK 11 targets. Started as `dotnet <dll>`, as clients
    start Farol, the same build succeeded.
- 2026-12-18 — **Slice 0: the cached load's mechanism, candidate A, on the fixtures.** A spike loaded each fixture
  with `MSBuildWorkspace` and a binary logger, rebuilt the solution from the log, and compared the two, project by
  project. It compared documents, additional files, analyzer configs, references (project references included),
  analyzers, preprocessor symbols, language version, documentation mode, compilation options, and a full compile's
  warnings, errors and generated trees.

  | Fixture | Projects | MSBuild load | From the log | Differences |
  |---|---|---|---|---|
  | modern (SDK-style, `net10.0` and `net48`) | 4 | 3.1 s | 0.18 s | 0 |
  | legacy (classic, VB, WebForms, WPF) | 6 | 4.9 s | 0.13 s | 0 |
  | generators (a generator built in the solution) | 3 | 3.6 s | 0.20 s | 0 |

  Getting to zero took four fixes, now in the Domain Model:
  - Basic.CompilerLog's `SolutionReader` threw on the unbuilt legacy fixture, as a classic project's references name
    files under `bin` that do not exist yet. Roslyn's command-line parsers replace it.
  - A classic project's output is matched to its referrers' `bin` path by file name.
  - VB's implicit `mscorlib` comes from `/sdkpath`.
  - The paths are normalized, and the documentation mode set to `Parse`.

  Only a type named `Microsoft.Build.Logging.BinaryLogger` made the BuildHost write a log. Another type with the same
  `Parameters` wrote none, and `MSBuild.StructuredLogger`'s type is in another namespace.

  **The corpus half of the gate is not run yet.** The machine was busy with another session's eval round on Umbraco:
  a Farol host at 3 GB and about 15 MSBuild nodes. Timing then would be skewed, and a load could disturb that round.
  The corpora, the first two cached-load targets, memory, 0.5.0's measures and the refactoring profile wait for a
  quiet machine. Slices 1 and 2 do not depend on them and go first, as the plan's order allows.
- 2026-12-18 — **Slice 0: VS Code.** Version 1.148.0 is installed, with no extension.
  - Its command line has `--add-mcp <json>`, which writes to the user's profile, and `code chat <prompt>`, which runs a
    prompt in a chat session on the signed-in user's Copilot account.
  - The smoke test therefore registers Farol in the fixture copy's `.vscode/mcp.json`, never in the user's profile.
    AC-129's four checks are run by the maintainer in slice 4, as V1–V6 are: an agent's run on someone's account is
    theirs to start.
  - Whether VS Code declares the tasks extension on `tools/call` is read from Farol's usage log of that run
    (`clientInfo` and the call's capabilities).
- 2026-12-18 — **Review 4 (Claude Sonnet 5.5, read-only) of slice 0's entries: "approve after fixes".** I applied:
  1. Candidate A is chosen on the fixtures only. The corpus half confirms or reverts it, candidate B is the fallback,
     slice 3 waits for it, and "a quiet machine" is defined in Integrations.
  2. A reference that matches more than one project, or a missing file that matches none, leaves a load uncached
     (AC-127). The gate counts them, and compares analyzer diagnostics too.
  3. The logger type: a test fails when a Roslyn upgrade stops writing the log, and a log cut short is not cached.
  4. A held listen ends when its tasks are notified, when its request is aborted, or after the task retention, and 16
     at most are open (AC-148).
  5. The shared namespace of 2026-07-28 clients is a decision, and AC-148 tests it.
  6. AC-133, AC-134 and AC-135 cover the namespace style, the local's name and the base-class refusal, with their
     error codes. The introduce-parameter check reads the changed documents only.
  7. What a Roslyn upgrade that breaks the options services does (Edge Cases).
  8. Shorter log entries, and the maintainer named for AC-129.

  Not applied: a test of the SDK's listen behavior of its own. AC-148 runs the held listen end to end, and Farol's
  filter answers the listen itself, whatever the SDK does.
- 2026-12-21 — **Slice 1: leaner answers.** What the contract left open, as built:
  - **"Fits"** is decided on the whole list, where the list starts, so every page of a cut list leads with the counts.
  - **Counts lines** come directly before their list, after the verdict and the lines on what was checked. They name at
    most 8 ids or projects and 5 files, and say how many more there are. The structured output carries the same.
  - **Load issues when grouped:** `LoadIssues` still carries the first issues, as far as 0.5.0 listed them.
    `LoadIssueGroups` is null when the issues fit. An issue alone in its group keeps its own message.
  - **What is abstracted** in a message: known projects, paths and file names, quoted names, versions, the package
    before a version, and numbers. Codes such as `NU1603` and advisory URLs stay.
  - **Previews:** the summary counts files and changed lines for at most 8 projects. A file larger than the budget is
    cut, with the lines left out, and the next page starts at the next file. The diff after an apply is cut by lines, as
    in 0.5.0.
  - **A page always moves on:** the first entry of a page is written even past a small budget.
  - **Review 5 (Claude Sonnet 5.5, read-only): "not ready to commit"**, with three must-fix findings and five should-fix
    ones. All eight held and are fixed. The one that mattered most: reading a preview's second page after a file had
    changed recorded the new content, and `apply=true` then wrote a change its first page never showed. A later page is
    now refused with `conflict` when a file changed since the first. I left one nit: whether issues fit depends on the
    status lines before them, so near the limit one call can list what the next one groups.
- 2026-12-21 — **Slice 2: text selection.** What the contract left open, as built:
  - **One target framework is enough.** A text position is read in each target framework of its file, and the first
    where an identifier starts the match answers. Code that `#if` leaves out of one is so found in another.
  - **`dotnet_test affectedBy` and `dotnet_outline`** resolve symbols the same way, so they take `path:text` too.
  - **While the workspace loads**, a text position waits for the load: the index holds no syntax.
  - **Markup:** `Default.aspx:text` is refused with the code-behind position to use instead. `Default.aspx:12` still
    fails as a name nothing matches, as in 0.5.0.
  - **In `dotnet_code_actions`** the match gives a line and column, so the answer is that position's and not the
    selection's. `text` with `line` or `column`, and `startLine` without `text`, are refused.
  - **Review 6 (Claude Sonnet 5.5, read-only): "not ready to commit".** Its must-fix held: `path:GetTotal` in a file
    that has only `GetTotalAsync` named that method, and a rename would have written it. A text that ends inside the
    identifier it starts on is now refused. Also fixed: `var` names no variable and is refused, where the contract's
    letter gave the inferred type; a framework where the identifier binds to nothing no longer stops the search; the
    reason given is the text's own rather than the `#if` one; `@value` and `[Class]` may be given without the escape.
- 2026-12-21 — **Slice 5: inline method and introduce.** Slice 0 ran each provider once; more probes on hard cases
  changed the contract:
  - **Roslyn's inline only takes private methods** with a body of one expression or statement, called within their own
    type. Farol makes the method private in memory, so one of any accessibility works, but its calls must still be
    within the type. A call from another type, or in the other language, is refused.
  - **Roslyn moves code as it is written, and the result can compile and mean something else.** The probes gave:
    `other.Total(7)` inlined on `this`; a caller's parameter `price` in place of the field `price`; `Half(5)`, 2.5 as
    a `decimal`, inlined as `5 / 2`; `Name(object)` replaced by `Name(int)`; a nested type's `rate` in place of the
    outer one. A clean check shows none of them. So Farol compares what the code names, and the types its operators
    work on, before and after each call, and refuses a call that loses any of it.
  - **Introduce parameter** gets the same comparison at every call. A call in the other language is refused with
    `overload=true` suggested, where the draft said "in both languages": Roslyn leaves such calls untouched, and a C#
    expression pasted into VB can mean something else (`/` on integers).
  - **Introduce variable** is refused when something the expression reads is written before the value is used, a loop's
    turns included: Roslyn moves `left > 0` out of `while (left > 0)`, which then never ends.
  - **Multi-targeting.** Both providers follow a parameter into the same file of the project's other target frameworks,
    where inline throws and introduce parameter writes it untranslated. They run without those projects, and the
    compiler checks the result in every framework.
  - **`allOccurrences`** works for a parameter too, as Roslyn offers it.
  - **Notes, not refusals:** a call whose effect Farol does not know, between the point a value is computed and its use;
    an expression a caller now evaluates before the call; a public signature that changes; and comments that are lost.
  - **Review 7 (Claude Sonnet 5.5, read-only, by experiment): "not ready to commit".** Its 14 must-fix cases all held:
    comparing what the code names does not say when it runs or what it writes. The checks on locals alone were replaced
    by one analysis (`MovedCode`) of what an expression reads, what is written before it is used, and whether the use
    is conditional, repeated or deferred. Refused since then:
    - an argument that runs code and that the body uses never, only sometimes, many times or in another order;
    - a body that writes its own parameter, a struct passed by value included, takes its `nameof`, or is told its
      caller (`CallerMemberName`);
    - a value kept across a write to a field, a property, an element or a collection it reads;
    - an expression that can fail or runs code, taken out of the branch that guarded it (`s != null && s.Length > 6`,
      which the first version allowed with a note);
    - an expression of an interface's default method, or of a lambda's own parameter, made a parameter.

    Its false refusals held too: `List<T>.Count` now counts as the `IReadOnlyCollection<T>.Count` it implements, and
    several occurrences on one line no longer matter with `allOccurrences`. A `#pragma` next to a removed method stays,
    and a method kept by `callSite` is not reformatted. A primary constructor's parameter counts as a member.
  - **Review 8 (the same reviewer, on the fixes): still "not ready to commit".** The 14 cases held; new ones did not,
    all confirmed by experiment. Most came from treating every call as unknown and from not looking at what runs
    before the moved code. The analysis now reads the bodies of the methods it calls, four levels down, so it knows
    what they write, and it refuses more for certain and notes less. Refused since then:
    - an argument that runs code and is read more than once, passes a value read before it (`_count + x` with
      `Next()`), or swaps places with another that runs code; an `in` parameter's argument that would not run;
    - a value that differs at each run (`Guid.NewGuid()`, the time, a new object) used once for several;
    - `items.Count()` kept across `items.Add`, and a variable a local function or a lambda writes;
    - an expression whose own write would come before a read (`Show(n, ++n)`);
    - a constructor that is told its caller.

    False refusals fixed: a body in parentheses, with `!` or `checked`; a division by a constant other than zero;
    `Math`; `ToString()` on a struct.
  - **Review 9 (the same reviewer, on the second fixes): two blockers left**, one cause: the analysis followed what a
    called method writes, but not what it reads, and did not open properties or constructors. It now traces both, in
    methods, accessors and constructors, maps a parameter to the caller's argument, and leaves out the callee's own
    locals, which had caused a false refusal.
    - **Merging two `rng.Next(10)`.** I had kept it, with a note, as the caller asked for every occurrence. The
      reviewer's point holds: `Guid.NewGuid()` was refused on the same request, and with `apply=true` nobody reads the
      note before the write. Random numbers and timestamps are refused too.
    - **Merging two copies** (`ToList()`, `Split(',')`) gets a note, not the refusal the reviewer asked for:
      `s.Split(',')[0] + s.Split(',')[1]` is what the tool is for, and only code that changes the copy would notice.
  - **The limits that stay:** aliases are not followed, so a write through another reference to the same object is not
    seen; and a call into code outside the project's source gives a note, not a refusal.
  - **Releases.** The branch now holds 0.7.0 tools before 0.6.0 is out, as slice 3 waits for a quiet machine. Slice 4
    either cuts 0.6.0 without this commit or ships these tools in it, which is the maintainer's choice.
- 2026-12-21 — **Slice 6: extract interface and pull members up.** What the contract left open, as built:
  - **Farol's host serves every load.** The parts that answer Roslyn's dialogs are in the services all three loaders
    create their workspace with. Outside the two tools, a dialog is answered as cancelled. If a Roslyn upgrade breaks
    the reflection, the workspaces keep Roslyn's own services and only these two tools fail.
  - **The lightbulb hides Roslyn's pull-up.** With the services supplied, `dotnet_code_actions` began to list
    "pull member up", which has none of the checks below.
  - **A pull that would compile and mean something else is refused.** Farol compares what the code names before and
    after, in the changed files and in those that use the members. The probes gave: a `new` field that hides the
    base's, `base.Name`, and a call left in the type that picks another overload.
  - **A pull that would not compile is refused**, with the first errors: a private member left behind or still used by
    the type, and a sibling that does not implement an abstract member. Farol does not change accessibility.
  - **The default members of an interface** are the public instance ones the type itself declares. Roslyn also offers
    static ones, as `static abstract`, which old frameworks cannot run, and the ones the compiler writes in a record.
    A static member that is named is refused.
  - **One overload** can be named with its parameters: `Save(int)`.
  - **Layout.** Roslyn leaves blank lines where a member was, and mixes line breaks. Farol removes the blank lines the
    change leaves, unless that changes a token, and a file with one kind of line break keeps it.
- 2026-12-21 — **Review 10 (Claude Sonnet 5.5, adversarial, against the built server) of slice 6: "not ready to
  commit".** It ran the results, and ten findings held up. As fixed:
  1. The checks read only the files that name the member or the base, in one target framework. They now cover every
     type below the destination and every file that writes a pulled member's name, in every target framework.
  2. An override pulled to a base changed what `$"{this}"` prints in a type below it, with no code naming it. Farol
     compares the member each type below runs for every virtual and interface member, and refuses a difference.
  3. `Describe(this)` infers another `T` from the base. A generic call now counts with its inferred types.
  4. An SDK-style project that lists its files, or links one from outside its folder, gets the new file listed. When
     the item is not a plain one-line `Compile`, the change is refused.
  5. A member inside an `#if` of its type is left out of an interface, with a note, and refused when it is named.
  6. A pulled initializer runs after those left in the type. When it runs code or reads state, the answer has a note.
  7. A generic type can get a new base class: the moved members' IDs are read from the new type.
  8. `#nullable` in the type's file goes to the new one, when it differs from the project's setting.
  9. A new type whose name other files take from an import (`IDisposable`) is refused with `conflict`.

  Not changed, as nothing breaks: a comment after `a = 1, b = 2;` stays with both fields; a blank line can move past
  an `#endif`; `Option Strict` is not copied to a VB interface, which has no code; an added line in a file that mixes
  line breaks can take the other kind. One call failed without a message right after a `dotnet build`, and five more
  runs did not repeat it: its cause is not known.
- 2026-12-21 — **Review 11 (Claude Sonnet 5.5, adversarial) of review 10's fixes: "not ready".** All of its findings
  held up. As fixed:
  1. Code can run a member it does not name: `foreach`, a deconstruction, `await`, a collection initializer, a query,
     an indexer. These are compared too, and the files with that syntax are read. A collection expression (`[1, 2]`)
     is not covered.
  2. A static field of a generic type is refused when the base would share it among the type's constructions.
  3. A public member pulled from a record gets a note, as `ToString` then writes it in another place.
  4. The inferred types added by review 10 made every generic method called with concrete types a refusal. The key now
     follows the member that moves.
  5. A pull into a base in a multi-targeted project was refused for a `using` that Roslyn left when it merged the
     target frameworks. The base's other target frameworks now leave the working copy, as the type's do.
  6. `IRepository` does not clash with `IRepository<T>`; a `None` item is not a `Compile` item; `abstract=true` on a
     virtual member is refused with its reason; `Type.this[]` finds the indexer.
  7. A file that does not change is compared only where it writes a pulled name, whole words only. The reviewer
     measured 10 to 16 s for a member called `Name` that 400 files write. The files are now compared in parallel,
     half the cores and at most eight at a time: 1.4 s on my machine, from 10.3 s.
- 2026-12-22 — **Slice 7: decisions.**
  - A transform's `SetAttributes` with `Match(key)` or `Match(name)` is applied like `Replace`: it is the form Visual
    Studio's own templates use to change one value.
  - Secrets of a transform are named as environment variables (`ConnectionStrings__X`), with the user-secrets command
    for development only, since .NET reads user secrets in Development alone.
  - A transform called `Debug` or `Release` gets a note: .NET reads the file by environment, not build configuration.
  - `Microsoft.NET.Sdk.Worker` copies appsettings files as `Microsoft.NET.Sdk.Web` does, so it gains no items.
  - The config file and its transforms are inputs of the change: an apply is refused when one changed since the preview.
  - `kind=target` restores with the SDK even when Visual Studio is there, as only the SDK's version was checked. The
    restore's `NU` warnings are shown, since one says a package fell back to .NET Framework's assemblies.
  - What only .NET Framework has is conditioned to it: assembly references by name, `DisableImplicitFrameworkReferences`,
    the shared output folder `sdk_style` keeps (two targets would overwrite each other) and VB's `MyType`.
- 2026-12-22 — **Review 12 (Claude Sonnet 5.5, adversarial) of slice 7: "not ready".** All of its findings held up. As
  fixed:
  1. The diff showed secrets that an existing appsettings file already had, on the lines around a change. A diff now
     shows every string value and comment that was there as `***`. No name says for sure that a value is not a secret.
  2. An XML error's message quotes the file, a password included. Only the line and position are told now, and only the
     kind of a transform's locator.
  3. A shared access signature in a URL and a `Bearer` or `Basic` header value are secrets, for
     `dotnet_config_inspect` too. Webhook addresses and `auth` keys join the values to check by hand.
  4. When something may turn the SDK's default items off, the project gets `None Remove` and `None Include`, which hold
     either way.
  5. A transform's `Match` compares keys by case, as XDT does.
  6. `net10`, which NuGet reads as .NET Framework 1.0, is refused, naming `net10.0`.
  7. Projects that reference the retargeted one and could not any more are named before the change is written. Their
     compiler errors alone pointed elsewhere.
  8. VB's `MyType` stays on .NET Framework, which removed the four errors on the fixture's library.
- 2026-12-22 — **Slice 8: decisions.**
  - The catalog has 15 entries, all of `SYSLIB0021` and `SYSLIB0023`, checked by a test against the reference
    assemblies of .NET Framework 4.6.2 and 4.8 and of .NET 10. An entry's id is the old type's name. None needs a
    package.
  - A new object used only as the receiver of a call (`new SHA256Managed().ComputeHash(x)`) is replaced too: it is the
    `var` shape without the variable.
  - VB's `Dim hash As New SHA256Managed()` becomes `Dim hash As SHA256 = SHA256.Create()`, for a local.
  - `dotnet_upgrade_package` runs as an MCP task, as `dotnet_convert_project` does: it restores and reloads.
  - A property that sets the version is changed where it is defined, with a note of the other packages that use it.
  - `packages.config` gains no package. What the new version needs and the file lacks is a note.
  - A folder feed's package was never extracted, so `dotnet_package_api` could not read one. It is now.
- 2026-12-22 — **Review 13 (Claude Sonnet 5.5, adversarial) of slice 8: "do not ship".** All of its findings held up.
  As fixed:
  1. **An object that goes on as another type** can be cast back or tested anywhere, and it was: an
     `InvalidCastException` at run time after "no errors introduced". Such a use is now left when the solution asks
     for a type of the same family: a cast, a test, a type argument, an alias, or `GetType()` and `ToString()` on it.
     The family counts because `Create()` returns one of the old types on .NET Framework. What Farol cannot see, such
     as a log of type names, is a note. A conversion to `dynamic` is always left.
  2. **XML edits** broke an element with `>` in an attribute or a comment inside, and wrote `&` unescaped. Mixed content
     is refused, values are escaped, and the result is parsed before it is offered.
  3. **Only files the project reads** are changed: the nearest of each `Directory.*` file and what they import by a path
     Farol can tell. A `VersionOverride` changes alone.
  4. CDATA in a config file is hidden in the diff, as attributes and text were.
  5. **API changes**: a type forwarded to a dependency and a member moved to a base are not breaks. A constant's, enum
     member's or optional argument's new value is one, and so is a changed constructor.
  6. Versions set per target framework become one with a note. The default never goes below what is installed. A
     transitive package pinned centrally can be changed. Lock files are named, and put back on cancel.
  7. A comment inside the replaced expression, and an alias, leave the use as it is.
- 2026-12-22 — **Review 14 (Claude Sonnet 5.5, adversarial) of those fixes: "not ready".** Its findings held up. One of
  its proposals did not:
  1. **Where an object may go.** `object`, `IDisposable` and other types outside the family hid every later question
     about its type. A use that goes on as one of them is now left. `GetType()` on the family's types, `ICryptoTransform`
     included, is looked for in every file.
  2. **Text made from the object** (`ToString()`, interpolation, `TypeName`) is not looked for outside the variable
     itself. The review asked for it. I decided against it: the list of ways to print a type name has no end, and the
     search bound every `ToString()` of the solution. The note says what was not looked for. On 3,000 files made to be
     the worst case, a repeated call went from 11.8 s to 5.6 s on a busy machine.
  3. **A shared property** also sets packages in projects that do not use the upgraded one. Those are now named, and
     compared after the apply.
  4. **An import with a condition** is not followed, unless the condition only asks whether the file exists.
  5. **The API comparison** missed what a new version asks of the code's own types: a member to implement, a base now
     sealed. It also missed generic constraints, indexers and operators. An extension method that changed class is
     "moved", and a field that became a property is "changed".
  6. A creation inside an expression tree is left.

- 2026-12-22 — **Slice 0: the cached load is a no-go.** The corpus half of the gate ran on GitHub's `windows-2025`
  machines, four cores that nothing else used, since this machine was never quiet. The baseline is this branch's code,
  not a 0.5.0 build: the load and the warm-up are the same in both.
  - **Candidate A fails.** On Umbraco the log held 3 compiler calls for 30 projects, and on DNN the load wrote two logs.
  - **Candidate B is exact.** A record of the solution, 268 KB for DNN's 80 projects and 342 KB for Umbraco's 30, was
    built again in 1.2 s and 2.5 s. Projects, documents, references, options, compiler diagnostics and the analyzer
    diagnostics of the edited projects had no difference on either corpus, and no verification load differed.
  - **It misses both start targets on both corpora.** The slowest of three runs each, from the server's start, with
    the verification load running:

    | Measure | DNN: load, cached | Umbraco: load, cached | Target |
    |---|---|---|---|
    | First `dotnet_check` after an edit | 30.1 s, 14.2 s (47%) | 24.1 s, 14.2 s (59%) | 40% |
    | First `dotnet_rename` preview | 46.1 s, 32.7 s (71%) | 59.7 s, 50.8 s (85%) | 50% |
    | Memory, with the build hosts | 1,096 MB, 1,537 MB (1.40×) | 1,449 MB, 1,368 MB (0.94×) | 1.5× |

    The solution is there after 2 to 4 s, but the compiles that follow are what a first answer waits for, and they
    share the machine with the verification load.
  - **What I decided.** The targets were set before the measures, so I keep them: the cached load leaves 0.6.0 and goes
    to Deferred Decisions, with AC-123 – AC-127. I had already written much of slice 3 when the numbers came; that is
    no reason to ship it, and it stays unmerged in the local branch `cached-load-parked`. The refactorings' first-call
    cost is still cut in slice 3, as the plan says for either outcome.

- 2026-12-22 — **Slice 3: where a refactoring's first call goes, and what cuts it.** Measured on the same machines as the
  gate, two runs of each step and two to five of each setting.
  - **It is Roslyn's code running for the first time.** Finding the symbol took 12 to 30 s right after a load and 0.3 to
    0.5 s once every project was compiled. Compiling them took 11 to 14 s on four cores however it was ordered. A rename
    needs nearly all of them, so searching in fewer projects saves nothing.
  - **Dynamic PGO is off** (`TieredPGO`). Its counters slow the first run. The slowest of three runs, from the server's start:

    | Measure | Umbraco: with, without | DNN: with, without |
    |---|---|---|
    | First `dotnet_check` after an edit | 15.6 s, 11.4 s | 39.9 s, 32.1 s |
    | First `dotnet_rename` preview | 35.1 s, 23.3 s | 55.8 s, 42.2 s |
    | A rename on a warm server | 3.6 s, 2.9 s | 4.2 s, 3.8 s |

    `DOTNET_TieredPGO=1` in the client's configuration turns it back on.
  - **Not taken.** A larger first generation of the collector changed little, and so did the server collector, tried on
    precompiled code only. Precompiled Roslyn (ReadyToRun) with PGO on made warm renames slower, 4.6 to 5.2 s against
    2.6 to 3.3 s on Umbraco. With PGO off it did not, and its first rename came 16% sooner on DNN and no sooner on
    Umbraco, by the slowest of three. It needs a package per platform, seven in all, so it stays out of 0.6.0.
  - **`dotnet_rename`** searches the references for its binding check while Roslyn computes the rename, since they are
    those of the solution as it was. The benchmark, not this spike, measures it.
  - **The warm target is 5 s at p95,** on both corpora. I set it from the measures before these changes, 2.8 to 6.6 s.
    The plan wanted it logged before the slice started; I set it after the PGO spike's Umbraco half, before any
    benchmark of renames.
  - **The cached load, again.** Deferred Decisions says to measure it when compiles get cheaper, so I did, against
    0.5.0's settings and the same targets. By the slowest of three, the first check takes 39% (Umbraco) and 37% (DNN);
    by the median it takes 42% on both, over the 40%. The first rename takes 61% and 56%, over its 50%. It stays
    deferred.

- 2026-12-22 — **Review 15 (Claude Sonnet 5.5, adversarial) of slices 0 and 3: "ship after fixes".** The no-go and its
  numbers held up. All of its findings did too:
  1. DNN's first rename named an overloaded method, so the benchmark would have timed a list of candidates. It names the
     method by id, and an ambiguous answer now fails the run.
  2. "Warm calls take the same time" had been measured for renames only. The claim is gone until the whole benchmark has
     run with and without PGO.
  3. The check's 39% and 37% were the slowest of three; the medians miss the target. Both are said now.
  4. The precompiled variant's numbers were corrected, and what it does to warm renames was added.
  5. When the rename fails, the reference search beside it is cancelled and waited for.
  6. The deferred targets are marked where they stand, and the cached load has a new trigger.

- 2026-12-22 — **Slice 3: what the first benchmark of renames found.** The whole benchmark ran on one commit with and
  without dynamic PGO.
  - **PGO.** Without it, a start to the first rename took 27 s against 57 s on Umbraco and 45 s against 59 s on DNN.
    The rest is mixed: every other target is met either way, some measures are better without it and some worse (DNN's
    slowest check 0.95 s against 0.71 s, its slowest rename 3.43 s against 3.08 s). One run each, on machines that
    differ, so I claim the first answers only.
  - **The warm rename missed its target** on Umbraco, 5.37 s at p95. The target stays. The binding check compiled the
    renamed projects one file after another; the files are now bound side by side.
  - **A defect in three tools.** DNN's `RoleInfo` and `PortalSettings` were refused, because the output of a source
    generator uses them. `dotnet_rename` counted those uses as broken, `dotnet_move_type` looked for their file, and
    `dotnet_change_signature` rewrote them. All three now leave them to the generator, which writes them again from the
    changed code, and say so.
  - **A symbol only generated code declares** was not found by name, since the declaration index covers a project's
    files. It is looked for in the generators' output, after the referenced assemblies: that search compiles every
    project that has a generator, which a framework type's name should not cost. The parked cached load failed a test
    with the same message, so its cause was probably this and not the cache.
- 2026-12-22 — **Review 16 (Sonnet), of that fix: rejected, rightly.** My first version said the check after the apply
  covers the generated uses. It did not: `dotnet_check` dropped generated files from what it binds, so a generator with
  the old name written in it broke without a word.
  - `dotnet_check` now runs the generators again in the projects whose generated code used what changed, and checks what
    they write. A project checked whole gets the same when the load's generated code no longer fits.
  - Rename, change signature and move type refuse a symbol only generated code declares, which the new search by name
    had made reachable. `dotnet_inline_method` refuses to remove a method generated code calls, where it would have
    failed. `dotnet_introduce` notes the generated callers it leaves.
  - Left as it is: a binary log's load keeps the generators' output as files and never runs them again.

- 2026-12-22 — **The cached load, measured a last time: precompiled Roslyn and no dynamic PGO.** Five runs of each
  against 0.5.0's settings, same gate. By the slowest run, the first check takes 29% (Umbraco) and 27% (DNN), under the
  40%. The first rename takes 52% and 42%, over the 50% on Umbraco. Memory stays under 1.5 times. Still a no-go, by two
  points on one corpus, and I do not move the target for it. It also needs a package per platform, which is a decision
  of its own. The code stays parked, and this is the combination to start from.

- 2026-12-22 — **Slice 3 closes with the warm rename's target missed.** I timed the phases of every rename of the
  benchmark in the real server, on GitHub's machines.
  - **Where the time goes.** On Umbraco, Roslyn's `Renamer` takes 1.8 to 6.5 s of each warm rename. Farol's binding check
    took 0.3 to 1.0 s of it, so binding its files side by side, my guess of this morning, could not meet the target.
  - **What I kept.** The binding check now puts the renamed files into the compilations the workspace has, instead of
    letting it build them again with their generators. On Umbraco that saves 0.1 to 0.5 s a rename and found the same
    problems (none) in all eight. Before a refusal, the full check still decides.
  - **What I tried and left.** Garbage collection pauses are a fifth to a quarter of `Renamer`'s time on Umbraco. The
    server collector cuts them by about three quarters, and a larger first generation helps on DNN, but the slowest rename
    on Umbraco still took 6.65 s and 7.22 s, against 7.35 s. A collector for the whole server is not changed for that.
  - **The decision.** p95 of seven renames is the slowest one, `ICoreScopeProvider.CreateCoreScope` with 861 references
    in 163 files. The target stays at 5 s and 0.6.0 ships with the miss stated, since holding it would hold back what
    slices 1 to 3 do improve. The benchmark reports the miss, and fails from 9 s on: a workflow that is always red would
    hide the next regression.

- 2026-12-22 — **Review 17 (Sonnet), of the 0.6.0 candidate: not to ship as it was.** It found no new blocker in the
  code, and false statements in the notes, which I corrected (eight tools take a symbol, not seven; which tools have
  `offset`; the rename's times; the README's status). In the code:
  - `dotnet_check` checked what the generators write now, but not a file that uses a generated member whose name changed.
    When generated declarations change, the project and those that see it are now checked whole.
  - `dotnet_rename` no longer plans to move a generated file named after the type.
  - Left: a new declaration that clashes with generated code is not looked for by a check of the changed files, and a
    name nothing declares costs a compile of every project that has a generator.
- 2026-12-22 — **Slice 9, the nine tasks.** I tried each tool on the corpora before writing its task, and built the
  result with the repository's own build. The builds found what the unit tests had not:
  - `dotnet_introduce` lost the indentation, and a comment, of an expression that starts its line. Each use now gets
    back what stood around the expression.
  - With `allOccurrences`, Roslyn replaces the occurrences of the innermost block only. In DNN's
    `CollectionEditorInfoAdapter` that was 1 of 9, and the answer said "every". It now says how many of the member's
    occurrences were replaced.
  - A new file had no license header and its usings above the namespace. DNN's build refuses both (StyleCop), which
    `dotnet_check` does not see without `analyzers=true`. New files now follow the file the type comes from, in
    `dotnet_move_type` too.
  - `dotnet_upgrade_package` told me to remove the imports of MSTest.TestAdapter, whose props moved from `build/net45`
    to one folder for each of several frameworks. It now takes the one NuGet would.
  - `dotnet_config_inspect` shows an appsettings.json, and did not say that `dotnet_appsettings` writes it.
- 2026-12-22 — **Slice 9, choices for the tasks.**
  - The retarget runs on the modern fixture, not on DNN's `DotNetNuke.ContentSecurityPolicy`. With net10.0, NuGet audits
    that project's transitive packages, and an advisory published since the corpus was pinned fails its restore.
  - The appsettings task says that a connection string with a password goes in as an empty string, which is what the
    tool does. `lg05` lets the agent keep the server's name, and the tool does not.
  - There is no calibration or selection. AC-141 asks whether each tool is chosen, so each has its one task.
- 2026-12-22 — **Review 18 (Sonnet), of slice 9's fixes and tasks.** Held and fixed: the blank line below a header was
  lost; a comment about the first using was taken for a header; a header was written twice in a file with no namespace;
  the note on `allOccurrences` claimed more than it knew. In the tasks, also changed:
  - `md09` compiles after the one-line change, so it asks for nothing hard. eShop's `EventBus` to `netstandard2.1` does
    break (language version, System.Text.Json, a trimming attribute) and takes its place, as `em06`.
  - `dg06` checks that `TripleDESCryptoServiceProvider` and every `nameof` stay. `ru07` and `rd10` check the namespace,
    and `rd08` the `pl*` lines of `Localize`.
- 2026-12-22 — **A Roslyn defect the eShop retarget showed.** Farol listed 160 errors for net10.0 that the build does not
  have. A Roslyn workspace shares the tree of a file that two target frameworks compile, and compares their symbols but
  not their language versions, so `record` was read as C# 8 in both. The loaders now give such projects their own trees.
- 2026-12-23 — **Review 19 (Sonnet), of what 0.7.0 says about itself.** Held and fixed:
  - The server's instructions promised that every refactoring changes every C#, VB and markup use; only rename, change
    signature and move do. They had also grown to 2,466 characters, and Claude Code before 2.1.296 reads 2,048. They are
    now 1,931. The eval round of this slice ran with the longer text.
  - `dotnet_upgrade_package` said a package has no `build/<framework>/X.props` when only its `build/X.props`, for any
    framework, applies.
  - The changelog left out the new masking of `dotnet_config_inspect`; five tools run as tasks, not four; the
    maintain-legacy skill did not name `dotnet_upgrade_package`; nine wiki pages were behind.
- 2026-12-23 — **AC-141 is half met, and 0.7.0 ships.** The [round](../../evals/results/2026-12-23-new-tools-haiku.md) has
  the same success in both arms (27 of 27), but the agent chooses three of the nine tasks' tools (`dotnet_appsettings`,
  `dotnet_upgrade_package`, `dotnet_extract_interface`). On the other six it edits by hand, and gets it right. I keep the
  criterion as written and record the miss: spec 005 shipped with one too, and the tools are for people who ask for them
  and for larger changes as well.
- 2026-12-23 — **Slice 9, an intermittent failure on Linux.** About one full suite in 16 failed on Linux, in different
  tests. The harness now shows the server's exception: `SqlException: database table is locked`, from Roslyn's own cache
  on disk. Outside Windows, Roslyn collects what it will write for every solution of the process in one shared
  in-memory database, so two open solutions lock each other out, and the write throws out of the search that made it.
  1. Outside Windows, only the first solution of the process gets that cache. The others work without it.
  2. Windows keeps Roslyn's behavior: each solution has its own database there, and I never saw the failure on it.
  3. I first turned the cache off everywhere. Timings on Umbraco, on a busy machine, had the first rename of a second
     session at 29 and 46 s with the cache and 47 and 103 s without. They are too noisy for a figure, and enough not to
     pay that on Windows, where nothing is broken.
  4. The review (Sonnet) found that my first test passed without the fix, and that a failure to replace the storage
     would have taken the three dialog refactorings with it. Both are fixed.
- 2026-12-24 — **Slice 10: MCP over HTTP.** What the contract left open, as built:
  - **`Farol:HttpDirectory`** is new: tests, and two installations of one user, need a place of their own.
  - **Session ids** are the SDK's: it already makes 128 random bits with `RandomNumberGenerator`. The contract said that
    Farol makes them.
  - **The sockets** are bound, and listen, before the server is built: a port in use is named before anything loads, and
    port 0 gives one port that is free on both addresses. A port taken on either address counts as in use. Farol serves
    on 127.0.0.1 alone where there is no IPv6; I did not build the reverse, a machine without 127.0.0.1.
  - **Requests without a session** may use the same ids at once, so Farol keys them by their own connection. Closing a
    call's request cancels it until it is a task; closing the request is also the only way to end a listen.
  - **A session's end** cancels its running tasks, as nobody can reach them any more. Stopping the server ends the
    listens and cancels every task, so that no open request holds it.
  - **The usage log** counts one session per HTTP session, and one per client name and version for clients without one.
- 2026-12-24 — **Review of slice 10 (Claude Sonnet, read-only): no blocker.** I applied:
  1. A log setting for one provider (`Logging:Console:LogLevel`) turned ASP.NET Core's request lines back on, with a
     token wrongly put in the URL. Farol's rules now replace those settings, whatever they are.
  2. On Linux, `FAROL__HTTPTOKEN` was read as the token and stayed in the environment that builds inherit. Every
     spelling and prefix is now removed, over stdio too, and a test builds a project that looks for it.
  3. A token on the command line is refused.
  4. Two servers that start together on Linux could both bind the port, and the second would crash later.
  5. A cancelled task's listen ended at the cancellation, before the task's last state.
  6. The folder is the user's alone when Farol creates it. On Windows, a token file that another user owns is refused.
     The URL file appears whole.

  Left as they are: a task that ends while its listen opens may be notified twice, which is harmless; and AC-143 compares
  the answer of one tool, as the tools do not know their transport.
- 2026-12-24 — **Slice 11: Claude Code listed no tool over HTTP.** The first smoke run with a real client connected and
  got zero tools. Each tool mirrors `workspace` into the `Mcp-Param-Workspace` header, and its type was string or null.
  Protocol 2026-07-28 allows the header only on an argument of one primitive type, and has clients over HTTP drop a tool
  that breaks this; over stdio they may ignore it, so nobody saw it before. The SDK's .NET client accepts the union, so
  AC-143's test passed.
  - The argument is now a plain string in the schema. It is still optional, and a null still counts as its absence.
  - I kept the header rather than dropping it: AC-29 of spec 001 asks for it, and with the right type clients send it.
  - A contract test holds the type for every tool, and AC-143 now makes a call that carries the header.
  - Run again, two Claude Code sessions on one server listed the 30 tools, found references and built.
- 2026-12-24 — **Slice 11: the HTTP benchmark** runs the warm symbol queries over HTTP and allows their p95 20 ms over
  stdio. They are the fastest calls, where a transport shows; the slow ones take the same time in the engine, so I don't
  repeat them, though the scope says "the same calls". It runs on the two corpora, not on the fixtures as the NFR says:
  their answers are larger, so this asks for more.
  - The first run failed on Umbraco: 50 ms, where 45 were allowed. The servers' logs put the transport at about 1 ms a
    call at p95; the rest was the engine's own time. The stdio server had written the index and the HTTP one had found
    it. HTTP is now held against a new stdio server that finds the same index.
- 2026-12-24 — **Second review of 0.8.0 (Sonnet), nothing above medium.** Fixed:
  1. The README never said how the token gets into `FAROL_TOKEN`, nor that one server works on one repository.
  2. A listen could end on a state older than the task's last, if the task ended between two reads.
  3. A `Farol:HttpDirectory` that ends in a separator was created with the default permissions.
  4. Where a drive has no owner or permissions, Farol now says so and stops, rather than crash.
  5. AC-148 asks for the legacy fixture on Windows, and no test used it: one builds it in both forms.
  6. The benchmark's artifact no longer carries the token of its server.

  Left: on Linux, a build of the same user can read Farol's first environment in `/proc`, as it can read the token file.
  A build already runs with all the user's rights.
- 2026-12-24 — **The SDK's .NET client can fail against a slow server.** When its first request takes over 5 s it falls
  back to `initialize`, but keeps the header of 2026-07-28, and the server refuses the mismatch. It failed AC-143 once on
  a busy runner. The test now waits; Farol has nothing to change.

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
  - The refactorings' first-call cost is measured and cut.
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

- A cached load that answers every tool at start. It was in 0.6.0 until its gate said no-go (process log, 2026-12-22).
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
- **Input stamps.** *Deferred on 2026-12-22: the gate said no-go.* Each file below, stamped by time and size, as the index stamps files today (`IndexWriter`), not by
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
- **Cached load.** *Deferred on 2026-12-22: the gate said no-go.* A solution built from the compiler inputs that the last MSBuild load of the workspace recorded in
  its index. It is used when every input stamp is unchanged.
  - **How the inputs are recorded.** `MSBuildWorkspace` returns a `Solution`, not the compiler's command lines. The
    mechanism is a binary log of the load's own design-time builds (candidate A), chosen on the fixtures. The corpus
    half of the gate then failed it. Candidate B, a serializer of Farol's own, is exact but misses the start targets.
    - **The log.** `OpenSolutionAsync` takes an MSBuild logger. The workspace recognizes a binary logger by its type's
      full name, `Microsoft.Build.Logging.BinaryLogger`, and passes only its path to the out-of-process BuildHost, which
      writes the log. Farol passes a logger type of its own with that name, as it loads no MSBuild in its process; a
      type's identity includes its assembly, so it clashes with nothing if MSBuild is ever loaded. A Roslyn release
      that stops recognizing it writes no log, and a log cut short cannot be read. Either way the load is not cached,
      and Farol's log says why. A test fails when a Roslyn upgrade stops writing the log.
    - **The solution.** Each compiler call of the log is parsed by Roslyn's own `CSharpCommandLineParser` or
      `VisualBasicCommandLineParser`, not by Basic.CompilerLog's `SolutionReader`, which needs every referenced file
      on disk. A reference to another call's output becomes a project reference:
      - by its path;
      - for a classic project, which compiles to `obj` and whose referrers name its copy in `bin`, by its file name
        under that project's folder.

      A reference keeps its aliases and `EmbedInteropTypes`. A reference that matches more than one project, or a
      missing file that matches none, leaves the load uncached, and Farol's log names it.

      A Visual Basic call gains `mscorlib` and `Microsoft.VisualBasic` from its `/sdkpath`, as `BinlogWorkspaceLoader`
      adds them. The documentation mode is `Parse`, as `MSBuildWorkspace` sets it. Paths are normalized: the log keeps
      `targets/../` segments.

  - **Analyzers and generators** are live, loaded from their recorded paths as `MSBuildWorkspaceLoader.PrepareAsync`
    loads them. A generator runs on every edit, as after an MSBuild load. `BinlogWorkspaceLoader` instead runs
    generators once and keeps their output as fixed documents; the cache must not.
  - Only MSBuild loads are cached. Heuristic and binary-log loads are fast already, or come from their own log.
    *filled*
- **Verification load.** *Deferred on 2026-12-22: the gate said no-go.* The MSBuild load that runs in the background after a cached load. It **agrees** when the
  projects, compiler inputs (analyzers included) and load issues match the cache, and **differs** otherwise.
- **Unverified answer.** *Deferred on 2026-12-22: the gate said no-go.* An answer from a cached load before its verification load has agreed. Each such answer says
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

  A match that ends inside that identifier is refused, and so is one that starts with C#'s `var`. *Review 6*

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
| `dotnet_workspace` | New `offset`. |
| `dotnet_workspace`: load issues that fit | Listed as in 0.5.0. |
| `dotnet_workspace`: load issues that do not fit | The text groups them by severity and by message. A message's parameters (a project, a package, a path) are abstracted. Each group has a count and at most three of the projects it names. The groups are ordered errors first, then by count, and `offset` pages through the groups. The structured `LoadIssues` page is unchanged, and a new `LoadIssueGroups` page carries the groups. |
| `dotnet_check` | When the new diagnostics do not fit, a counts line comes first: by diagnostic id, then by file, most first. The entries follow from `offset`. `format=hook` gets the same counts line. *filled* |
| Previews of the tools that share `ChangeResponse` | These are `dotnet_rename`, `dotnet_change_signature`, `dotnet_move_type`, `dotnet_extract_method` and `dotnet_convert_project`, and the 0.7.0 write tools. Each gets `offset`, counted in files. A preview that does not fit opens with a summary: the files it changes by project and the number of changed lines. The diff then shows whole files from `offset` while they fit, and closes with "call again with offset=N". Every page of a preview is the same diff, and `apply=true` does not need every page to have been seen. A preview that fits is unchanged. |
| `dotnet_find_references` | When the references do not fit, a line with their count by project and by file comes first. |
| `dotnet_code_actions` | New `text`: the code as the file writes it, found as spec 005's text match. `line` becomes optional: it is required without `text`, and refused with it, as `column` is. With `text`, `startLine` picks the occurrence when there are several. Its own preview and apply flow is unchanged; it does not use `ChangeResponse`. |
| Symbol arguments | The tools that take a symbol through `SymbolArgument` also take `path:text`: `dotnet_outline`, `dotnet_symbol`, `dotnet_find_references`, `dotnet_hierarchy`, `dotnet_call_hierarchy`, `dotnet_rename`, `dotnet_change_signature` and `dotnet_move_type`. The 0.7.0 tools that take a symbol take it too. The rules: |
| | 1. A symbol that matches today's location form `path.cs\|vb:line[:column]` is a location, as in 0.5.0. |
| | 2. Otherwise, a `.cs` or `.vb` path followed by `:` makes the rest the text of a text position. |
| | 3. A markup path (`.aspx`, `.xaml`, `.cshtml` and the like) followed by `:` and text is refused, with the reason. |
| Structured output | Each change above appears in the tool's `outputSchema`: groups, counts, `nextOffset`. Only fields are added. |

### 0.7.0

| Tool | Parameters | What it does |
|---|---|---|
| `dotnet_inline_method` | `symbol` (a method), `callSite?` (a `path:line` or `path:text` of one call), `apply`, `offset`, `workspace`, `maxTokens` | Without `callSite`, it inlines every call and removes the method. With `callSite`, it inlines that call and keeps the method. The body is one expression or statement, and the calls are within the method's own type. Works in C# and VB. |
| `dotnet_extract_interface` | `type`, `name`, `members?` (comma-separated, default every public instance member), `apply`, … | Writes the interface to a new file next to the type, makes the type implement it, and adds the file to a classic project. Works in C# and VB. |
| `dotnet_introduce` | `kind` (`variable` or `parameter`), `path`, `text`, `startLine?`, `name`, `allOccurrences?`, `overload?` (parameter), `apply`, … | `variable` puts the expression in a local. `parameter` makes it a parameter: call sites in the method's language pass the expression, one in the other language is refused, and with `overload=true` the old signature stays as an overload that passes it. Works in C# and VB. |
| `dotnet_pull_members_up` | `members` (of one type), `to?` (an existing base class or interface), `newBaseClass?`, `abstract?` (members pulled as abstract), `apply`, … | Moves the members to `to`, or to a new base class in a new file when `newBaseClass` is given. C# only; VB is refused, naming Roslyn's limit. |
| `dotnet_convert_project` | New `kind=target`, with `targetFramework?` (default: the migration plan's target for the project) | Sets `TargetFramework(s)` of an SDK-style project. On apply it restores, reloads, compares, and lists the new errors by target framework. A classic project is refused, naming `kind=sdk_style` as the step before. |
| `dotnet_appsettings` | `config` (a `web.config` or `app.config`), `project` (where the file goes, default the config's own project), `apply`, … | Writes `appsettings.json` into `project`. From transforms, it also writes `appsettings.<Name>.json`: `Web.Staging.config` gives `appsettings.Staging.json`. The usual target is the new ASP.NET Core or console project of a migration. Rules: |
| | 1. Values come from the same reading `dotnet_config_inspect` makes. |
| | 2. A value Farol takes for a secret is written as `""`. These are: a key `dotnet_config_inspect` masks by its name; a connection string with a password; a URL with user information. A connection string without a password (integrated security) is written as it is. The rule is best effort, so the preview names every value it writes whose key or value looks like one (`pass`, `pwd`, `secret`, `token`, `key`, `auth`, a webhook, an `@` in a URL), for the person to check. |
| | 3. Each such key is listed as `dotnet user-secrets set "<key>"`, without a value. An app setting's key is its name; a connection string's is `ConnectionStrings:<name>`. |
| | 4. An existing appsettings file only gains missing keys. |
| | 5. The config files are never changed. |
| | 6. A project whose SDK does not copy appsettings files to the output (any SDK but `Microsoft.NET.Sdk.Web` and `Microsoft.NET.Sdk.Worker`) gains a `CopyToOutputDirectory` item for each file. |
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
| `Farol:HttpDirectory` | `--Farol:HttpDirectory <dir>` | `Farol/http` in the local application data folder | Where the token and the URL files go. |

- **Listening.** `ASPNETCORE_URLS`, `--urls` and Kestrel endpoint configuration are refused at start, with the
  reason. If only one of the two loopback addresses can be bound (no IPv6, for instance), Farol serves on the other
  and says so in its log.
- **The token.**
  - Without `Farol:HttpToken`, Farol generates one on first start (32 random bytes, base64url). It writes the token to
    `Farol/http/token` in the local application data folder, and reuses it on later starts. Deleting the file rotates
    it.
  - The file is readable by the user only: on Windows, an ACL that grants the current user alone, with inheritance
    removed; elsewhere, mode 0600.
  - A token given on the command line is refused at start: other users of the machine can read it there. One given in
    the environment is taken out of it once read, so no build or test inherits it.
  - The token is accepted only in the `Authorization: Bearer` header, never in the URL, and compared in constant
    time.
- **Sessions and tasks.** Requests are MCP Streamable HTTP, served in the SDK's `StatefulForInitializeClients` mode.
  - **A client of 2025-11-25 or earlier** opens a session with `initialize`. Each `Mcp-Session-Id` is
    128 bits from `RandomNumberGenerator`, as the SDK makes it. Its tasks (the classic form) belong to the session, and
    `notifications/tasks/status` goes out on the session's `GET` stream.
  - **A client of 2026-07-28** has no session: that revision has none over Streamable HTTP. Its tasks (the extension
    form) share one namespace by design, since one user holds the token: any such client may get, list and cancel
    them.
  - **What Farol does for it** (slice 0 found the SDK alone fails each):
    1. The task filters take the task registry from the root services, not the request's.
    2. `notifications/tasks` go out through the `subscriptions/listen` request, not the `tools/call` that started the
       task.
    3. Farol's filter holds a listen open itself, as the SDK answers it at once. A listen ends when every task it
       follows has ended and been notified, when the client closes its request, or after
       `Farol:TaskRetentionMinutes` with nothing to follow. At most 16 listens are open at once; the oldest ends when
       a 17th opens.
- **Root and trust.** As over stdio: the root is `--root` or the directory Farol starts in, plus
  `Farol:TrustedPaths`, and a call names its workspace as it does today.
- **The workspace header.** Unchanged: the tools declare `Mcp-Param-Workspace` so a future gateway can route on it.
  Farol does not take the workspace from the header. *Review 2: nothing asks for it.*

## Authorization

- **Writes.** Unchanged: `apply=true` of every new tool and of `dotnet_convert_project kind=target` is refused under
  `--read-only`. Paths stay inside the root and `Farol:TrustedPaths`. The annotations of the existing tools do not
  change.
- **Cached loads.** *Deferred on 2026-12-22: the gate said no-go.* A cached load names only files inside the trust, as the load that recorded it did. A cache that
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

- **The cache and its stamps.** *Deferred on 2026-12-22: the gate said no-go.*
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
- **`dotnet_check` across a replacement.** *Deferred on 2026-12-22: the gate said no-go.* When the verification load replaces the cached solution, the new baseline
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
- **Inline method.** These are refused with `invalid_argument` and the reason:
  - virtual, abstract, override, interface-implementing, partial and extern methods, one with `Handles`, and a
    `[Conditional]` one;
  - recursive methods;
  - a body of more than one statement; *Slice 5*
  - a method used as a method group or delegate, or named in markup, unless `callSite` keeps it;
  - a call site in the other language or in another type; *Slice 5*
  - a call on another object, and one whose inlined body would name other members or apply its operators to other
    types; *Slice 5*
  - an async method called without a direct `await`; *Slice 5*
  - a body that writes one of its parameters, takes the `nameof` of one, or is told its caller (`CallerMemberName` and
    the like); *Slice 5*
  - an argument that runs code, unless the body reads it exactly once, always, and in its place; one that gives another
    value at each run and is read several times; one the body changes before it reads it; one converted from `char` or
    `float`, or by a user's operator, on its way in; *Slice 5*
  - an argument Roslyn would compute before the statement, when the call runs only sometimes in it or the statement
    changes what the argument reads; *Slice 5*
  - a method whose body holds a conditional directive (`#if`): an inlined body keeps only the branch active in one
    target framework, and Roslyn 5.12 throws on such a body. *Slice 0*
  - a call site where Roslyn offers no inline action, or where its action throws, named by its file and line with
    Roslyn's message.
- **Extract interface and pull up.** A name that clashes with a type in the target namespace is refused with
  `conflict`. A member pulled into an interface puts its declaration there and keeps its body in the type, as
  Roslyn's pull-up does. A default interface member is never written, since old target frameworks cannot run one.
  *filled* A static member, named, is refused with `invalid_argument`. So is a pull after which the code does not
  compile, or uses other members than before. *Slice 6*
- **A new base class.** `newBaseClass` on a type whose base is a class other than `object` is refused with
  `invalid_argument`, naming the base and suggesting `to` with it: Roslyn's extract class puts no type between a type
  and its base. *Slice 0*
- **New files** (an interface, a base class) take the namespace style of the type's own file, file-scoped or
  block-scoped. Roslyn writes a block-scoped namespace unless `.editorconfig` asks otherwise. *Slice 0*
- **Introduce parameter.** Roslyn's "update call sites directly" pastes the expression as written at every call site,
  so an expression that names the callee's own members or locals breaks the callers (`clock.UtcNow` from a primary
  constructor, pasted into a test). The preview reads the compiler diagnostics of the changed documents in memory: a
  caller's file is one of them, its dependents are not. When the change adds an error there, the call is refused with
  `invalid_argument`, the first errors and a suggestion of `overload=true`. *Slice 0* The same goes for a call in the
  other language, one where the expression would compile and mean something else, a method that overrides, implements
  or is overridden, and one named in markup. So is an
  interface's member, an expression that uses a local or a lambda's parameter, and a call whose argument the expression
  would run a second time. *Slice 5*
- **Introduce variable.** Roslyn names the local after the expression's type (`d` for a `decimal`); Farol renames it
  to `name`, as `dotnet_extract_method` renames its method. *Slice 0* A name the member already uses is refused with
  `conflict`. *Slice 5*
- **Both kinds of introduce** are refused with `invalid_argument` when, computed earlier, the expression would: *Slice 5*
  - keep a value that something changes before it is used, a loop's turns included;
  - change something the code reads before it;
  - run once where it ran several times, when each run changes something or gives another value;
  - run where a branch, `&&`, `?:` or an early return kept it from running, when it can fail or runs code.

  When code Farol cannot see might do one of the first two, the answer has a note.
- **Roslyn's internal options services.** A Roslyn upgrade that removes or changes one of them makes
  `dotnet_extract_interface` or `dotnet_pull_members_up` answer `unexpected`, naming the missing type; the other tools
  are unaffected. Tests named after it fail first, before a release. Action titles are English in the published tool
  too, as `SatelliteResourceLanguages=en` is set in `Directory.Build.props`. *Review 4*
- **Retarget.**
  - A target the SDK in use cannot build (for example `net11.0` on SDK 10) is refused, naming the SDK. So is `net10`,
    which means .NET Framework 1.0. *Review 12*
  - Projects that reference it and could not any more are named, before anything is written. *Review 12*
  - Package conflicts after the restore are reported, not fixed.
- **appsettings.json (`dotnet_appsettings`).**
  - A key that exists with another value is kept and listed.
  - A transform that is not plain XDT `Replace`, `Insert` or `SetAttributes` by key of `appSettings` or
    `connectionStrings` is listed, not applied. *Slice 7*
  - The diff hides the values an existing appsettings file already had. *Review 12*
- **Package upgrade.**
  - Under `--offline`, only versions in the local caches are offered.
  - A version that breaks the build is still written when asked. The new errors are the answer.
  - A downgrade is allowed when asked for, and said. The default version is never below the installed one. *Review 13*
  - A version Farol cannot change alone is refused: in one item with other packages, from an expression, or in an
    element with a comment. *Slice 8*
  - An import with a condition is not followed, unless it only asks whether the file exists. *Review 14*
- **API replacement.**
  - A use outside the two shapes the Domain Model allows is left as it is and listed: a declared variable or field of
    the old type, an argument that picks an overload taking the old type, a type test. So is a use whose rewritten
    file would have a new diagnostic.
  - A use whose object goes on as a base type is left when anything in the solution asks for a type of its family: a
    cast, a type test, `GetType()`. One that goes on as `object`, `dynamic` or an interface other than
    `ICryptoTransform` is always left. *Reviews 13 and 14*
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

- **Speed, on both benchmark corpora** (Umbraco CMS, DNN Platform). The two start targets and the memory one were the
  cached load's, and are deferred with it.
  - **Measured against 0.5.0.** The targets are relative to 0.5.0, which slice 0 measures on the same machine. The
    process log had no measurement of a cache, and the compiles of the warm-up stay. *Review 2*

    | Measure, p95 | Target |
    |---|---|
    | *Deferred.* Server start to the first `dotnet_check` answer after an edit | at most 40% of 0.5.0's |
    | *Deferred.* Server start to the first `dotnet_rename` preview | at most 50% of 0.5.0's |
    | A `dotnet_rename` preview on a warm server | under 5 s. *Missed in 0.6.0 on Umbraco, see the process log* |

  - **Under load.** *Deferred.* The start measures run while the verification load runs, so its CPU is included.
  - **Memory.** *Deferred.* The sum of the peak working sets of the Farol process and its BuildHost processes stays within 1.5×
    the same sum in 0.5.0.
  - Every earlier target still holds.
- **Answers.** The default budget of 1,500 tokens is unchanged. On a workspace with 100 load issues in 20 distinct
  messages, `dotnet_workspace`'s first page shows every group within it.
- **Tool descriptions.** Each new tool's description is no longer than `dotnet_rename`'s. The surface snapshot
  reports the total. *filled*
- **HTTP.** A call over HTTP is at most 20 ms slower than over stdio at p95, on the fixtures. *filled*

## Integrations

- **The cached load's gate.** *It said no-go on 2026-12-22 (process log).* Slice 0 says go when two things hold:
  - one of the two mechanisms rebuilds the MSBuild solution on both fixtures and both corpora:
    - the same projects, documents, references, options and analyzers;
    - no reference that matches more than one project or none;
    - no difference in a full compile's diagnostics;
    - no difference in the analyzer diagnostics of the corpus's `dotnet_check analyzers=true` edits;
  - a prototype meets the first two NFR targets and the memory one on one corpus.

  The corpora are timed on a quiet machine: no other session's eval round, build or test run, checked before each run
  by the processes running. *Slice 0*

  Otherwise it says no-go. The cached load then moves to Deferred Decisions with the spike's numbers, AC-123 – AC-127
  and the cache's part of AC-128 leave 0.6.0, and the rest of 0.6.0 ships. The spike stops at whichever comes first:
  both mechanisms tried, or three working days. *Review 2*
- **Benchmarks.** They gain a `dotnet_rename` preview, warm and from start. In 0.8.0 the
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
- **AC-121** — Given `path:text` as the symbol of any of the eight tools, then it names the symbol of the identifier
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

- **AC-123** — *Deferred.* Given an MSBuild load whose index was written, and a new server on unchanged input stamps, then every
  tool answers from the cached load before the MSBuild load ends, `dotnet_check` and the refactorings' previews
  included.
  - Each of those answers says it is unverified.
  - `dotnet_workspace` says the load is cached and being verified.
  - The fixture has an analyzer and a source generator: `dotnet_check analyzers=true` and the generated code answer
    as after an MSBuild load. An edit to the generator's input changes the generated code.
- **AC-124** — *Deferred.* Given a changed input stamp, then the cache is not used and the load is MSBuild's. The changed stamp
  may be a project file, a `Directory.Build.props`, a `project.assets.json`, an `.editorconfig`, Farol's or Roslyn's
  version, the SDK version or the global properties.
- **AC-125** — *Deferred.* Given a verification load that agrees, then the cached solution stays, `dotnet_workspace` says it was
  verified, and answers stop saying they are unverified.

  The structured output's verification state is `agreed`.

  Given one that differs (a source file added since the cache), then:
  - it replaces the cached solution, and the state is `differed`;
  - in a session, the first answer of each tool after the replacement says so, and that tool's later answers do not;
  - `dotnet_check` reports no diagnostic as new that existed before the edit;
  - an error introduced by an edit made while the cache answered is still reported as new.
- **AC-126** — *Deferred.* Given `apply=true` while the verification runs, then it is refused at once with `workspace_not_ready`,
  saying how long is left. Given a verification that differed, then the next `apply=true` of an earlier preview is
  refused with the reason that the workspace was verified with differences.
- **AC-127** — *Deferred.* Given the cases below, then the load answers as an MSBuild load does, and no cache is used:
  - a cache that cannot be read: it is deleted;
  - a cache that names a file outside the trust as it is now;
  - `Farol:CachedLoad=false`;
  - a heuristic load or a binary-log load: no cache is read or written either;
  - a load whose BuildHost wrote no log, or a log with a reference that matches more than one project or none: no
    cache is written, and Farol's log says why.

  Given a verification load that fails, then the cached solution stays, the state is `failed`, and `dotnet_workspace`
  reports the failure.
- **AC-128** — Given the benchmarks of 0.6.0, then on both corpora:
  - the warm rename preview meets its target. *Missed in 0.6.0 on Umbraco, and in one run of five on DNN Platform:
    released with the miss stated (process log, 2026-12-22);*
  - every earlier target still holds.

  The cached load's targets left with it, as its gate said no-go.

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

- **AC-131** — Given a C# or VB method that Edge Cases does not refuse, then `dotnet_inline_method` without `callSite` inlines every call and removes
  the method, and with `callSite` inlines that call only. With `apply=true` the check is clean.
- **AC-132** — Given each case the Edge Cases list for inline method, then the call is refused with its reason, and
  no file changes.
- **AC-133** — Given a C# or VB type, then `dotnet_extract_interface` writes the interface with the chosen members in
  a new file, which a classic project lists, and the type implements it. The new file's namespace is file-scoped when
  the type's file is, and block-scoped otherwise. A name that clashes is refused with `conflict`.
- **AC-134** — Given an expression by `text`, then:
  - `dotnet_introduce kind=variable` puts it in a local named `name`, every occurrence of it with
    `allOccurrences=true`;
  - `kind=parameter`, in C# and in VB, adds the parameter and passes the expression at every call site; a call site in
    the other language is refused, suggesting `overload=true`;
  - with `overload=true`, the old signature stays as an overload;
  - an expression the call sites cannot compile is refused with `invalid_argument`, the errors and a suggestion of
    `overload=true`, and no file changes.
- **AC-135** — Given C# members, then `dotnet_pull_members_up` moves them to the named base or interface, or to a new
  base class with `newBaseClass`, abstract where asked. A member pulled into an interface leaves its declaration there
  and its body in the type. Given `newBaseClass` on a type that has a base class, it is refused with
  `invalid_argument`, naming the base. Given VB, it is refused, naming the limit.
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
- **AC-148** — Given the HTTP transport, then build and test run as tasks in both forms:
  - a 2025-11-25 session's tasks are its own, and another session's `tasks/get` of one is refused;
  - a 2026-07-28 client's task runs to its end after its request has closed, and its `notifications/tasks` arrive on
    its listen stream;
  - the listen ends when its tasks have ended and been notified, and when its request is aborted; a 17th listen ends
    the oldest;
  - a second 2026-07-28 client gets and cancels the first one's task, as both are the token holder's.

  This is tested end to end on the legacy fixture (Windows) and the modern one (Linux) in CI.
- **AC-149** — Given 0.8.0, then these say 0.8.0: the version, CHANGELOG, READMEs, wiki and `server.json`. The
  benchmarks meet the HTTP NFR and every earlier target, and the smoke tests include a client over HTTP.

## Deferred Decisions

| Decision | Fallback chosen now | Revisit when |
|---|---|---|
| The multi-user gateway (OAuth, several users, routing) | Local HTTP for one user | A team asks to share one server |
| Replacing a type's uses with an extracted interface | The interface only | A task or a user needs it |
| Inline a method called from other types | Refused, naming the call | A task or a user needs it |
| Pull members up in Visual Basic | Refused | Roslyn ships a VB provider |
| The cached load, with AC-123 – AC-127 | Every start waits for the MSBuild load, and the index answers navigation meanwhile | The first rename after a load gets cheaper again: the prototype is then measured against the same targets |
| The warm rename's target, missed on Umbraco (AC-128) | 0.6.0 ships with the miss stated in the CHANGELOG and the benchmarks | Roslyn's `Renamer` gets cheaper, or Farol can hand it the references it already found |
| Caching heuristic and binary-log loads | Only MSBuild loads | A heuristic load on a large solution is measured over 10 s |
| ASP.NET Core application rewrite, and the MVC to ASP.NET Core map | Obsoletions with a same-meaning replacement only | A project already rebuilt on ASP.NET Core is in an eval task |

## Open Questions

None. The three questions of the draft were decided on 2026-12-18 (process log).
