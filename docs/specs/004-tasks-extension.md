# Spec 004: The MCP Tasks extension (2026-07-28)

**Status:** Approved (2026-12-02)
**Date:** 2026-12-02

> Source: the deferred decision of [spec 003](003-phase-3.md) on the 2026-07-28 tasks extension, which Claude Code
> declares. I confirmed it on 2026-12-02 ("pode começar o spec da extensão de tasks"), and the `/spec`
> questioning rounds followed. Every answer I gave is a requirement. Items marked *filled* fill gaps the rounds did
> not ask about and are confirmed at review.

## Process log

- 2026-12-02 — **Facts checked before the rounds.**
  - **Declaration.** The extension
    ([tasks.md](https://github.com/modelcontextprotocol/ext-tasks/blob/main/specification/2026-07-28/tasks.md),
    [schema.ts](https://github.com/modelcontextprotocol/ext-tasks/blob/main/schema/2026-07-28/schema.ts)) is
    `io.modelcontextprotocol/tasks`. The server declares it in `server/discover`, under `capabilities.extensions`.
    The client declares it on each request, in `_meta["io.modelcontextprotocol/clientCapabilities"].extensions`. A
    server must not return a `CreateTaskResult` to a request that does not declare the extension, "regardless of
    prior declarations".
  - **Who decides.** The server alone decides, per request, whether a `tools/call` becomes a task. There is no
    `task` field on the call and no per-tool declaration.
  - **`CreateTaskResult`.** Fields: `resultType: "task"`, `taskId`, `status`, `statusMessage?`, `createdAt`,
    `lastUpdatedAt`, `ttlMs` (set by the server, or null) and `pollIntervalMs?`.
  - **`tasks/get`.** Returns the task with `resultType: "complete"`. A `completed` task carries its `result`; a tool
    result with `isError: true` is `completed`, not `failed`. A `failed` task carries a JSON-RPC `error`. An
    `input_required` task carries `inputRequests`, which the client answers with `tasks/update`.
  - **`tasks/cancel`.** An empty acknowledgement. Cancellation is cooperative: a cancelled task may still end
    `completed` or `failed`.
  - **Removed methods.** There is no `tasks/result` and no `tasks/list`.
  - **Notifications.** Status updates are pushed as `notifications/tasks`. A client asks for them through
    `subscriptions/listen`, with `notifications.taskIds`. `notifications/progress` must not be sent for tasks.
  - **Errors.** -32021, with `data.requiredCapabilities`, for a client that did not declare the extension. -32602 for
    an unknown or expired task.
  - **Durability.** A task must be durable before `CreateTaskResult` is returned: a `tasks/get` for it must already
    resolve.
  - **The SDK.** The C# SDK on nuget.org is still at 2.4.0. It speaks 2026-07-28 (`server/discover`,
    `subscriptions/listen`) and has no task types, as spec 003 found.
  - **Claude Code 2.1.312.** A proxy on Farol's stdio (2026-12-02) showed that it declares the extension on
    `server/discover`, `subscriptions/listen`, `tools/list`, `prompts/list` and `resources/list`, but **not on
    `tools/call`**. So today it cannot get a task from any server.
- 2026-12-02 — **Round 1.** I took every recommendation.
  - Implement the extension, even though no client in hand would get a task from it today. Re-check Claude Code at the
    release and record what it does.
  - Keep the 2025-11-25 tasks: each request gets the form it asks for.
  - The server makes a task only when a call runs longer than a threshold. The threshold is configurable, about 2 s by
    default. A call that ends sooner answers with a plain result.
  - `input_required` and `tasks/update` are out of scope beyond what the extension requires. `tasks/update`
    acknowledges and ignores its answers, since no tool asks for input.
  - The release is **0.4.0**.
- 2026-12-02 — **Round 2.** I answered "continue", taken as accepting every recommendation.
  - **Which form a `tasks/*` request gets.** A request with protocol version 2026-07-28 gets the extension's form,
    or -32021 if it does not declare the extension. Other requests get the 2025-11-25 form. `tasks/result` and
    `tasks/list` under 2026-07-28 get -32601.
  - **One registry for both forms.** Both forms share retention, the 100 ended tasks per session, the workspace
    conflict and the convert undo. A task answers only in the form it was created in: the other form's `tasks/get`
    gets -32602 "unknown".
  - **Threshold.**
    - `Farol:TaskAfterSeconds` sets it: default 2; 0 makes every call of the four tools a task.
    - `Farol:Tasks=false` turns both forms off.
    - `ttlMs` comes from `Farol:TaskRetentionMinutes`.
    - The threshold does not apply to 2025-11-25 tasks: the client asked for a task, so it is created at once, as in
      0.3.0.
  - **Notifications.** A spike in slice 0 decides them. If `subscriptions/listen` with `taskIds` can be intercepted
    cleanly over SDK 2.4.0, `notifications/tasks` is implemented. If not, extension tasks are polled only and the
    notifications are deferred.
  - **Cancel.** A cancelled extension task has no `result`. What the convert undid, or could not undo, goes in
    `statusMessage`. The status becomes `cancelled` at once, as in 0.3.0, which the extension allows.
- 2026-12-02 — **Round 3.** I took every recommendation.
  - **When the threshold counts.** A call becomes a task once it has passed its checks and has run for the
    threshold. Time spent waiting behind another synchronous build counts, and the status message says the task
    waits.
  - **Cancelling the original request.** Once the task exists, a `notifications/cancelled` for the original request
    is ignored: only `tasks/cancel` stops the task.
  - **Holding the workspace.** Until the call becomes a task, it acts as a synchronous call and waits for other builds
    and tests. Once it is a task, it holds the workspace as a 0.3.0 task does: other builds and tests of it are
    refused with `conflict`, naming the task.
  - **A call that ends during the switch.** Once the server decides that a call becomes a task, the answer is the
    task, even if the call ends meanwhile. The task is then already `completed`, with its result in `tasks/get`.
  - **Targets.** All are measured in the CI benchmarks with the extension on:
    - a task within the threshold plus 200 ms;
    - `tasks/get` under 50 ms;
    - a call that ends before the threshold no slower than in 0.3.0, at most 50 ms more at p95.
  - **Proof.** End-to-end tests over the host's stdio, with a test client that speaks 2026-07-28 and declares the
    extension on `tools/call`. At the release, the proxy check of Claude Code is repeated and recorded. There is no
    eval round, since no agent would get a task.
- 2026-12-02 — **Gaps filled for review.** Authorization and integrations follow 0.3.0 unchanged (marked *filled*).
- 2026-12-03 — **Slice 0 spikes.** I ran them with a raw client that speaks 2026-07-28 over SDK 2.4.0
  (`ExtensionSpikeTests`).
  - **Request shape.** A 2026-07-28 request carries `io.modelcontextprotocol/protocolVersion`, `clientInfo` and
    `clientCapabilities` in `params._meta`, where a message filter reads them as JSON. No `initialize` comes first.
  - **`subscriptions/listen`.** The SDK handles it itself:
    - the request stays open;
    - the SDK sends `notifications/subscriptions/acknowledged` with `_meta["io.modelcontextprotocol/subscriptionId"]`
      set to the listen request's id;
    - the acknowledgement echoes only the list-changed subscriptions and drops `taskIds` without an error.

    So notifications are possible without replacing the SDK's handling:
    - the incoming filter records a listen request's `taskIds` under its id;
    - the outgoing filter adds the known ids to the matching acknowledgement;
    - `notifications/tasks` go out with the same `subscriptionId` in `_meta`.

    **AC-98 stays in scope.**
  - **`resultType`.** The SDK adds `resultType: "complete"` to the results it builds, such as `server/discover`, but not
    to the answers Farol's filters send themselves. The extension's answers set it explicitly.
  - **Today's handlers.** The 0.3.0 handlers also answer 2026-07-28 `tasks/*` requests, in the 2025-11-25 form, and
    `tasks/update` gets -32601. Slice 1 routes these requests by protocol version, as the API Contract says.
  - **The extension's text.** I re-read it, and it matches the facts logged above.
- 2026-12-03 — **Slice 1, the extension core.** I made these choices while building it (`ExtensionCoreTests`):
  - **Until slice 2,** an extension call becomes a task as soon as it is admitted, as `TaskAfterSeconds=0` will.
    The threshold comes with slice 2.
  - **Expiry.** `ttlMs` counts from creation, as the extension says. A task that ends after its ttl is still kept
    one minute after it ends, so the client's next poll finds its result.
  - **Forms stay apart everywhere.** The 2025-11-25 `tasks/list` lists only 2025-11-25 tasks. An expired id is
    "expired" only in its own form; in the other form it is "Unknown task", as AC-93 allows.
  - **Tools without task support.** A 2026-07-28 call of any other tool runs synchronously, even when it declares the
    extension. The server decides, so there is no -32601 as with a 2025-11-25 `task`.
  - **Progress.** The client's progress token gets the call's progress only until the task exists. After that, the
    progress is the task's status message only.
  - **A cancelled extension task** has the tool's own after-cancel text as its status message (a convert says what it
    restored). Slice 2 checks this end to end (AC-91).
  - **`server/discover` only.** The extension entry goes on `server/discover`. `initialize` belongs to 2025-11-25,
    so it keeps only `capabilities.tasks`.
  - **The SDK adds `_meta.serverInfo`** to every result, the filters' own answers included, so an acknowledgement
    is `resultType` plus that `_meta`.
  - **Tests.** `Farol.Tools` now shows its internals to `Farol.Tools.Tests`, so `FarolTask` and `TaskRegistry` are
    tested directly. This covers the JSON-RPC error that ends a task `failed`, and expiry on a manual clock.
- 2026-12-04 — **Slice 2, the threshold.** I made these choices (`ExtensionThresholdTests`):
  - **The threshold counts from admission.** That is when the tool has passed its checks: arguments,
    `--read-only` and the workspace it names. A build or test is admitted before it waits for the load or for its
    turn, so both waits count.
  - **Waiting is reported.** A call that waits for another build or test of the workspace in this process now
    reports "waiting for another build or test run of … to end". This is the status message AC-94 asks for. A
    synchronous call sends the same message as progress, which is new in 0.4.0 and harmless.
  - **The claim at the switch.** Until the switch, an extension build or test holds no claim and waits for its turn
    like a synchronous call. If another task holds the workspace, it is refused with `conflict` naming that task. At
    the switch it claims the workspace for its task, even while it still waits for its turn, so later calls are
    refused naming it. An extension convert claims at once, as a synchronous convert does, under its task's name.
  - **The conflict is checked before admission.** CI showed that an extension build could pass its checks, wait for
    the load past the threshold, and become a task that then failed with `conflict`. So an extension build or test
    is now refused before admission when a task holds the workspace, as a 2025-11-25 task is by its claim.
  - **Cancelling the original request.** The call runs under a request id of its own, so the filter catches
    `notifications/cancelled` for the original id itself. Before the switch, it stops the call, and the request gets
    no answer. After the switch, it is ignored. The switch and the cancel are decided under one lock, so exactly one
    of them wins.
  - **`CreateTaskResult` keeps the status message** it has at the switch (the waiting message, for one). Its status
    is `working` even if the call ended during the switch; `tasks/get` then shows `completed`.
- 2026-12-04 — **Slice 3, notifications** (`ExtensionNotificationTests`), as the slice 0 spike planned.
  - **The listen.** A `subscriptions/listen` with `notifications.taskIds` that declares the extension is recorded
    under its request id, then handed to the SDK. The SDK keeps it open and acknowledges it. The outgoing filter then
    adds to that acknowledgement the ids of this session's extension tasks it knows; others are dropped, as the SDK
    drops unknown subscriptions. Without the declaration, such a listen gets -32021, as the API Contract says.
  - **The notification.** `notifications/tasks` carries the task as `tasks/get` returns it, without `resultType`,
    plus the listen's `subscriptionId` in `_meta`. It goes out:
    - at each progress message, at most once per second;
    - on `tasks/cancel`;
    - when the call has returned, which also carries a convert's final status message.
  - **A task that already ended** when the listen is acknowledged gets its state at once. Without this, a call that
    ends between the `CreateTaskResult` and the listen would never be notified.
  - **The end of a listen.** A `notifications/cancelled` for the listen's id drops the subscription. The SDK still
    closes the listen.
- 2026-12-04 — **Slice 4, end to end.** `ExtensionStdioEndToEndTests` starts the host as a client does. It sets
  `--Farol:TaskAfterSeconds 0.5`, so that a build and a test outlast the threshold even on a fast runner. It speaks
  2026-07-28 over stdio and declares the extension on its calls. A build task is followed by `tasks/get` and
  `notifications/tasks`, a test task is cancelled, and another test task's result is read inline. It runs on the
  legacy fixture where Visual Studio's MSBuild is, and on the modern fixture elsewhere, as the 0.3.0 stdio test does.
  The test needed one change outside it: the raw client can now start the host in 2026-07-28 mode.
- 2026-12-14 — **Slice 5, exit and release.** The benchmark server now runs at the default threshold (2 s) instead of
  0, so the targets are measured as a client meets them. A build task's creation is timed beyond the threshold
  (target: p95 under 200 ms), and its `tasks/get` reads stay under 50 ms. For a call that ends before the threshold, I
  time twenty `dotnet_workspace` status calls in pairs, once without the declaration and once with it, and take the
  extra time of the second (target: p95 under 50 ms). Pairs measure what the extension costs a short call better than
  two separate series, which would mostly measure the machine's noise. The proxy check, repeated on Claude Code
  2.1.336, finds what 0.3.0 found: it declares the extension when it connects and in `subscriptions/listen`, but not
  on `tools/call`, so it gets no task (smoke tests, 2026-12-14). Neither the server instructions nor the prompts
  changed since 0.3.0, so AC-36 does not ask a person for V1–V6 in this release.

## Problem

Since 0.3.0, Farol runs `dotnet_build`, `dotnet_test`, `dotnet_workspace` (load) and `dotnet_convert_project` as MCP
tasks in the form of specification 2025-11-25. The clients have moved on. MCP 2026-07-28 replaced those tasks with an
extension, `io.modelcontextprotocol/tasks`:

- the server decides which calls become tasks;
- the result comes inline in `tasks/get`;
- `tasks/result` and `tasks/list` are gone.

Claude Code 2.1.312 speaks 2026-07-28 and declares the extension, though not yet on `tools/call`. A client that
adopts the extension gets nothing from Farol today: its long builds and tests hold the call open, and its own
timeouts can lose the result. Farol should serve the extension, so that such a client gets a task for a long call as
soon as it declares the extension where it counts.

## Scope

### In

- The extension for the four tools that support 2025-11-25 tasks:
  - a `CreateTaskResult` for a `tools/call` that declares the extension and runs past the threshold;
  - `tasks/get`, with the status and the `result` or `error`;
  - `tasks/cancel`;
  - `tasks/update`, as an acknowledgement.
- The `io.modelcontextprotocol/tasks` entry in the `server/discover` capabilities.
- `Farol:TaskAfterSeconds`.
- `notifications/tasks` through `subscriptions/listen`, if the slice 0 spike finds a clean way. Otherwise polling
  only, and the notifications are deferred.
- The 2025-11-25 tasks of 0.3.0, unchanged, next to the extension.
- Docs (README, wiki, CHANGELOG), benchmarks and 0.4.0.

### Out

- `input_required` with real input: no tool asks the client anything.
- Task support for other tools.
- Persisting tasks across server restarts. The extension asks for a durable task in the sense that `tasks/get`
  resolves before `CreateTaskResult` is returned, which the in-memory registry meets. A restart loses the tasks, as
  in 0.3.0.
- Streamable HTTP and its `Mcp-Name` header: Farol serves stdio only.
- An eval round.

## Domain Model

- **One task registry.** It is 0.3.0's `TaskRegistry`. Each task records its **form**, `2025-11-25` or `extension`,
  and answers only to requests of its own form.
- **Statuses.** An extension task is `working`, `completed`, `failed` or `cancelled`; `input_required` never occurs.
  The mapping differs from 2025-11-25 in one place:
  - in the extension, a tool result with `isError: true` makes the task `completed`, because the extension reserves
    `failed` for JSON-RPC errors;
  - in 2025-11-25, the same result makes the task `failed`.
- **Lifecycle of an extension call:**
  1. The call arrives. If it does not declare the extension, or tasks are off, it runs synchronously as in 0.3.0.
  2. It runs its checks. A refusal answers synchronously.
  3. It runs, synchronously, for up to `TaskAfterSeconds`. If it ends first, its result is the answer.
  4. Otherwise the server registers the task, and from then on `tasks/get` resolves. The call claims the workspace as
     a task, and the server answers `CreateTaskResult`. The call goes on under the task's cancellation.
  5. It ends `completed` (any tool result), `failed` (a JSON-RPC error) or `cancelled` (`tasks/cancel`).
- **Retention.**
  - `ttlMs` is `Farol:TaskRetentionMinutes` (default 60 minutes), counted from the task's creation, as the extension
    defines it.
  - Each session keeps at most 100 ended tasks, across both forms.
  - An expired task answers -32602 "expired".

## API Contract

| Request | Condition | Answer |
|---|---|---|
| `server/discover` | tasks on | `capabilities.extensions["io.modelcontextprotocol/tasks"] = {}`, next to 0.3.0's `capabilities.tasks` |
| `tools/call` of the four tools | declares the extension, passes its checks, still runs after `TaskAfterSeconds` | `CreateTaskResult`: `resultType: "task"`, `taskId`, `status: "working"`, `statusMessage?`, `createdAt`, `lastUpdatedAt`, `ttlMs`, `pollIntervalMs` (1000) |
| `tools/call` | ends before the threshold, is refused by its checks, or does not declare the extension | the synchronous result, as in 0.3.0 |
| `tasks/get` | protocol 2026-07-28, declares the extension, a task of this session and form | `resultType: "complete"` and the task: `result` when `completed`, `error` when `failed` |
| `tasks/cancel` | same | an empty result with `resultType: "complete"`; a working task becomes `cancelled` and its work stops |
| `tasks/update` | same | an empty result with `resultType: "complete"`; the answers are ignored |
| `subscriptions/listen` with `notifications.taskIds` | declares the extension (if slice 0 keeps notifications) | `notifications/subscriptions/acknowledged` naming the ids it knows of this session; then `notifications/tasks` with the full task, as `tasks/get` returns it, at each status change and at most once per second while the task works |
| `tasks/get`, `tasks/cancel`, `tasks/update`, `subscriptions/listen` with `taskIds` | protocol 2026-07-28, no declaration | -32021, `data.requiredCapabilities.extensions["io.modelcontextprotocol/tasks"] = {}` |
| `tasks/result`, `tasks/list` | protocol 2026-07-28 | -32601 |
| `tasks/*` | any other protocol version | the 2025-11-25 form, as in 0.3.0 |
| `tasks/get`, `tasks/cancel`, `tasks/update` | an unknown id, another form's task or another session's | -32602 "Unknown task" |
| same | an expired id | -32602 "expired" |

Farol never sends `notifications/progress` for an extension task. The tool's progress becomes the task's
`statusMessage`.

## Authorization

*Filled from 0.3.0, confirmed at review.*

- An extension task runs with exactly the rights of the synchronous call. `--read-only` and path trust are checked
  before it runs, so a refused call never becomes a task.
- Task ids are random (128 bits) and belong to the session that created them. Over stdio there is one session per
  process. Under 2026-07-28, the session key is the one 0.3.0 uses.

## Edge Cases & Failure Modes

- **The call ends while the task is being created:** the answer is still the task, already `completed`; its result
  is in `tasks/get`.
- **The client cancels the original request after the task exists:** ignored; `tasks/cancel` is the way.
- **The client cancels the original request before the threshold:** the call is cancelled as in 0.3.0, and no task
  is created.
- **`tasks/cancel` on an ended task:** an empty acknowledgement, and the status does not change. The extension's
  cancel is eventually consistent and is never an error for a known task.
- **A convert cancelled after it started writing:** its files are put back and the workspace reloads. The task is
  `cancelled`, and `statusMessage` says what was restored, or what could not be.
- **Waiting behind a synchronous build past the threshold:** the call becomes a task while it waits, and its status
  message says so.
- **A build or test while an extension task holds the workspace:** refused with `conflict`, naming the task, as with
  0.3.0 tasks.
- **`TaskAfterSeconds` = 0:** every admitted call of the four tools that declares the extension becomes a task.
- **A request of the other form for a task:** -32602 "Unknown task".
- **Shutdown:** running tasks of both forms are cancelled and get up to 10 s to end, as in 0.3.0.

## Non-Functional Requirements

- `CreateTaskResult` arrives within `TaskAfterSeconds` + 200 ms of the call's admission (p95).
- `tasks/get` answers in under 50 ms (p95).
- A call that ends before the threshold takes at most 50 ms more at p95 than the same call in 0.3.0.
- The CI benchmarks measure these on both corpora with the extension on, and the targets of specs 001–003 must still
  be met.

## Integrations

*Filled from 0.3.0, confirmed at review.*

- C# SDK 2.4.0, still the newest. The extension is built on its message filters, next to the 0.3.0 tasks, in
  `Infrastructure/Tasks`.
- Docs:
  - README: a configuration row for `Farol:TaskAfterSeconds`, and the note on clients;
  - `--help` and CHANGELOG;
  - wiki pages 07 and 12, or a new page;
  - `server.json` and the version files at 0.4.0.

## Acceptance Criteria

### Extension

- **AC-87** — Given tasks on, when a client sends `server/discover`, then the capabilities declare
  `extensions["io.modelcontextprotocol/tasks"]` as `{}`, and the 0.3.0 `tasks` capability is still there.
- **AC-88** — Given a client that declares the extension on `tools/call`, when `dotnet_build` runs longer than
  `TaskAfterSeconds`, then:
  - the answer is a `CreateTaskResult` with `resultType: "task"` and status `working`;
  - a `tasks/get` sent right after it resolves;
  - polling ends `completed`, with a `result` equal to the synchronous result.
- **AC-89** — Given the same client, when a call of the four tools ends before the threshold, or is refused by its
  checks (arguments, `--read-only`), then the answer is the synchronous result and no task exists.
- **AC-90** — Given a request that does not declare the extension on `tools/call`, as Claude Code 2.1.312 sends it,
  then no task is ever returned, however long the call runs.
- **AC-91** — Given an extension task, when the client sends `tasks/cancel`, then:
  - the answer is an empty result with `resultType: "complete"`;
  - `tasks/get` reports `cancelled`;
  - a test task's test host stops within 5 s;
  - a convert task cancelled after its first write puts the files back, and its `statusMessage` says so.
- **AC-92** — Given a tool result with `isError: true`, then the extension task ends `completed` with that result.
  Given a call that ends with a JSON-RPC error, then the task ends `failed`, with `error`.
- **AC-93** — Given protocol 2026-07-28:
  - `tasks/get`, `tasks/cancel` and `tasks/update` without the declaration get -32021, with
    `data.requiredCapabilities`;
  - `tasks/result` and `tasks/list` get -32601;
  - an unknown id, a 2025-11-25 task's id and an expired id get -32602.
- **AC-94** — Given an extension task holding a workspace, then any build or test of it is refused with `conflict`,
  naming the task: a synchronous call, a 2025-11-25 task or an extension call. An extension call that waits behind a
  synchronous build past the threshold becomes a task whose status message says it waits.
- **AC-95** — Given `tasks/update` for a known task, then the answer is an empty acknowledgement and the task is
  unchanged.
- **AC-96** — Given `Farol:Tasks=false`, then `server/discover` declares no tasks extension and every call answers
  synchronously. Given `Farol:TaskAfterSeconds=0`, then every admitted call of the four tools that declares the
  extension becomes a task.
- **AC-97** — Given the 0.3.0 task tests, then they all pass unchanged, in the 2025-11-25 form.
- **AC-98** — *Only if slice 0 keeps notifications.* Given `subscriptions/listen` with `taskIds` and the declaration,
  then the server acknowledges the ids it knows, and sends `notifications/tasks` with the full task at each status
  change. It never sends `notifications/progress` for an extension task.
- **AC-99** — Given the host over stdio and a client that speaks 2026-07-28 and declares the extension on
  `tools/call`, then a build task and a test task are created, followed, cancelled and read, end to end.

### Release

- **AC-100** — Given 0.4.0, then:
  - the benchmarks meet the targets of this spec and of specs 001–003 on both corpora;
  - the release smoke tests repeat the proxy check of Claude Code, and record whether it declares the extension on
    `tools/call` and whether it gets a task;
  - the version, CHANGELOG, README, wiki and `server.json` say 0.4.0.

## Deferred Decisions

| Decision | Fallback chosen now | Revisit when |
|---|---|---|
| `input_required`, and `tasks/update` with real input | `tasks/update` acknowledges and ignores; no tool asks | A tool needs to ask the client |
| `notifications/tasks`, only if the slice 0 spike drops them | Polling only | An SDK release handles `subscriptions/listen` task ids, or a client needs pushes |
| Retiring the 2025-11-25 tasks | Both forms served | No client in use sends 2025-11-25 tasks |
| Tasks through the SDK's own types | Farol's implementation over message filters | An SDK release ships the extension |

## Open Questions

None.
