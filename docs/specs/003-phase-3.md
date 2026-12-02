# Spec 003: Farol Phase 3 — long operations as tasks, skills from the server

**Status:** Approved (2026-12-02)
**Date:** 2026-12-01

> Source: the post-0.2.0 candidates from the 2026-11-24 article on MCP Tasks and Skills over MCP, confirmed by the
> developer on 2026-12-01 ("pode seguir assim"), plus `/spec` questioning rounds. Every developer answer is a
> requirement. Items marked fill gaps the rounds did not ask about and are confirmed at review.

## Process log

- 2026-12-01 — **Idea confirmed**: long operations (`dotnet_build`, `dotnet_test`, workspace load,
  `dotnet_convert_project`) as MCP tasks, and the playbook served by the server for clients without the plugin.
- 2026-12-01 — **Facts checked before the rounds.** The official C# SDK has no Tasks or Skills types up to 2.4.0 (the
  newest on nuget.org); it has elicitation and `server/discover`. Since 2.2.0 it lets a server filter incoming JSON-RPC
  messages and register its own request handlers (`McpMessageFilters`, `ConfigureCustomRequestHandlers`), so Tasks can
  be implemented on top of it.
- 2026-12-01 — **Round 1.** Hybrid path: skills now through what every client reads (resources and prompts); Tasks
  implemented by Farol on top of the SDK. All four operations support tasks. One release at the end of the phase,
  **0.3.0**, carrying the changes already under `[Unreleased]`.
- 2026-12-01 — **Round 2.** A finished task keeps its result for `Farol:TaskRetentionMinutes` (default 60), in memory
  only; a build or test task while another build or test of the same workspace runs is refused with `conflict`, naming
  the running task; three skills by job (modernize, maintain legacy, refactor), one source shared with the plugin.
- 2026-12-01 — **Round 3.** The SDK moves to 2.4.0 in the first slice. Skills as resources and prompts only; the beta
  Skills over MCP extension is deferred. Exit criteria: an end-to-end task test, benchmarks without regression, a smoke
  test with a real client that supports tasks (or a record that none does), and an eval of the skills without the
  plugin.
- 2026-12-01 — **Round 4.** Cancelling `dotnet_convert_project` after it started writing restores the files and
  reloads; a load task during a running load follows that load (cancelling the task leaves the load running); the four
  existing prompts stay and the three skills are added as resources and as three new prompts.
- 2026-12-02 — **Review.** The developer accepted every item the draft proposed ("pode seguir com as sugestões"):
  a client's shorter `ttl` wins; slice 1 re-reads the Tasks section of the MCP specification first; at most one status
  notification per second per task; the prompt names; task ids scoped to their session; the `Farol:Tasks` switch; the
  200 ms and 50 ms targets; at most 100 ended tasks per session. The plugin's `farol` skill becomes the three skills.
- 2026-12-02 — **Approved by the developer.** Plan: [Phase 3 plan](../plans/phase-3.md).
- 2026-12-02 — **The MCP specification's Tasks section (2025-11-25, experimental), read before slice 1.** Differences
  from the approved text, applied as the specification says: a task-augmented call to a tool without task support is
  answered `-32601` (Method not found), not `invalid_params`; `ttl` and `pollInterval` are milliseconds, and the actual
  `ttl` is in every task response; a tool result with `isError` ends the task `failed`, and `tasks/result` returns
  that same `CallToolResult` (a JSON-RPC error is returned as that error); `tasks/result` carries
  `_meta["io.modelcontextprotocol/related-task"] = {taskId}`, `tasks/get`, `tasks/list`, `tasks/cancel` and the status
  notification do not; `tasks/cancel` sets `cancelled` before it answers, and a cancelled task stays cancelled; status
  notifications are optional for the receiver, so clients keep polling. Unchanged: unknown, expired and terminal-cancel
  cases are `-32602`; ids are cryptographically random; over stdio the session is the requestor, so `tasks.list` is
  declared and lists only that session's tasks.
- 2026-12-02 — **Slice 1 decisions, within the approved text.** A call becomes a task once it passes the checks a
  synchronous call makes before working (in slice 1, the argument check; slice 2 adds `--read-only` and `conflict`), so
  a refused call answers as without a task. `tasks/result` of a cancelled task returns the tool's result when the tool
  still returned one (a convert that restored its files), else an `isError` result saying the task was cancelled.
  `pollInterval` is 1 s; `tasks/list` pages hold 50 tasks. The filters send their answers without the transport context
  the SDK keeps to itself: right over stdio, the only transport today; an HTTP transport would need the SDK's own task
  support (see Deferred Decisions).
