# Eval results, 2026-12-22: changes with dozens of callers

The [refactoring set](2026-12-18-refactoring-set-haiku.md) left one question open: does `dotnet_change_signature` pay off when a change reaches dozens of callers, and does the agent choose it there? Two new tasks on DNN Platform ask that. Both add a parameter that every caller must pass.

| Task | Callers | Shape |
|---|---:|---|
| `bc01-role-approved-only` | 47 in 28 files, 8 projects | An interface method and its implementation; calls differ in arguments and line breaks |
| `bc02-require-not-blank` | 93 in 34 files, 9 projects | A static guard method; almost every call has the same form |

Model `claude-haiku-5-5`, 4 runs per arm, 16 valid runs of 16. The server is the build before `doc` accepted a whole `<param>` element.

## Results

| | Farol | grep + build | Difference |
|---|---:|---:|---:|
| Success | 8/8 | 7/8 | |
| Tokens per task | 968k | 1.24M | −22% |
| Turns per task | 23.9 | 29.2 | |
| Minutes per task | 9.3 | 13.4 | |
| Runs that built every affected project | **7/8** | **2/8** | |

| Task | Tool chosen | Farol | Baseline | Farol tokens (range) | Baseline tokens (range) |
|---|---:|---:|---:|---:|---:|
| `bc01` | 3/4 | 4/4 | 3/4 | 902k (447k–1.17M) | 1.36M (1.14M–1.77M) |
| `bc02` | 0/4 | 4/4 | 4/4 | 1.03M (667k–1.20M) | 1.13M (719k–1.69M) |

List price per task was close: $0.033 against $0.036 on `bc01`, $0.029 against $0.031 on `bc02`.

## Reading

- **When the calls vary, the agent chooses the tool and it saves tokens.** The three `bc01` runs that used it spent 812k on average, and each spent less than every baseline run. The fourth, which edited with a script, spent 1.17M, like the baseline.
- **When the calls are uniform, it does not, and it does not need to.** On `bc02` every run of both arms rewrote the calls with a script. All passed. I cannot say what the tool would have cost there, since no run used it.
- **The build tool matters more than I expected.** Some affected projects are classic web projects that `dotnet build` and the Visual Studio 2022 MSBuild on this machine cannot build. `dotnet_build` finds the right MSBuild, so 7 of 8 Farol runs built every affected project. In the baseline, 2 of 8 found it by themselves; the other six said that some projects were not verified. This row comes from the agents' final answers.
- **The one failure is of that kind.** A `bc01` baseline run broke a call in a way StyleCop refuses (SA1117), in a project it could not build and reported as not verified.
- **The new `doc` is used.** All three runs that chose the tool passed it, and none wrote the `<param>` line by hand afterwards. Two sent the whole `<param>` element first and had to correct it. The tool now accepts that form.

## Limits

- Two tasks, one repository, one model, four runs per arm. The token ranges overlap on `bc02`, so its 8% is not a result.
- I wrote the tasks after seeing the earlier rounds, and there was no calibration round. The total of the two tasks is not comparable with the earlier sets.
- The gap in builds depends on the machine: both Visual Studio 2022 and a newer Visual Studio are installed, and only the newer one builds these projects.

## A defect in the harness

A pilot of these tasks marked correct changes as failures. The checks ran in the folder where the agent had worked, and an agent's own restore or build could leave packages there that broke the build of the check. Now the harness copies the files a run changed into a fresh workspace, checks them there, and keeps them as `changes.patch`. The pilot is not in the numbers above.

The defect also reached the set published on 2026-12-18; the correction is in [that file](2026-12-18-refactoring-set-haiku.md).

## Decision

Agents choose the tool where it saves tokens, so I leave its adoption as it is: no hook and no new instructions.

Data: `artifacts/evals/p5-many-callers-2`; the pilot in `artifacts/evals/p5-many-callers` (local).
