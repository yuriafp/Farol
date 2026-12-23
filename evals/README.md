# Eval suite

The first exit criterion of [spec 001](../docs/specs/001-mvp.md): 30 tasks, 10 for each job the MVP serves, run three
times each in Claude Code with Farol and without it. With Farol, the success rate must be **at least 10 points higher**
and the tokens per task **at least 20% lower** than grep + build. Since grep + build with Sonnet 5.5 solved every one of
the first 30 tasks, the criterion is measured on [a harder set](#the-harder-set) with Claude Haiku 4.5; the first 30
stay as a regression set.

## How a run works

`Farol.Evals` creates a fresh workspace for every run: a copy of a fixture (committed as the baseline) or a git worktree
of an open-source repository at its pinned commit, prepared the way a developer's clone would be (restored, source
generators built). It then runs one headless Claude Code session in it (`claude -p`) with the task's prompt and grades
what the session left.

The two arms differ only by Farol's plugin:

| | Baseline: grep + build | Farol |
|---|---|---|
| Built-in tools | Bash, PowerShell, Read, Edit, Write, Glob, Grep, NotebookEdit, Task (subagents), task list, Skill, ToolSearch | the same |
| Added | nothing | the Farol plugin: its MCP server (the host built from this repository), its skill and its edit hook |

Nothing of the machine's own configuration reaches either arm: no user settings or instructions, installed plugins,
MCP servers, claude.ai connectors or auto-memory (`--setting-sources project,local`, `ENABLE_CLAUDEAI_MCP_SERVERS=false`,
`CLAUDE_CODE_DISABLE_AUTO_MEMORY=1`, and `claudeMdExcludes` for the user's own `CLAUDE.md` and rules, which
`--setting-sources` still loads), and no session is saved. The repository's own `CLAUDE.md` files stay: they are part
of the task. The session's init message shows the MCP servers and plugins: a run whose servers or plugins differ from
the arm's is reported and not counted. Web tools are off in both arms, so the tasks
stand on the repository alone. Builds may take minutes in both arms (shell and MCP timeouts are raised alike).

## What is measured

- **Success**: every check of the task passes. The checks run in a fresh workspace that receives the files the run
  changed, so what the agent restored or built cannot affect them. They are deterministic: patterns in the final reply,
  the content of files, the files changed since the baseline, and commands (build, tests, a behavioral script) with
  their exit codes.
- **Tokens per task**: every token of every model call in the session, subagents included (input, output, cache reads
  and cache writes), from Claude Code's per-model usage.
- Also reported: list-price cost, turns, minutes, and how many Farol-arm runs used Farol's tools at all.

Runs that hit the account's usage limit, were interrupted, or failed before the session started are not counted, and
the summary lists them. A session that times out is graded on what it left, like any other.

## The tasks

| Job | Fixture (`tests/fixtures`) | Open-source repository |
|---|---|---|
| Maintain legacy | `lm01`–`lm05`: callers across C#, VB and markup; methods only markup uses; a new parameter through every caller; a discount with its MSTest test; settings without leaking secrets | `dm01`–`dm05` on DNN Platform 10.3.3: implementations and injections; the callers of a method with same-named twins; a VB.NET fix checked by running it; a WebForms handler wired in code-behind; a rename across three projects |
| Migrate legacy | `lg01`–`lg05`: APIs missing on .NET 10; BinaryFormatter replaced; SDK-style project; packages.config to PackageReference; web.config to appsettings.json | `dg01`–`dg05` on DNN Platform: BinaryFormatter uses; projects already portable; obsolete WebRequest calls; a deprecated API removed; a library multi-targeted to net10.0 |
| Modern .NET | `md01`–`md08`: a null check on both target frameworks; vulnerable packages; a package upgrade; a rename with tests; implementations and DI; a type moved to its own file and namespace; a method extracted; a guard against null prices | `em01`–`em05` on dotnet/eShop: a repository and its registration; the handlers of an integration event; a domain rename; a total that ignored discounts, with a test; the tests behind a domain rule |

Each task folder holds `prompt.md` (what a developer would ask), `task.json` (repository, limits, checks) and a known
good outcome: `reference.md` for answers, `reference.patch` for changes. `validate` proves every task before money is
spent on it: on an untouched workspace some check fails, and with the reference answer and change every check passes.

Repositories are pinned in [`repos.json`](repos.json); DNN Platform and Umbraco CMS reuse the
[benchmark corpora](../benchmarks/README.md).