- 2026-12-02 — **Slice 2 decisions, within the approved text.** "As their synchronous calls already are" is read as
  0.2.0 has it: two synchronous builds or tests of one workspace still wait for each other's turn; only a task makes
  the workspace exclusive (claimed before it waits for the load), so a second task or a synchronous call gets
  `conflict` naming it. A build or test of another Farol process still waits, as in 0.2.0. A convert task checks the
  project's path trust after the load (the project is known only then); the workspace's trust is checked at creation.
- 2026-12-02 — **Second review (Sonnet) before the release, decisions.** A restore that fails after a cancel leaves the
  task `cancelled`, not `failed`: the MCP specification forbids leaving a terminal status, and this spec's log already
  says a cancelled task stays cancelled; the status message and `tasks/result` name what could not be undone (this
  replaces the Edge Cases line on it). A synchronous convert with `apply=true` claims the workspace while it writes and
  restores, so a build or test task is refused meanwhile; it still waits for a synchronous build or test, as in 0.2.0.
  At shutdown, running tasks are cancelled and get up to 10 s to end; a cancelled task whose call still runs is not
  dropped by retention.
- 2026-12-02 — **Exit findings and the developer's decision.** The eval round without the plugin (AC-85,
  [results](../../evals/results/2026-12-02-skills-without-plugin-haiku.md)) matched the plugin round: 100% in both arms
  and the same tokens, and no run read a skill in either arm. The benchmarks met the task targets on both corpora
  (creation p95 11 ms and 8 ms, `tasks/get` p95 24 ms and 13 ms). The smoke test found that Claude Code 2.1.312
  speaks MCP 2026-07-28 and declares the `io.modelcontextprotocol/tasks` extension. That extension replaces the
  2025-11-25 tasks this spec implements: the server decides which calls become tasks, the result comes inline in
  `tasks/get`, and `tasks/result` and `tasks/list` are gone. So Claude Code calls Farol's tools synchronously, as
  before. **Decision (developer):** release 0.3.0 with the 2025-11-25 tasks, record that no client in hand uses them,
  and defer the extension (Deferred Decisions).

## Problem

- **Long calls block.** `dotnet_build` (up to 15 minutes), `dotnet_test` (up to 20), a large workspace load (20–70 s)
  and `dotnet_convert_project` with `apply=true` hold the tool call until they end. Clients time calls out (often
  after one to a few minutes), and the agent can do nothing else meanwhile; a cancelled call leaves the agent with no
  result at all.
- **The playbook reaches only the plugin.** The modernization playbook is a Claude Code skill file. Visual Studio,
  Copilot, Antigravity, VS Code and any other client get the tools but not the guidance on when to use them, and the
  Phase 2 evals showed that guidance changes which tools an agent picks.

## Scope

### In

1. **SDK 2.4.0**, before the rest.
2. **MCP Tasks** for `dotnet_build`, `dotnet_test`, `dotnet_workspace` with `action=load`, and `dotnet_convert_project`:
   a task-augmented `tools/call` returns a task at once; `tasks/get`, `tasks/result`, `tasks/list` and `tasks/cancel`
   follow it; status notifications report changes. Every other tool, and every client that does not ask for a task,
   works as in 0.2.0.
3. **Skills from the server:** three skills — modernize .NET Framework code, maintain legacy .NET, refactor with Farol —
   as MCP resources (`farol://skills/<name>`) and as three new prompts, from one source the plugin also ships.

### Out

- The beta Skills over MCP extension (deferred, see Deferred Decisions).
- Tasks for other tools (navigation and `dotnet_check` answer in seconds), and tasks that ask the client for input
  (`input_required`).
- Tasks that survive a server restart.
- Changes to the plugin's edit hook, which keeps calling `dotnet_check` synchronously.

## Domain Model

- **Task:** id (opaque, unguessable), the tool and its arguments, the workspace, status (`working`, `completed`,
  `failed`, `cancelled`), created and last-updated times, a status message (the last progress message), the time-to-live
  and the poll interval it was created with, and once ended the tool's result (the same `CallToolResult`, text and
  structured content, a synchronous call returns) or the error.
