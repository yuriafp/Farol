# Phase 3 plan — spec 003

Implements [spec 003](../specs/003-phase-3.md) (approved 2026-12-02). As in the earlier phases, each slice ends green:
build without warnings, all tests passing, acceptance criteria covered by tests named after them. The phase ships as
one release at the end (0.3.0), after the exit criteria.

| # | Slice | Acceptance criteria | Status |
|---|---|---|---|
| 0 | SDK 2.4.0: the package, the suite, the `mcp-surface.json` snapshot and the published-package tests, with no change to the tools' contract | AC-71 | done (2026-12-02: `ServerInfo` is nullable in 2.4.0, three tests adjusted; suite 382 passed, 4 skipped) |
| 1 | Tasks core: re-read the Tasks section of the MCP specification (2025-11-25) and log any difference; the task registry (ids, status, retention, the 100-task cap), the capability and `execution.taskSupport`, `tasks/get`, `tasks/result`, `tasks/list`, `tasks/cancel` and status notifications over the SDK's message filters, in one place; `Farol:Tasks` and `Farol:TaskRetentionMinutes` | AC-72, AC-78, AC-80 | done (2026-12-02: `TaskFilters`, `TaskRegistry` and `FarolTask` in `Farol.Tools/Infrastructure/Tasks`; tested with a raw JSON-RPC client, since the SDK's client drops the task fields) |
| 2 | Build and test as tasks: progress as status messages, cancel through the process tree, `conflict` between tasks and synchronous calls, `--read-only` at creation | AC-73 – AC-75, AC-79 | done (2026-12-02: the tools admit a task call after their own checks through `TaskCall`; `BuildRunner.ClaimForTask` makes a running task exclusive; convert with `apply=true` claims too) |
| 3 | Load and convert as tasks: a load task follows a running load; a cancelled convert restores its files and reloads | AC-76, AC-77 | done (2026-12-02: the load joined a running load already; it now reports progress. A cancelled convert undoes its writes; `TaskCall.EndAfterCancel` carries that result, since the SDK sends no response for a cancelled call) |
| 4 | End-to-end task client: a JSON-RPC client test in the repository on the legacy fixture (Windows) and the modern one (Linux), in CI | AC-81 | done (2026-12-02: `TaskStdioEndToEndTests` drives `dotnet Farol.Host.dll` over stdio with `RawMcpClient`; legacy fixture where Visual Studio's MSBuild is, modern elsewhere) |
| 5 | Skills from the server: the plugin's skill split into `modernize`, `maintain-legacy` and `refactor`; embedded in the server, served as `farol://skills/<name>` resources and as three prompts; a test that they match the plugin's files | AC-82 – AC-84 | done (2026-12-02: `Features/Skills`; the plugin's files embedded by Farol.Tools.csproj; prompts return the body without the front matter) |
| 6 | Exit and release: an eval round without the plugin against one with it; benchmarks, with the task NFRs (create within 200 ms, `tasks/get` within 50 ms); smoke tests with task creation, cancel and result in a real client if any supports tasks; docs, wiki and 0.3.0 | AC-85, AC-86 | done 2026-12-02 (no client in hand speaks 2025-11-25 tasks; the 2026-07-28 extension is deferred) |

## Order

The SDK moves first, alone, so a problem in it shows before any new code. The tasks core (1) comes before the tools
that use it (2, 3), and the end-to-end client (4) proves them together. Skills (5) are independent of Tasks and can
move earlier if a slice waits. The release (6) is last.
