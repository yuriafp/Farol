# Phase 6 plan: faster, leaner and doing more of the migration

From [spec 006](../specs/006-phase-6.md), approved on 2026-12-18. Each slice ends green on CI: the build has no
warnings, all tests pass, and tests named after the acceptance criteria cover them. Decisions made along the way are
logged in the spec. The phase ships in three releases, one per group, each after its exit criteria.

| # | Slice | Acceptance criteria | Release | Status |
|---|---|---|---|---|
| 0 | Spikes, logged in the spec (list below), with the cached load's go/no-go gate and 0.5.0's measures on both corpora | — | — | done (2026-12-22): the cached load is a no-go |
| 1 | Leaner answers: grouped load issues and `offset` in `dotnet_workspace`; counts first in `dotnet_check` and `dotnet_find_references`; summary-first previews with `offset` for the tools that share `ChangeResponse`; the structured output to match | AC-115 – AC-119 | 0.6.0 | done (2026-12-21); CI green on Windows and Linux |
| 2 | Text selection: `text` in `dotnet_code_actions`; `path:text` in the symbol arguments | AC-120 – AC-122 | 0.6.0 | done (2026-12-21); CI green on Windows and Linux |
| 3 | The refactorings' first-call cost, found by profile, is cut. The cached load left this slice: its gate said no-go on 2026-12-22 (spec, process log) | AC-123 – AC-127 deferred | 0.6.0 | done (2026-12-22), with the warm rename's target missed on Umbraco and stated: dynamic PGO off, a cheaper binding check, generated code handled |
| 4 | Exit and release 0.6.0: benchmarks with the rename preview; VS Code smoke tests; version, CHANGELOG, READMEs, wiki, `server.json`, surface snapshot | AC-128 – AC-130 | 0.6.0 | done: 0.6.0 released on 2026-12-22; V1–V6 in Visual Studio and K1–K6 in VS Code are left to a person |
| 5 | `dotnet_inline_method` and `dotnet_introduce` (variable, parameter), C# and VB | AC-131, AC-132, AC-134, AC-136 | 0.7.0 | done (2026-12-21); CI green on Windows and Linux |
| 6 | `dotnet_extract_interface` (C# and VB) and `dotnet_pull_members_up` (C#), new files in classic projects | AC-133, AC-135, AC-136 | 0.7.0 | done (2026-12-21); CI green on Windows and Linux |
| 7 | Retarget (`dotnet_convert_project kind=target`) and `dotnet_appsettings` | AC-137, AC-138 | 0.7.0 | done (2026-12-22); CI green on Windows and Linux |
| 8 | `dotnet_upgrade_package`, and `dotnet_replace_api` with its first catalog (obsoletions confirmed against `net462`, `net48` and `net10.0`); the skills, server instructions and `upgrade_package` prompt follow | AC-139, AC-140 | 0.7.0 | done (2026-12-22); CI green on Windows and Linux |
| 9 | Exit and release 0.7.0: nine eval tasks, validated, 3 runs per arm on Haiku 5.5; V1–V6 by a person; version and docs | AC-141, AC-142 | 0.7.0 | in progress: the eval round is done and AC-141 is half met (three of nine tools chosen, success equal); the intermittent failure on Linux is fixed (12 of 12 stress jobs green), and the smoke tests pass on the package from `9e8b4cf`; what is left is the push to nuget.org and V1–V6 by a person |
| 10 | HTTP transport: `--http`, loopback, port `0` and its URL file, the token and its file, the `Host`, `Origin` and token checks in that order, tasks per session | AC-143 – AC-147 | 0.8.0 | done, on a branch of its own until 0.7.0 is merged; AC-148 is tested too |
| 11 | Exit and release 0.8.0: tasks end to end over HTTP in CI, the HTTP benchmark, smoke tests with a client over HTTP, version and docs | AC-148, AC-149 | 0.8.0 | in progress: the benchmark and a first smoke run over HTTP, which found that Claude Code dropped every tool (fixed); next, the release, after 0.7.0 |

On 2026-12-22 I cleared the pushes, the releases and the eval round of this phase in advance. V1–V6, the VS Code checks
and the push to NuGet are still done by a person.

## Slice 0, the spikes

- **0.5.0's measures.** On both corpora, on this machine:
  - server start to the first `dotnet_check` after an edit;
  - server start to the first `dotnet_rename` preview;
  - a warm `dotnet_rename` preview;
  - the memory sum of the Farol process and its BuildHosts.

  The relative targets count from these.
- **Cached load, mechanism and gate.**
  - **Candidate A.** A binary log of the load's own design-time builds, from an MSBuild `BinaryLogger` passed to
    `OpenSolutionAsync`, with analyzers and generators kept live. *Done on the fixtures (2026-12-18):* the BuildHost
    writes the log, and a solution built from its compiler calls by Roslyn's command-line parsers matches the
    MSBuild one on all three fixtures, in a tenth of the time. The corpora are still to run.
  - **Candidate B.** A serializer of Farol's own over each project's options, documents and references.
  - **Go** when one of them rebuilds the MSBuild solution on both fixtures and both corpora (the same projects,
    documents, references, options and analyzers, and no difference in a full compile's diagnostics), and a
    prototype meets the first two cached-load targets and the memory one on one corpus.
  - **No-go** otherwise. The spike stops at whichever comes first: both candidates tried, or three working days.
- **Where a refactoring's time goes.** Profile `dotnet_rename` and `dotnet_move_type` on both corpora, right after the
  load and on a warm server. Name the cost slice 3 removes, and log the warm rename target before slice 3 starts.
- **Roslyn's options services.** Call extract interface, pull members up and extract class with options supplied
  through a MEF host of Farol's (`DispatchProxy` over the internal option services). Run inline method and introduce
  parameter on the fixtures. If the options services cannot be supplied, slice 6 builds those two tools on
  `SyntaxGenerator`.
- **The SDK.** `ModelContextProtocol` and `ModelContextProtocol.AspNetCore` 2.5.0:
  - Streamable HTTP with Farol's task filters;
  - `subscriptions/listen` over HTTP;
  - how `Mcp-Session-Id` is made.

  Noted on 2026-12-18: neither package ships task types, and the HTTP package validates neither `Host` nor `Origin`,
  so Farol does.
- **VS Code.** The version in hand:
  - its `.vscode/mcp.json`;
  - whether it declares the tasks extension on `tools/call`;
  - whether its checks can be scripted like `tests/smoke/visual-studio.ps1`.

## Order

The spikes come first, because they decide slice 3's mechanism and targets, slice 6's approach and slice 10's SDK
version. Leaner answers (1) and text selection (2) are small and independent, and do not wait on the cache's gate.
The cached load was the largest change of 0.6.0, and its no-go leaves 0.6.0 without it. The refactorings (5, 6)
come before modernization (7, 8), whose tools reuse their preview and apply path. The eval round (9) needs every 0.7.0
tool. HTTP (10, 11) is last, as its own release.