- **Task registry:** per server process, in memory. A finished task is dropped `Farol:TaskRetentionMinutes` after it
  ended (default 60); a client's `ttl` is honored when shorter and capped at the setting when longer. Running tasks are never dropped.
- **Exclusive operations:** build, test and convert of one workspace are mutually exclusive, as their synchronous calls
  already are; a load task attaches to a running load of the same workspace.
- **Skill:** name (`modernize`, `maintain-legacy`, `refactor`), title, description, Markdown body. The bodies live in
  the repository once (`plugins/farol/skills/<name>/SKILL.md`) and are embedded in the server at build time.

## API Contract

Tasks follow the Tasks section of the MCP specification (2025-11-25); slice 1 re-reads that section and records any
difference in this log before code.

| Surface | Change |
|---|---|
| `initialize` result | `capabilities.tasks` with `list`, `cancel` and `requests.tools.call` |
| `tools/list` | `execution.taskSupport: "optional"` on the four tools; the others declare nothing (`forbidden` by default) |
| `tools/call` with `task: { ttl? }` | for the four tools: a `CreateTaskResult` with the task (`taskId`, `status: working`, `createdAt`, `ttl`, `pollInterval`); for any other tool: `-32601` (Method not found) |
| `tasks/get` | the task's current state; unknown or expired id: `invalid_params` |
| `tasks/result` | waits until the task ends, then returns the tool's result exactly as a synchronous call would (a failed tool: the same `isError` result) |
| `tasks/list` | the session's tasks, newest first, paginated |
| `tasks/cancel` | cancels a running task (process tree killed, as on a synchronous cancel; a convert restores its files); an ended task: `invalid_params` |
| `notifications/tasks/status` | on each status change, and with progress messages while working (at most one per second per task) |
| `resources/list`, `resources/read` | `farol://skills/modernize`, `farol://skills/maintain-legacy`, `farol://skills/refactor` (`text/markdown`) |
| `prompts/list`, `prompts/get` | three new prompts, `skill_modernize`, `skill_maintain_legacy`, `skill_refactor`, each returning the skill's text; the four existing prompts unchanged |

The `mcp-surface.json` snapshot gains the task capability, the `execution` field of the four tools, the resources and
the new prompts. All additions; nothing existing changes, so 0.3.0 stays compatible with 0.2.0 clients.

New settings: `Farol:TaskRetentionMinutes` (default 60, 1–1440) and `Farol:Tasks` (default `true`; `false` declares no
task capability and runs every call synchronously).

## Authorization

- A task runs with exactly the rights of the synchronous call: `--read-only` refuses build, test and a convert with
  `apply=true` when the task is created, with the same message; path trust is checked before the task starts.
- Task ids are random (128 bits) and scoped to the session that created them: another session's id is
  unknown to `tasks/get`, `tasks/result` and `tasks/cancel`. Over stdio there is one session per process.

## Edge Cases & Failure Modes

- A build or test task while a build, test or convert of the same workspace runs (task or synchronous): `conflict`,
  naming the running task's id when it is a task. A synchronous call during a running task gets the same `conflict`.
- A load task while a load runs: a task that follows that load; cancelling the task ends the task only.
- Cancelling a convert before it writes: nothing written. After it started writing: the original contents (kept before
  the first write) are restored, the workspace reloads, and the task ends `cancelled` with a line saying the project
  is as it was. A restore that fails leaves the task `cancelled`, naming the files that could not be restored (see the
  log, 2026-12-02).
- The server shuts down with tasks running: their processes are killed, as today; the tasks are gone with the process.
- A client that never fetches a result: the task is dropped after the retention time; nothing is written anywhere.
- `tasks/result` on a task dropped meanwhile: `invalid_params` saying it expired.
- A task-augmented call with invalid arguments: the same `invalid_argument` error a synchronous call gets, with no task
  created.
- A client that sends `task` without having seen the capability, or a server started with `--Farol:Tasks false`:
  the call runs synchronously, as the specification allows.
- A skill text changed in the plugin but not rebuilt into the server: a test fails (one source).

## Non-Functional Requirements

- `tools/call` with `task` returns within 200 ms of the request; `tasks/get` within 50 ms.
- The synchronous paths keep their 0.2.0 behavior and timings; the benchmarks (AC-35, AC-53, AC-59) stay met.
- The task registry holds at most 100 ended tasks per session, oldest dropped first, besides the
  retention time.

