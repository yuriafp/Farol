# Eval results, 2026-12-02: the server without the plugin

AC-85 of [spec 003](../../docs/specs/003-phase-3.md). In 0.3.0 the playbook moved into three skills (`modernize`,
`maintain-legacy`, `refactor`). The server now serves the same files to every client, as resources
`farol://skills/<name>` and as prompts. This round runs the Farol arm two ways on the same tasks:

- **with the plugin:** the MCP server, the plugin's skills and the edit hook, as Claude Code users install it;
- **with the server alone** (`--arms farol-server`): the same server with no plugin skills and no hook. The skills
  are only the server's resources and prompts, and the session has `ListMcpResourcesTool` and `ReadMcpResourceTool`.

Model `claude-haiku-5-5`, Claude Code 2.1.312, built from commit `ff0b721`. The 6 tasks are those of the
[2026-11-30 round](2026-11-30-refactoring-adoption-haiku.md), run 3 times per arm: 36 runs. All 36 were valid and all
passed. The baseline arm runs no Farol code, so it was not run again.

## Result

| | With the plugin | Server alone |
|---|---:|---:|
| Success rate | 100% (18/18) | 100% (18/18) |
| Tokens per task | 284k | 284k |
| Farol calls per task | 3.0 | 2.5 |
| Runs using Farol's tools | 13/18 | 11/18 |
| Runs reading a skill (the Skill tool or a resource) | 0/18 | 0/18 |

| Task | Tool that fits | Runs calling it: plugin / server alone | Tokens: plugin / server alone |
|---|---|---|---:|
| md06-move-system-clock | `dotnet_move_type` | 3/3 / 2/3 | 204k / 170k |
| lg04-packagereference-tests | `dotnet_convert_project` | 3/3 / 3/3 | 245k / 225k |
| lg03-sdk-style-core | `dotnet_convert_project` | 1/3 / 0/3 | 750k / 768k |
| lm03-add-parameter | `dotnet_change_signature` | 2/3 / 3/3 | 257k / 291k |
| md04-rename-total | `dotnet_rename` | 3/3 / 3/3 | 144k / 149k |
| md07-extract-discount | `dotnet_extract_method` | 0/3 / 0/3 | 105k / 104k |

Shell calls: 52 with the plugin, 60 with the server alone. Most of the difference is PowerShell, with 2 calls
against 15.

## Reading

- Without the plugin, these tasks went as well. Success and tokens were the same, and tool choices were close; each
  task's difference is within the run-to-run variance the earlier rounds showed (`lg03` varied from 457k to 1,002k
  tokens there).
- The agent read no skill in either arm. It called neither the Skill tool nor a skill resource. On these tasks, the
  choice of tool comes from the server instructions and the tool descriptions, which both arms see. The skills did not
  drive the choice. A task that asks for a whole migration or a legacy maintenance plan would be the place to measure
  whether an agent reads them.
- Without the hook, `dotnet_check` was never called. With the plugin, it was called once. Each task ended with a build
  or a test, which caught the errors in both arms.
