# Eval results, 2026-11-30: refactoring tools chosen by the agent

A follow-up to the [Phase 2 round](2026-11-25-phase2-haiku.md). There, the agent never called the refactoring tools on its own, even in the tasks made for them. The change measured here tells the agent about them where it looks:

- the server instructions name `dotnet_rename`, `dotnet_change_signature`, `dotnet_move_type`, `dotnet_extract_method` and `dotnet_convert_project`, and when to use them;
- `dotnet_migration_plan` points its conversion tasks at `dotnet_convert_project`;
- the plugin's playbook says to use them while changing code.

Model `claude-haiku-5-5`, Claude Code 2.1.312. The Farol arm only, on the 6 tasks of the Phase 2 round where one of these tools fits, × 3 runs: 18 runs, all valid, all passed. The baseline arm runs no Farol code, so it does not change.

## Result

| Task | Tool that fits | Runs calling it: before → now | Farol tokens: before → now |
|---|---|---|---:|
| md06-move-system-clock | `dotnet_move_type` | 0/3 → **3/3** | 173k → 158k |
| lg04-packagereference-tests | `dotnet_convert_project` | 0/3 → **3/3** | 472k → 251k |
| lg03-sdk-style-core | `dotnet_convert_project` | 0/3 → 1/3 | 465k → 659k |
| lm03-add-parameter | `dotnet_change_signature` | 0/3 → 1/3 | 262k → 260k |
| md04-rename-total | `dotnet_rename` | 3/3 → 3/3 | 133k → 160k |
| md07-extract-discount | `dotnet_extract_method` | 0/3 → 0/3 | 102k → 105k |

## Reading

- With the tools named in the instructions, the agent moved the type and converted packages.config through Farol in every run. The conversion halved the tokens of `lg04`.
- `lg03` varies a lot between runs (457k to 1,002k tokens).
- `dotnet_extract_method` was never chosen. The task names the expression to extract, and the tool asks for a line range, so the agent edits directly.
- Three runs per task give the direction, not a precise rate.
