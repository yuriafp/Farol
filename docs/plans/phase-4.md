# Phase 4 plan — spec 004

Implements [spec 004](../specs/004-tasks-extension.md) (approved 2026-12-02): the MCP Tasks extension of protocol
2026-07-28, next to the 2025-11-25 tasks of 0.3.0. As in the earlier phases, each slice ends green: the build has no
warnings, all tests pass, and tests named after the acceptance criteria cover them. The phase ships as one release at
the end (0.4.0), after the exit criteria.

| # | Slice | Acceptance criteria | Status |
|---|---|---|---|
| 0 | Spikes, each logged in the spec. **Notifications:** can `subscriptions/listen` with `notifications.taskIds` be intercepted over SDK 2.4.0's message filters without breaking the SDK's own list-changed subscription? This decides whether AC-98 stays. **Request shape:** where 2.4.0 puts a 2026-07-28 request's protocol version and client capabilities (the `_meta` keys), and how a filter reads them. Re-read the extension's text for any difference from the spec | — | done (2026-12-03: the SDK keeps `subscriptions/listen` open and acknowledges with the request id as `subscriptionId`, dropping `taskIds`; filters can add them, so AC-98 stays; `RawMcpClient` gained a 2026-07-28 mode; `ExtensionSpikeTests` guards the SDK behavior) |
| 1 | Extension core: the task's form in `FarolTask` and `TaskRegistry`; the `server/discover` entry; `tasks/get`, `tasks/cancel` and `tasks/update` in the extension's form, chosen by protocol version; -32021, -32601 and -32602; `isError` mapped to `completed`; `Farol:Tasks` covers both forms | AC-87, AC-92, AC-93, AC-95, AC-97 | done (2026-12-03: an extension call becomes a task when admitted until slice 2 adds the threshold; `ExtensionCoreTests`; the 0.3.0 task tests pass unchanged) |
| 2 | The threshold: `Farol:TaskAfterSeconds`; an admitted call runs synchronously, then becomes a task, with the answer always the task once the switch is decided; the workspace claim moves from synchronous to task at the switch; a cancel of the original request is ignored after the switch; waiting behind a synchronous build counts, and the status message says so | AC-88 – AC-91, AC-94, AC-96 | done (2026-12-04: `Farol:TaskAfterSeconds`, the claim at the switch, the original request cancelled before the switch; `ExtensionThresholdTests`) |
| 3 | Notifications, if slice 0 keeps them: `subscriptions/listen` with `taskIds`, the acknowledgement, and `notifications/tasks` at each status change, at most once per second while a task works; never `notifications/progress` for an extension task | AC-98 | done (2026-12-04: listen recorded by request id, acknowledgement completed with the known ids, `notifications/tasks` at progress, cancel and end, ended tasks notified at once; `ExtensionNotificationTests`) |
| 4 | End to end: `RawMcpClient` speaks 2026-07-28 and declares the extension on `tools/call`; build and test tasks over the host's stdio, on the legacy fixture (Windows) and the modern one (Linux), in CI | AC-99 | done (2026-12-04: `ExtensionStdioEndToEndTests`, the host over stdio at 2026-07-28 with `--Farol:TaskAfterSeconds 0.5`: a build task followed by `tasks/get` and `notifications/tasks`, a test task cancelled, a test task read inline; legacy fixture on Windows, modern on Linux) |
| 5 | Exit and release: the benchmarks gain the extension's targets (a task within the threshold + 200 ms, `tasks/get` under 50 ms, a call that ends before the threshold at most 50 ms slower at p95); the smoke tests repeat the Claude Code proxy check; docs, wiki and 0.4.0 | AC-100 | in progress (2026-12-14: the benchmarks gain the short-call overhead and run at the default threshold; the proxy check on Claude Code 2.1.336 is recorded; version, CHANGELOG and READMEs say 0.4.0) |

## Order

The spikes come first, because they decide a slice (3) and the request plumbing everything else uses. The core (1)
gives the extension's methods over tasks that already exist; the threshold (2) is what creates extension tasks, so it
follows. Notifications (3) build on both. The end-to-end client (4) proves the whole, and the release (5) is last.
