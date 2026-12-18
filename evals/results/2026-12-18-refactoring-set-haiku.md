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
- The pattern is the same for the misses: a change confined to one file, or to callers one grep finds, looks cheap enough to edit by hand, and the agent does not weigh the tool. Wording has done what it can here: the instructions already name both tools and say when to use them.
- The success clause could not be shown: the baseline failed 2 runs of 30. The harder set is harder in tokens, not in outcome, for an agent that builds after editing.
- Three runs per task give the direction, not a precise rate.

Data: `artifacts/evals/p5-refactoring-haiku` and `artifacts/evals/p5-regression-haiku` (local).