## Integrations

- **SDK:** ModelContextProtocol 2.4.0; Tasks through its message filters and custom request handlers, isolated in one
  place so a later SDK with Tasks support can replace it.
- **Claude Code plugin:** the plugin's skills are the same files the server embeds; the plugin keeps its hook.
- **Clients:** none known to request tasks on 2026-12-01. The smoke test uses one if any does by the end of the phase.

## Acceptance Criteria

### SDK

- **AC-71** — Given SDK 2.4.0, then the suite, the `mcp-surface.json` snapshot and the published-package tests pass
  with no change to the tools' contract.

### Tasks

- **AC-72** — Given `initialize`, then the result declares `capabilities.tasks` with `list`, `cancel` and
  `requests.tools.call`, and `tools/list` marks `dotnet_build`, `dotnet_test`, `dotnet_workspace` and
  `dotnet_convert_project` with `execution.taskSupport: "optional"`.
- **AC-73** — Given a task-augmented `dotnet_build` on the legacy fixture (Windows), then the call returns a working
  task within 200 ms; `tasks/get` reports `working` with the last progress message, then `completed`; `tasks/result`
  returns the same result a synchronous build returns.
- **AC-74** — Given a task-augmented `dotnet_test` running, when `tasks/cancel` is called, then the test process tree is
  gone within 5 s and the task is `cancelled`.
- **AC-75** — Given a build task running, when a second build or test of the same workspace is requested (task or
  synchronous), then it is refused with `conflict` naming the running task.
- **AC-76** — Given the autoload running, when a load task is requested, then it follows that load, completes when the
  load does, and cancelling it leaves the load running.
- **AC-77** — Given a task-augmented `dotnet_convert_project` with `apply=true`, when it is cancelled after writing
  started, then every touched file has its original content, the workspace reloads, and the task is `cancelled`.
- **AC-78** — Given an ended task, when `Farol:TaskRetentionMinutes` passes, then `tasks/get` and `tasks/result` answer
  `invalid_params` (expired), and `tasks/list` no longer lists it.
- **AC-79** — Given `--read-only`, then a task-augmented build, test or convert with `apply=true` is refused at
  creation with the read-only message, and no task is created.
- **AC-80** — Given a task-augmented call to a tool without task support, then the answer is `-32601` (Method not found);
  given a call without `task`, then every tool behaves as in 0.2.0.
- **AC-81** — Given a client test in the repository speaking JSON-RPC over stdio, then it creates, follows, cancels and
  fetches build and test tasks on the legacy fixture on Windows and on the modern fixture on Linux, in CI.

### Skills

- **AC-82** — Given `resources/list`, then the three skills are listed as `farol://skills/<name>` with `text/markdown`;
  `resources/read` returns each body.
- **AC-83** — Given `prompts/list`, then the four existing prompts and the three skill prompts are listed; each skill
  prompt returns its skill's text.
- **AC-84** — Given the repository, then each served skill is byte-identical to `plugins/farol/skills/<name>/SKILL.md`
  (a test fails otherwise), and the plugin ships the three skills.
- **AC-85** — Given an eval round with the Farol arm run without the plugin (server only, skills read from resources
  and prompts), then its tool choices and tokens are reported next to a round with the plugin on the same tasks.

### Release

- **AC-86** — Given 0.3.0, then the benchmarks meet AC-35, AC-53 and AC-59 on both corpora; the release smoke tests
  include task creation, cancel and result with a real client that supports tasks, or record that none does; the
  version, CHANGELOG, README, wiki and `server.json` say 0.3.0.

## Deferred Decisions

| Decision | Fallback chosen now | Revisit when |
|---|---|---|
| The Skills over MCP extension | Skills as resources and prompts only | The extension leaves beta or the SDK supports it |
| Tasks through the SDK's own types | Farol's implementation over message filters, isolated in one place | An SDK release ships Tasks |
| The Tasks extension of MCP 2026-07-28 (`io.modelcontextprotocol/tasks`), which Claude Code declares | The 2025-11-25 tasks only; clients of the extension get synchronous calls | The next spec, or an SDK release that ships the extension |
| Tasks that ask the client for input | None of the four tools needs input | A tool needs to ask (for example a convert that wants a choice) |

## Open Questions

None.