## The harder set

Spec 001's process log (2026-10-05 and 2026-10-06) fixed how this set is chosen before any of its runs:

- **Candidates:** the first 30 tasks plus 35 harder ones. `xm01`–`xm10` and `xg01`–`xg14` run on DNN Platform: the
  callers of one overload among same-named methods, or the writers of one property. `xu01`–`xu11` run on Umbraco CMS
  18.2.0: the callers of one overload of a service interface.
- **Answers:** they come from the compiler. [`oracle.ps1`](oracle.ps1) marks the member `[Obsolete]`, builds the
  solution and collects the CS0618 and BC40000 warnings. [`new-list-task.ps1`](new-list-task.ps1) writes the task with
  decoys, files that contain the same text but no use, which a correct answer must not list.
- **Calibration:** two grep + build runs per candidate on Haiku 4.5, not counted.
- **Selection:** [`select-calibrated.ps1`](select-calibrated.ps1) takes every candidate that grep + build failed at
  least once, in task-id order, up to 10 per job.
- **Measurement:** 3 fresh runs per arm on Haiku 4.5.

The oracle has one known blind spot. The compiler does not warn about an obsolete member used inside code that is itself
obsolete, so callers in deprecated classes are missing from its answers and can end up as decoys. The
[results](results/2026-10-07-haiku.md) measure the effect.

Umbraco's repository declares its own MCP servers in `.mcp.json`. They are disabled in both arms through
`.claude/settings.local.json`, which is kept out of git.

## The refactoring set

[Spec 005](../docs/specs/005-refactoring-adoption.md) asks whether the agent chooses Farol's refactoring tools when a
change is big enough to need them. Its set follows the harder set's rules, adapted to changes:

- **Candidates:** 17 refactorings, each made for one tool, which its `task.json` names in `tool`. `rd01`–`rd06` run on
  DNN Platform, `ru01`–`ru06` on Umbraco CMS 18.2.0, `re01`–`re05` on eShop. Each has a trap that text search misses:
  same-named members of other types or overloads, arguments of the same type whose order the compiler cannot check,
  callers in Visual Basic, a type with the same name in another namespace.
- **Answers:** each `reference.patch` is the change the tool made, applied in a scratch checkout. I wrote it by
  hand where the task asks for more than the tool does (`ru05` passes the new parameter on). The checks test the
  declarations, the call sites that the trap concerns, the members that must keep their names, the build and, on
  Umbraco and eShop, the unit tests.
- **Calibration:** two grep + build runs per candidate on Haiku 5.5, not counted.
- **Selection:** [`select-refactoring.ps1`](select-refactoring.ps1) takes every candidate grep + build failed at least
  once, in task-id order, up to 10, with at least two per tool. If failures alone cannot fill the set, the candidates
  whose calibration runs cost the most tokens fill it, and the output says which ones.
- **Measurement:** 3 fresh runs per arm on Haiku 5.5. The summary also says, per task, in how many Farol runs the
  agent chose the task's tool.

## The new tools' set

[Spec 006](../docs/specs/006-phase-6.md) (AC-141) asks whether the agent chooses the tools of 0.7.0 at all. Nine tasks,
one for each tool or new mode: `rd07` (inline a method), `rd08` and `rd09` (introduce a variable, a parameter), `rd10` (pull
members up), `ru07` (extract an interface), `em06` (retarget), `dg06` (replace APIs), `lg06` (appsettings.json) and `lg07`
(upgrade a package). `tool` in each `task.json` names it. There is no calibration: every task counts. The references are
the change the tool made, checked by the repository's build; in `em06` I wrote by hand what the new target needs.

## Changes with many callers

`bc01` and `bc02` add a parameter to a DNN Platform method with 47 and 93 callers. I wrote them after the refactoring
set, to see whether `dotnet_change_signature` pays off when a change reaches many files; there was no calibration round.
One has calls that differ from each other, the other has uniform calls that a script can rewrite.

## Running

Windows with the .NET 10 SDK, Visual Studio 2026 (DNN and the legacy fixture build with its MSBuild; the eShop
runs drop its MAUI projects from the solution before restoring, since they need workloads that track the SDK), git, and Claude Code signed in. Every run
is a real Claude Code session on that account: it counts against the plan's usage or the API bill.

