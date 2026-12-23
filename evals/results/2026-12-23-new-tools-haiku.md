# Eval results, 2026-12-23: the tools of 0.7.0

[Spec 006](../../docs/specs/006-phase-6.md) (AC-141) asks whether the agent chooses the new tools of 0.7.0 at all: nine tasks, one for each tool or new mode, in DNN Platform, Umbraco, eShop and the legacy fixture. No prompt names a tool. A tool counts as chosen when 2 of 3 runs use it.

Model `claude-haiku-5-5`, 3 runs per arm, 54 valid runs of 54. The account's usage limit stopped the round once; the harness ran the two runs it cut again.

**The goal is not met: three tools of nine tasks are chosen.** Success is the same in both arms, as AC-141 asks.

## Results

| | Farol | grep + build | Difference |
|---|---:|---:|---:|
| Success | 27/27 | 27/27 | |
| Tokens per task | 311k | 334k | −7% |
| Turns per task | 11.3 | 13.0 | |
| Minutes per task | 2.3 | 2.0 | |

| Task | Tool | Chosen | Farol tokens | Baseline tokens |
|---|---|---:|---:|---:|
| `lg06` write appsettings.json without secrets | `dotnet_appsettings` | **3/3** | 133k | 108k |
| `lg07` upgrade MSTest in a packages.config project | `dotnet_upgrade_package` | **2/3** | 457k | 739k |
| `ru07` extract an interface | `dotnet_extract_interface` | **3/3** | 307k | 473k |
| `rd07` inline a method with five calls | `dotnet_inline_method` | 0/3 | 229k | 192k |
| `rd08` put a repeated call in a variable | `dotnet_introduce` | 0/3 | 152k | 137k |
| `rd09` make a value a parameter | `dotnet_introduce` | 0/3 | 232k | 168k |
| `rd10` move members to a new base class | `dotnet_pull_members_up` | 0/3 | 392k | 414k |
| `em06` retarget a library | `dotnet_convert_project` | 0/3 | 566k | 470k |
| `dg06` replace obsolete cryptography types | `dotnet_replace_api` | 0/3 | 334k | 306k |

## Reading

- **The chosen tools save the agent from finding something out.** `dotnet_upgrade_package` knows the paths, props and references of the new version, `dotnet_extract_interface` writes every member's signature, and `dotnet_appsettings` knows which settings are secrets.
- **The others lose to an edit the agent can already see.** `rd07`, `rd08`, `rd09` and `rd10` change one or two files, which the agent has read by the time it decides. It edits them, and all twelve runs pass. `dg06` is a one-line `sed`, and `em06` starts with one line of the project file; the work is in the errors that follow.
- **It is not for lack of being told.** The server's instructions name each tool and say to prefer them "even for a handful of uses", and the agent had them. The tools may still pay off on larger changes, as `dotnet_change_signature` did with [dozens of callers](2026-12-22-many-callers-haiku.md). This round does not show that.
- **Where no new tool is chosen, Farol costs a little more:** 13% more tokens over those six tasks. Several of those runs loaded `dotnet_build` for the last step.
- **Two upgrades in one project collide.** Both `lg07` runs that used the tool previewed the two packages together and applied them together. The second write was refused, since the first had changed the project, and the agent previewed again. The refusal is right, but it costs two calls.

## Limits

- One small task per tool, one model, three runs per arm. The token differences of single tasks are within what runs vary.
- Every run passes in both arms, so the round says nothing about correctness: the tasks are too easy for that.
- I wrote the tasks knowing the tools, and there was no calibration round. I made four tasks' checks stricter and replaced one task before the round, and changed none after seeing results.
- The server ran with the longer instructions of that day. I shortened them afterwards for [other reasons](../../docs/specs/006-phase-6.md), and did not measure the shorter text.

## Decision

I release 0.7.0 with the goal missed and say so. The tools do what they say, they cost an agent nothing when it does not call them beyond their names in the instructions, and people can ask for them by name. I do not push the agent harder: on changes this small, its own edit is as good. What I would try next is a larger task per tool, and one call that upgrades several packages.

Data: `artifacts/evals/p6-new-tools-haiku` (local).
