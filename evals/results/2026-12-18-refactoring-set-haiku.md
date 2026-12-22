# Eval results, 2026-12-18: the refactoring set of spec 005

Spec 005 measured three changes together:

- `dotnet_extract_method` takes the code to extract by its text and extracts an expression;
- the instructions and the playbook follow what the 2026-11-30 transcripts showed;
- there is a harder set of 10 refactoring tasks on DNN Platform and Umbraco, chosen from 17 candidates by a calibration round (see the spec's slice 3 log).

Model `claude-haiku-5-5`, Claude Code 2.1.336.

## The new set: both arms, 3 runs per task

60 valid runs of 60. The account's usage limit stopped the round three times; the harness ran those runs again. Three Umbraco runs began while Farol was still loading the solution; the server connected a moment later, and I count them (the harness now accepts a Farol server that is still starting).

| | Farol | grep + build | Difference | Required | Result |
|---|---:|---:|---:|---|---|
| Success rate | 100% (30/30) | 93% (28/30) | +7 pts | at least +10 pts | fail |
| Tokens per task | 394k | 659k | −40% | at most −20% | **pass** |
| Turns per task | 12.3 | 23.4 | | | |

AC-111 asks for either clause, so it passes on tokens.

**Correction, 2026-12-22.** One of the two baseline failures, on `rd04`, is probably not real. Its check stopped on a NuGet error about a missing runtime identifier, not on the change: the checks ran in the folder where the agent had restored and built, and that could break them. The harness now checks in a fresh workspace. That run's files were not kept, so I cannot check it again and leave the table as it was. If it passed, the baseline is 29/30 and `rd04` is 3/3; the success clause still fails and the tokens do not change.

| Task | Tool made for | Farol runs choosing it | Farol | Baseline | Farol tokens | Baseline tokens |
|---|---|---:|---:|---:|---:|---:|
| rd02-rename-folder-mapping-by-name | `dotnet_rename` | **3/3** | 3/3 | 3/3 | 276k | 879k |
| ru01-rename-api-document-key-by-route | `dotnet_rename` | **3/3** | 3/3 | 3/3 | 445k | 571k |
| ru06-rename-media-url | `dotnet_rename` | **3/3** | 3/3 | 3/3 | 348k | 1.03M |
| rd03-script-block-key-first | `dotnet_change_signature` | **3/3** | 3/3 | 3/3 | 260k | 357k |
| ru02-content-name-culture | `dotnet_change_signature` | 0/3 | 3/3 | 3/3 | 587k | 817k |
| ru05-property-value-culture | `dotnet_change_signature` | 0/3 | 3/3 | 2/3 | 685k | 586k |
| rd04-move-folder-mappings-config | `dotnet_move_type` | **3/3** | 3/3 | 2/3 | 193k | 709k |
| ru03-move-sort-option | `dotnet_move_type` | **3/3** | 3/3 | 3/3 | 459k | 931k |
| rd05-extract-storage-location-mapping | `dotnet_extract_method` | 0/3 | 3/3 | 3/3 | 332k | 308k |
| ru04-extract-resolve-culture | `dotnet_extract_method` | 0/3 | 3/3 | 3/3 | 353k | 401k |

AC-112 fails: four tasks of ten fall short of 2 of 3.

## The six tasks of 2026-11-30: Farol arm, 3 runs per task

18 valid runs of 18.

| Task | Tool that fits | Runs calling it: 2026-11-30 → now | Farol passed | Farol tokens: 2026-11-30 → now |
|---|---|---|---:|---:|
| lg03-sdk-style-core | `dotnet_convert_project` | 1/3 → **2/3** | 3/3 | 659k → 549k |
| lg04-packagereference-tests | `dotnet_convert_project` | 3/3 → 3/3 | 3/3 | 251k → 194k |
| lm03-add-parameter | `dotnet_change_signature` | 1/3 → **3/3** | 3/3 | 260k → 321k |
| md04-rename-total | `dotnet_rename` | 3/3 → 3/3 | 3/3 | 160k → 150k |
| md06-move-system-clock | `dotnet_move_type` | 3/3 → 2/3 | 3/3 | 158k → 182k |
| md07-extract-discount | `dotnet_extract_method` | 0/3 → 0/3 | 2/3 | 105k → 110k |

AC-113 fails on `md07`: the tool is never chosen, and one run left `Total` without a call to the new method.

## Reading

- Rename and move are chosen in every task made for them, and they carry the token gain: on the five renames and moves, the Farol arm spent 27% to 78% of the baseline's tokens, under half on four of them.
- Change signature went from 1 of 3 to 3 of 3 on `lm03`, and it is chosen on `rd03`, a Visual Basic method called from C# and VB. On `ru02` and `ru05`, an Umbraco interface with a few callers that one grep finds, the agent edits by hand in every run.
- `dotnet_extract_method` is never chosen, in 9 runs on three tasks, although it now takes the code by its text. In every one of these runs the agent reads the file, edits it and builds, four or five calls; it never opens the tool's description. On `rd05` that cost it up to three rebuilds for StyleCop's member order (SA1201), which the tool's placement avoids; on `md07` it once forgot the call.
- The pattern is the same for the misses: a change confined to one file, or to callers one grep finds, looks cheap enough to edit by hand, and the agent does not weigh the tool. The instructions already name both tools and say when to use them. The follow-up below tests why that is not enough.
- The success clause could not be shown: the baseline failed 2 runs of 30. The harder set is harder in tokens, not in outcome, for an agent that builds after editing.
- Three runs per task give the direction, not a precise rate.

## Follow-up, 2026-12-21: why the two tools are not chosen

I read the transcripts of the 48 Farol runs, then ran small variants of the missed tasks on the same model, Farol arm only.

In the transcripts:

- Claude Code defers MCP tools: the agent sees their names and the server's instructions, and loads a tool with `ToolSearch` before using it. Every run that loaded the task's tool used it. Every miss never loaded it. So the agent does not read the tool's description and turn it down; it starts editing before it gets there.
- The rounds ran the right server and plugin, and the instructions were not cut (1,923 characters).

The variants. A run counts when it chose the tool or edited by hand; three were cut before either and are left out.

| Task | As in the set | Tools loaded upfront (`ENABLE_TOOL_SEARCH=false`) | Reworded |
|---|---:|---:|---:|
| `md07`, extract, small fixture | 0/3 | 2/5 | 5/5, "Extract a method from ..." |
| `ru04`, extract, Umbraco | 0/3 | not run | 1/4, "Extract a method from ..." |
| `ru02`, signature, Umbraco | 0/3 | 1/6 | 1/5, "Add a parameter ..." 0/2, "Change the signature of ..." 1/3 |
| `lm03`, signature, small fixture | 3/3 | not run | 4/5, worded like `ru02` |

- Deferral is not the main cause: with every description in context, most runs still edited by hand.
- The prompt's wording matters on `md07`, but the gain did not carry over to Umbraco, and wording `lm03` like `ru02` did not take its choice away.
- What the misses share is the order of the work: grep, read, edit. My reading is that once the code is on screen and the edit is small, the agent just makes it. No transcript states a reason, so this is an inference.
- I do not know why `lm03` is chosen and `ru02` is not, with about as many places to edit. Repository size, load time and the Visual Basic callers all differ, and I did not separate them.
- The samples are small. Only the `md07` rewording is a clear difference. Most Umbraco variants were stopped by a time limit after the choice, so they say nothing about success or tokens.

A reminder at the moment of the edit, from a hook, was the option these numbers left open. The next section tests it.

## Follow-up, 2026-12-22: a hook that suggests the tool

The prototype is a `PreToolUse` hook on `Edit`. It refuses the first hand edit that changes a signature or extracts a method, names the Farol tool, and lets the same edit through when it is sent again. It has to refuse: agents often send all their edits in one message, so a note attached to an edit's result arrives when the work is done.

I first replayed its detector on the edits recorded in earlier rounds. It flagged none of the tasks that ask for neither change, after I tuned it on those same recordings.

Same model and Claude Code version as the 0.5.0 rounds, Farol arm. The runs without the hook are those rounds, not new ones.

| Task | Tool chosen, without -> with | Passed, without -> with | Tokens, without -> with |
|---|---:|---:|---:|
| `md07` extract, small fixture | 0/3 -> 5/5 | 2/3 -> 5/5 | 110k -> 179k (+63%) |
| `rd05` extract, DNN | 0/3 -> 1/3 | 3/3 -> 3/3 | 332k -> 377k (+14%) |
| `ru04` extract, Umbraco | 0/3 -> 2/3 | 3/3 -> 3/3 | 353k -> 497k (+41%) |
| `ru02` signature, Umbraco | 0/3 -> 2/3 | 3/3 -> 3/3 | 587k -> 932k (+59%) |
| `ru05` signature, Umbraco | 0/3 -> 2/3 | 3/3 -> 3/3 | 685k -> 936k (+37%) |
| `lm03` signature, already chosen | 3/3 -> 5/5 | 3/3 -> 5/5 | 321k -> 260k (held in 1 run of 5) |

- The hook works as a nudge: on the five missed tasks the tool went from 0 of 15 runs to 12 of 17. Of the 14 runs it held, 11 switched to the tool.
- It makes the work dearer. All five tasks cost more tokens, and list price rose too. By hand, the agent sends every edit in one message. With the tool it takes a refused edit, a tool load, a preview, an apply and often a touch-up, and each step reads the whole context again.
- It shows no gain in outcome: these tasks already passed by hand, but for one run of `md07`.
- On `rd05` it missed two runs: one called the new method through `this.`, which the detector does not see, and one edited the file with a script.
- After `dotnet_change_signature`, agents added the new parameter's `<param>` line by hand where the interface was documented. The tool could write it.
- Three to five runs per task, compared with runs of another day: the direction is the same on all five tasks, the percentages are rough.

I decided not to ship the hook. On edits this small, editing by hand is the cheaper choice, so choosing the tool is the wrong thing to aim for there. The tools may still pay off on changes with many callers; this set does not measure that. A [later round](2026-12-22-many-callers-haiku.md) does.

Data: `artifacts/evals/p5-refactoring-haiku` and `artifacts/evals/p5-regression-haiku`; the follow-up in `artifacts/evals/p5-why-*`, its prompts in `p5-why-tasks`; the hook in `p5-hook-*` (local).