```powershell
dotnet build Farol.slnx -c Release
$evals = "evals/Farol.Evals/bin/Release/net10.0/Farol.Evals.dll"

dotnet $evals validate                                   # prove the checks (no model calls)
dotnet $evals run --tasks lm01,md01 --runs 1             # a cheap smoke run
dotnet $evals run --out artifacts/evals/suite            # the suite: 30 tasks x 2 arms x 3 runs
dotnet $evals report --out artifacts/evals/suite         # rewrite summary.md

# spec 005's refactoring set: calibrate, select, measure
$haiku5 = "claude-haiku-5-5"
dotnet $evals run --tasks rd,ru,re --arms baseline --runs 2 --model $haiku5 --out artifacts/evals/p5-calibration-haiku
./evals/select-refactoring.ps1 -Calibration artifacts/evals/p5-calibration-haiku   # ends with "selected: <ids>"
dotnet $evals run --tasks <ids> --model $haiku5 --concurrency 2 --out artifacts/evals/p5-refactoring-haiku

# spec 006's new tools: measure
dotnet $evals run --tasks rd07,rd08,rd09,rd10,ru07,em06,dg06,lg06,lg07 --model $haiku5 --concurrency 2 --out artifacts/evals/p6-new-tools-haiku

# the harder set: calibrate, select, measure
$haiku = "claude-haiku-4-5-20251001"
dotnet $evals run --arms baseline --runs 2 --model $haiku --out artifacts/evals/calibration-haiku
./evals/select-calibrated.ps1 -Calibration artifacts/evals/calibration-haiku   # ends with "selected: <ids>"
dotnet $evals run --tasks <ids> --model $haiku --concurrency 4 --out artifacts/evals/suite-haiku
```

Options of `run`: `--tasks` (ids or prefixes, comma-separated), `--arms farol,baseline` (`farol-server` runs the server without the plugin's skills and hook), `--runs 3`,
`--model claude-sonnet-5-5`, `--concurrency 2`, `--max-cost-usd`, `--keep-workspaces true`. Arms alternate within each
round. Finished runs are kept: running again with the same `--out` resumes, which is also what to do after the usage
limit stops a suite. Each run leaves `run.json`, the session transcript (`transcript.jsonl`), the files it changed (`changes.patch`) and the check output in
`<out>/<task>/<arm>-<n>/`; `summary.md` aggregates them against the exit criterion. The exit code is 0 when the
criterion is met, 1 when it is not, 2 when the suite stopped early.

Workspaces live under `%LOCALAPPDATA%\Farol\evals\w` and are removed after each run.

## Results

- [2026-10-05](results/2026-10-05.md): Sonnet 5.5, 180 runs. Criterion not met: 97% success against 100%, tokens +8%.
- [2026-10-07](results/2026-10-07-haiku.md): Haiku 4.5 on the harder set, 180 runs. Criterion met: 59% success against
  28%, tokens −32%.
- [2026-11-25](results/2026-11-25-phase2-haiku.md): Haiku 5.5, spec 002's round on 7 tasks, 42 runs. 100% success in both
  arms, tokens −20%; the agent did not call the refactoring tools.
- [2026-11-30](results/2026-11-30-refactoring-adoption-haiku.md): the refactoring tools named in the server instructions,
  Farol arm on 6 tasks, 18 runs: `dotnet_move_type` and `dotnet_convert_project` chosen in 3 of 3 runs where they fit.
- [2026-12-02](results/2026-12-02-skills-without-plugin-haiku.md): the server without the plugin (`--arms farol-server`)
  against the plugin on the same 6 tasks, 36 runs: both 100%, the same tokens; no run read a skill in either arm.
- [2026-12-18](results/2026-12-18-refactoring-set-haiku.md): Haiku 5.5 on the refactoring set, 60 runs, and why two tools
  are not chosen on small edits. Tokens −40%; four tasks of ten miss the adoption goal.
- [2026-12-22](results/2026-12-22-many-callers-haiku.md): Haiku 5.5, two changes with 47 and 93 callers, 16 runs. 8 of 8
  against 7 of 8, tokens −22%; Farol runs built every affected project in 7 of 8, the baseline in 2 of 8.
- [2026-12-23](results/2026-12-23-new-tools-haiku.md): Haiku 5.5 on the tools of 0.7.0, 54 runs, 100% success in both arms,
  tokens −7%. Three of the nine tasks' tools are chosen; the goal is missed.
