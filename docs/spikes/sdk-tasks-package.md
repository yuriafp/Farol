# Spike: the SDK's tasks package against spec 004

On 2026-12-11, before slice 5 of [spec 004](../specs/004-tasks-extension.md), I checked whether
`ModelContextProtocol.Extensions.Tasks` (the C# SDK's package for the 2026-07-28 tasks extension, on nuget.org since
2.0.0, read at 2.4.1 from its source) can replace Farol's own extension code in `src/Farol.Tools/Infrastructure/Tasks`.
This answers the spec's deferred decision "Tasks through the SDK's own types".

## Decision

- **Server: keep Farol's implementation.** The package's server side makes every call that declares the extension a
  task at once. Spec 004 is built on the threshold, the workspace claim at the switch, the status message and the
  listen, and the package has hooks for none of them. The 2025-11-25 tasks, most of the 1,391 lines, are not in it at
  all.
- **Client: use it.** The benchmarks now create, read and cancel tasks through the package's client
  (`CallToolAsTaskAsync`, `GetTaskAsync`, `CancelTaskAsync`) instead of raw requests. Each benchmark run is then also
  a check that the SDK's own client understands Farol's `CreateTaskResult` and `tasks/get`.
- **Revisit** when the package lets a server run a call synchronously first and decide later, update a task's status
  message, and answer `subscriptions/listen` task ids.

## What the package does

- `WithTasks(store, options)` registers `tasks/get`, `tasks/update` and `tasks/cancel` handlers and a call-tool
  filter. For a call that declares the extension under 2026-07-28, the filter calls `IMcpTaskStore.CreateTaskAsync`,
  starts the tool in the background and answers `CreateTaskResult` at once.
- `McpTasksOptions.ExecutionModeSelector` picks, per call, `Synchronous`, `Optional` (a task when declared) or
  `Required`.
- `tasks/cancel` marks the task cancelled in the store and cancels the tool's token. A protocol exception ends it
  `failed`, any other exception ends it `completed` with `isError`.
- `IMcpTaskStore` and `InMemoryMcpTaskStore`: create, get, set completed, failed, cancelled, input requests.
- Typed protocol models (`CreateTaskResult`, `GetTaskResult` by status, `TaskStatusNotificationParams`),
  `TasksProtocol` constants, `SendTaskStatusNotificationAsync`, and the client helpers above.

## Gaps against spec 004

| Spec 004 | The package |
|---|---|
| `TaskAfterSeconds`: a call becomes a task only if it still runs after the threshold; sooner, its own result (AC-88, AC-89, AC-96, the 50 ms target) | No threshold: an `Optional` call is a task before the tool starts |
| A call refused by its checks answers synchronously (AC-89) | The checks run in the background, after the task exists, so a refusal is a `completed` task with `isError` |
| The workspace is claimed at the switch, and other builds and tests are refused naming the task (AC-94) | No hook between task creation and the tool; the tool cannot learn its task id |
| Progress becomes the task's `statusMessage`, and no `notifications/progress` for a task | The store has no status-message update; the background call keeps the client's progress token |
| A cancelled convert says in `statusMessage` what it restored (AC-91) | `SetCancelledAsync` takes no message |
| `notifications/tasks` through `subscriptions/listen` `taskIds` (AC-98) | Not handled: only a helper that sends one notification |
| The 2025-11-25 tasks next to the extension, one registry, each task answering in its own form (AC-97, AC-93) | Not in the package. Its handlers answer -32601 to `tasks/get` and `tasks/cancel` under any older protocol, so Farol's filter would still have to answer those first |
| The extension only on `server/discover`, none with `Farol:Tasks=false` (AC-87, AC-96) | `WithTasks` adds it to the server's capabilities, so `initialize` declares it too, and it is fixed when the host is built |
| Tasks per session, at most 100 ended per session, "expired" for a dropped id, kept a minute after an end past the ttl | `InMemoryMcpTaskStore` has no sessions and no cap, and forgets an expired task ("Unknown task"). `IMcpTaskStore` gets no session, so a custom store could not separate them either |

Using only the package's handlers for `tasks/get`, `tasks/cancel` and `tasks/update`, with
`ExecutionModeSelector` set to `Synchronous` and a store over `TaskRegistry`, was also weighed. It removes about 40
lines from `TaskFilters.ExtensionAsync`, adds a store adapter of about the same size, and still breaks AC-87, AC-96
and the "expired" answer of AC-93. Not done.

## Risks of the version

- The package depends on exactly the same `ModelContextProtocol` version (`[2.4.1]`), so the two move together.
  This branch raises Farol from 2.4.0 to 2.4.1 for that.
- 2.4.1 drops `WhenWritingNull` as the default of `McpJsonUtilities.DefaultOptions` (the SDK's own types now carry it
  per property). Farol serializes its tool output with its own options (`ToolOutput`, nulls written on purpose), and
  the task code serializes only SDK types, so no change is expected; CI on this branch is the check.
