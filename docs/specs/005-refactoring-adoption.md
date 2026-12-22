# Spec 005: Refactoring tools the agent chooses

**Status:** Approved (2026-12-14)
**Date:** 2026-12-14

> Source: the open items of the [2026-11-30 adoption round](../../evals/results/2026-11-30-refactoring-adoption-haiku.md)
> and of the [Phase 2 round](../../evals/results/2026-11-25-phase2-haiku.md). I asked for this spec on 2026-12-14 ("pode
> começar a spec 005"), confirmed the restated idea with all three fronts together, and answered the `/spec` questioning
> rounds the same day. Every answer I gave is a requirement. Items marked *filled* fill gaps the rounds did not ask
> about and are confirmed at review.

## Process log

- 2026-12-14 — **Facts checked before the rounds.**
  - **Adoption so far.** In the 2026-11-30 round (Haiku 5.5, Farol arm, 3 runs per task), after the server
    instructions, `dotnet_migration_plan` and the playbook named the refactoring tools: `dotnet_move_type` 3/3,
    `dotnet_convert_project` for packages.config 3/3, `dotnet_rename` 3/3, `dotnet_convert_project` for SDK-style 1/3,
    `dotnet_change_signature` 1/3, `dotnet_extract_method` 0/3.
  - **Why extract is never chosen.** `dotnet_extract_method` takes `path`, `startLine` and `endLine` and moves whole
    statements only. `md07` asks to extract an expression (the value assigned to `discount`), which the tool cannot do
    at all. Roslyn's extract method on that expression gives `private decimal DiscountFor(decimal weekendDiscount)`,
    which is what `md07`'s checks expect, so the task stays as it is.
  - **The evals measure cost, not success.** Every task of the Phase 2 and adoption rounds passed in both arms. The
    existing harder set (`xm*`, `xg*`, `xu*`) asks only for callers and writers; it has no refactoring task.
- 2026-12-14 — **Rounds.** My answers:
  - Scope: the three fronts together.
  - Extract: the agent passes the text of the code to extract, and the text may be an expression or whole statements,
    in C# and VB. Whitespace differences are ignored; an ambiguous text is refused with the line of each occurrence,
    and `startLine` picks one.
  - The fronts where adoption is 1/3 (`change_signature`, SDK-style conversion): any change is allowed, descriptions,
    instructions, playbook or the tool itself, as long as the transcripts show why and the change is logged here.
  - A new harder set of 10 refactoring tasks on the real corpora (DNN Platform, Umbraco, eShop), graded by build and
    tests.
  - Exit: on the new set, Farol's success at least 10 points higher or its tokens at least 20% lower than grep + build,
    and each refactoring tool chosen in at least 2 of 3 runs of the tasks made for it.
  - The six tasks of the 2026-11-30 round run again, Farol arm only, as the adoption regression.
  - Model: Claude Haiku 5.5, as the rounds since 2026-11-25.
  - Release: 0.5.0 at the end.
- 2026-12-14 — **Approved.** I approved the spec as written, the *filled* items included, and asked to go on with
  slice 0 and the rest ("aprovado, pode seguir com o slice 0 e seguir as demais").
- 2026-12-14 — **Slice 0, why the agent edited by hand (AC-109).** I read the six Farol runs of `lm03` and `lg03` in
  the 2026-11-30 round (`artifacts/evals/adoption-haiku`, kept locally).
  - **Discovery (4 of 6 runs).** Claude Code defers MCP tools: the agent sees their names and loads a schema through
    its tool search. In `lm03` runs 1 and 2 and `lg03` runs 1 and 3 it began with grep or the shell, found the work
    small enough (8 call sites; one project file) and never loaded the refactoring tool. In `lg03` it rebuilt a
    baseline of compile items, references and defines by hand, because the prompt asks not to change what the project
    compiles. The server instructions name `dotnet_convert_project` but do not say that it compares the project before
    and after, which is the check the agent made by hand.
  - **`lg03` run 2 loaded the tool and rejected its preview.** The preview's `notes` were empty, and the agent named
    three removals it could not account for: `ProjectGuid` (harmless in SDK-style, but nothing said so); `DebugType`
    (`full` and `pdbonly` become the SDK's `portable`, a real change of the PDB format); and the explicit framework
    references, which the SDK adds itself along with ones the classic project never had (`System.Data`, `System.Xml`
    and others), so the reference set grows. It then wrote the project by hand.
  - **`lm03` run 3 used the tool**, then fixed the Visual Basic call by hand, because the preview noted that new
    arguments in VB files are written as given and should be checked. The value was `true`, which is valid Visual
    Basic; the note is shown whenever a VB file calls the method, whatever the value.
  - **Changes this justifies, for slice 2:**
    1. `dotnet_convert_project` keeps the PDB format: a classic `DebugType` of `full` or `pdbonly` stays in the SDK-style
       project.
    2. When the classic project references fewer framework assemblies than the SDK adds itself, the converted project
       turns the implicit references off and keeps its own, so the reference set stays equal.
    3. The preview's `notes` say what each removed property or item was and why the build does not change, and that
       `apply=true` compares compile items, references, packages and errors with before.
    4. The server instructions say that `dotnet_convert_project` compares the project before and after, and that the
       refactoring tools are worth calling for a handful of uses too. This changes the server instructions, so AC-36
       asks a person for V1–V6 at the release (AC-114).
    5. `dotnet_change_signature` notes a Visual Basic call only when the new value does not parse as the same Visual
       Basic expression.
  - **Extract.** `ExtractMethodRefactoring` runs Roslyn's extract method refactoring on a span. That provider accepts
    an expression span as well as statements, as in Visual Studio, so slice 1 resolves `text` to a span and keeps the
    rest of the path.
- 2026-12-14 — **Slice 1, extract by text.** `TextSelection` turns `text` into a pattern: a run of whitespace in the
  text matches one or more whitespace characters in the file between two word characters, and zero or more next to
  punctuation, where whitespace may also be missing in the text (`a+b` finds `a + b`). In Visual Basic, a line
  continuation counts as whitespace. Everything else must be equal. Before Roslyn sees the span, the tool refuses one
  in a comment, inside a string literal, or that starts or ends inside an expression or a statement, naming it. The
  rest of the path is unchanged. On `md07`'s fixture, the expression gives `private decimal
  DiscountFor(decimal weekendDiscount)`, and both of `md07`'s pattern checks pass. In VB, Roslyn orders the new
  method's parameters itself (`WithShipping(shipping, totals)`). Finding a text in a 5,000-line file stays well under
  50 ms. The surface snapshot shows `text` as a new optional parameter and `startLine` and `endLine` as optional, a
  compatible change. The README, the `refactor` skill and wiki page 07 describe the text form.
- 2026-12-14 — **Slice 2, the five changes of slice 0.**
  1. `dotnet_convert_project` keeps a classic `DebugType` of `full` or `pdbonly`.
  2. The classic build references the project's own framework assemblies plus mscorlib and System.Core, which its
     targets add by themselves. When the SDK would add others, the converted project sets
     `DisableImplicitFrameworkReferences` and keeps its own references, naming System.Core if the classic project did
     not. On the legacy fixture, the reload after applying lists no reference lost and none added. Before this change,
     the comparison said "same references" even while the SDK added assemblies, because only lost references count
     as a difference.
  3. The preview's notes name the implicit references turned off or the ones left to the SDK, every property removed
     and why (the project's GUID included), and what `apply=true` compares.
  4. The server instructions say that the refactoring tools are worth calling even for a handful of uses, that
     `dotnet_extract_method` takes the code as text, and that `dotnet_convert_project` compares the project before
     and after, so no baseline by hand is needed.
  5. `dotnet_change_signature` notes a call from the other language only when a new value may read differently there.
     These pass without a note: `true` and `false`, numbers without a suffix, strings without escapes, and dotted
     names that are not keywords (Visual Basic takes keywords as names after a dot). `lm03`'s `true` no longer gets a
     note, and `0m` still does.
- 2026-12-15 — **Slice 3, the candidates.** I wrote 17, made by applying each tool in a scratch checkout of the
  corpus and keeping its diff as the reference:
  - six on DNN Platform (`rd01`–`rd06`);
  - six on Umbraco (`ru01`–`ru06`);
  - five on eShop (`re01`–`re05`).

  By tool, that is five renames, four signature changes, four type moves and four extractions. `validate` proves all
  17. Writing them turned up three defects of Farol, which I fixed with a test each, because an agent using the tool
  would hit them, and two problems of the eval setup:
  1. `dotnet_move_type`, when it changed the namespace of a file that writes its usings inside the namespace block
     (DNN's style), copied them all above the file's header, the new namespace's own using included.
  2. `dotnet_extract_method`, on code from a property followed by more properties, left the new method among them,
     where Roslyn puts it. StyleCop's SA1201 forbids that, and DNN builds its warnings as errors. In C#, the method now
     goes after the type's last method.
  3. `dotnet_change_signature` wrote a new parameter of type `string?` as `string`, so every call passing `null`
     warned.
  4. eShop's restore failed: SDK 10.0.401 finds no MAUI workloads of its band. The eval runs now remove the two MAUI
     apps and their test project from the solution before restoring, in both arms.
  5. Umbraco's unit tests did not build: two of its projects run npm, which the eval machine lacks. The runs now set
     `UmbracoBuild` for the test command and write the package schema that npm would generate, a git-ignored file.

  Two smaller ones stay as they are, since they neither break a build nor read wrong:
  - a type moved to a new file keeps every using of its old file;
  - a file whose using of the moved type turns into a qualified name gets a blank line after its byte order mark.

- **2026-12-15, slice 3: calibration and selection.** I ran the 17 candidates twice each in the grep + build arm on
  Haiku 5.5 (Claude Code 2.1.336, 34 runs, about $0.5 at list price). Two tasks first failed on a check of mine, not
  on the agent: `rd06` and `ru04` asked for the extracted call in one exact form, and the agent wrote it in another
  that builds and passes the tests. I widened both checks to any call of the new method, validated them again, kept
  the four wrongly graded runs aside and ran the two tasks again. After that, the arm failed one run of 34: `rd04`,
  where the agent restored the website project with `dotnet restore` and Visual Studio's MSBuild then refused it.

  `evals/select-refactoring.ps1` chose, by its rule (two per tool, failures first, then the costliest):
  `rd02`, `rd03`, `rd04`, `rd05`, `ru01`, `ru02`, `ru03`, `ru04`, `ru05`, `ru06`. That is three renames, three
  signature changes, two type moves and two extractions; no eShop task, since all five are the cheapest. With one
  failure in 20 runs, the baseline leaves little room for the success clause of the exit bar, so the round will
  most likely be decided by tokens.

- **2026-12-18, slice 4: the rounds.** The results are in `evals/results/2026-12-18-refactoring-set-haiku.md`.
  - AC-111 passes. On the new set, the Farol arm passed 30 runs of 30 and the baseline 28 of 30. That is +7 points,
    not enough on success alone, but the Farol arm spent 40% fewer tokens per task.
  - AC-112 fails on four tasks of ten:
    - `dotnet_extract_method` is chosen in no run of `rd05` or `ru04`;
    - `dotnet_change_signature` is chosen in no run of `ru02` or `ru05`.

    Rename, move, and the signature change of `rd03` are chosen in every run.
  - AC-113 fails on `md07`: extract is chosen in no run, and one run lost the call to the new method. The other five
    tasks reach 2 of 3 or more. `lg03` went from 1 of 3 to 2 of 3, and `lm03` from 1 of 3 to 3 of 3.

  The misses have one cause. When a change stays in one file, or its callers fit in one grep, the agent reads,
  edits and builds, and never opens the tool's description, although the instructions name the tool. On the
  rounds' account usage: the limit stopped them three times. The harness redid those runs, and it now counts a Farol
  server that is still starting when the session begins.

  I decided to release 0.5.0 with AC-112 and AC-113 recorded as not met, rather than try a stronger nudge first.
  The release still carries extract by text, the three refactoring fixes and the new eval set. The tokens gain holds.
  Adoption on small edits becomes a candidate for a later spec.

- **2026-12-21, after the release: the two small defects of `dotnet_move_type`.** I fixed the two that slice 3 left as
  they were. A file that receives the type keeps only the imports the compiler reports as used there, in every target
  framework, and a file left without imports starts as it did before.

- **2026-12-21, why extract and change signature are not chosen.** The agent never loads the two tools in the missed
  runs; it greps, reads and edits. Loading every tool upfront helped little (2 of 5 on `md07`, 1 of 6 on `ru02`).
  Rewording the prompt fixed `md07` (5 of 5) but not Umbraco (2 of 9). Numbers and limits are in the follow-up of
  `evals/results/2026-12-18-refactoring-set-haiku.md`. A hook at the moment of the edit was still untested.

- **2026-12-22, the hook, tested and not shipped.** A prototype that refuses the first hand edit and names the tool
  took the choice from 0 of 15 runs to 12 of 17 on the five missed tasks, but every one of them cost more tokens (14%
  to 63%) and none showed a better outcome. For edits this small, by hand is cheaper, so I no longer take adoption
  there as a goal. Numbers are in the second follow-up of the same results file.

- **2026-12-22, `<param>` lines in `dotnet_change_signature`.** The hook rounds showed agents adding the new
  parameter's documentation by hand after the tool. A new parameter now takes an optional `doc`, and the param lines
  follow a removal and a reordering too. Farol does not make the text up: without a `doc` it says one is missing.

- **2026-12-22, changes with dozens of callers.** Two new tasks, 47 and 93 callers, 4 runs per arm. Where the calls
  differ, 3 of 4 runs chose `dotnet_change_signature`, and each spent fewer tokens than every baseline run. Where they
  are uniform, no run chose it and a script did the job. So agents skip the tool where a script is enough, and I leave
  its adoption as it is. `dotnet_build` made the larger difference: 7 of 8 Farol runs built every affected project,
  against 2 of 8. Agents sent `doc` as a whole `<param>` element, so the tool accepts that too. A pilot also showed the
  harness failing correct changes; its checks now run in a fresh workspace. Numbers, limits and the correction of one
  published figure are in `evals/results/2026-12-22-many-callers-haiku.md`.

## Problem

Farol has had compiler-backed refactorings since 0.2.0: rename, change signature, move type, extract method and project
conversion. An agent that edits by hand instead misses callers in other projects, in VB and in markup, and spends tokens
re-reading files. The 2026-11-30 round showed that naming the tools where the agent looks makes it choose most of them.
Three gaps remain:

- `dotnet_extract_method` asks for a line range of whole statements. Agents are asked to extract expressions and
  name code by its text, so the tool is never chosen.
- `dotnet_change_signature` and the SDK-style conversion are chosen in 1 of 3 runs, and nobody knows why yet.
- The eval tasks are within reach of grep + build, so they show tokens, not whether Farol makes a refactoring succeed
  where hand edits fail.

## Scope

### In

- `dotnet_extract_method` takes the code to extract by its text, as an alternative to the line range, and extracts an
  expression as well as whole statements, in C# and VB.
- An investigation of the runs that did not choose `dotnet_change_signature` or `dotnet_convert_project` (SDK-style),
  and the changes it justifies, to descriptions, instructions, the playbook or the tools.
- A harder eval set of 10 refactoring tasks on DNN Platform, Umbraco and eShop, both arms, 3 runs each.
- The six tasks of the 2026-11-30 round again, Farol arm, 3 runs each.
- Release 0.5.0.

### Out

- New refactorings (inline method, extract interface, and so on).
- Choosing which values become the extracted method's parameters: Roslyn decides, as in Visual Studio. *filled*
- Sonnet rounds.
- Changes to the other tools' parameters, unless the investigation of front 2 justifies them.

## Domain Model

- **Selection.** What `dotnet_extract_method` extracts: a span of one source file. It is given either as a line range
  (`startLine`, `endLine`, as today) or as `text`.
- **Text match.** The file is searched for `text` with every run of whitespace (spaces, tabs, line breaks) in `text`
  matching any run of whitespace in the file, and leading and trailing whitespace of `text` ignored. Everything else,
  comments included, must be equal. *filled: comments are not skipped.*
- **Occurrence.** Each place the text matches. With one, it is the selection. With several, `startLine` picks the one
  that starts on that line; without it the call is refused.
- **Extractable selection.** A whole expression, or whole consecutive statements of one block, as Roslyn's extract
  method accepts them. Anything else is refused.

## API Contract

`dotnet_extract_method` (a compatible change: every call valid today stays valid and does the same):

| Parameter | Today | 0.5.0 |
|---|---|---|
| `path` | required | required |
| `text` | — | optional: the exact code to extract, an expression or whole statements, as the file writes it; whitespace may differ |
| `startLine` | required | required without `text`; with `text`, picks the occurrence that starts on this line |
| `endLine` | required | required without `text`; refused with `text` |
| `name`, `apply`, `workspace`, `maxTokens` | as today | as today |

- The description says that `text` is the usual way and that an expression can be extracted. *filled*
- Errors use the existing `invalid_argument` code, with no new code, and the message says which case it is: `text`
  and `endLine` together, or neither `text` nor a line range; a text that matches nothing, naming the closest line
  when one exists *filled*; a text that occurs more than once, with the line of every occurrence; a selection that is
  not extractable, saying whether it starts or ends inside an expression or a statement.
- The answer is the existing `ChangeOutput`: a unified diff, and with `apply=true` the written file and a fresh check.

Changes to other tools come from front 2 and are logged here before they are made.

## Authorization

Unchanged. `apply=true` writes and is refused under `--read-only`; without it no file changes. Paths stay inside the
root and the trusted paths.

## Edge Cases & Failure Modes

- **Text in a comment or a string.** A match inside a comment or a string literal is not extractable and is refused,
  not skipped. *filled*
- **Several occurrences.** Refused with every line; `startLine` picks one. An occurrence that spans lines is picked by
  its first line.
- **Expression with side effects or `ref`/`out` flow.** Whatever Roslyn does; when Roslyn reports that the extraction
  changes meaning or fails, the call is refused with Roslyn's reason.
- **Partial expression** (`a + b` out of `a + b + c`, which parses as `(a + b) + c`, is whole; `b + c` is not). Refused
  as not extractable, naming the expression it is part of. *filled*
- **File changed since the diff was shown.** Refused, as today.
- **VB.** The same rules; VB's line continuations are whitespace.
- **Eval tasks.** A task whose grep + build runs never fail can still enter the set if fewer than 10 candidates fail
  (see Integrations).

## Non-Functional Requirements

- Finding the text adds at most 50 ms at p95 to an extract on a file of up to 5,000 lines. *filled; measured in a unit
  test, not in the benchmark corpora.*
- The tool descriptions stay within the token budget the `mcp-surface.json` snapshot reports today plus 10%. *filled*

## Integrations

- **Evals.** The new set follows the rules of the existing harder set (evals README, "The harder set"), adapted to
  refactorings. *filled:*
  - Candidates: at least 16 refactoring tasks on DNN Platform, Umbraco and eShop, about four per tool (rename, change
    signature, move type, extract method), each with a `reference.patch` that `validate` proves, and checks of build,
    tests, and patterns of the result.
  - Calibration: 2 grep + build runs per candidate on Haiku 5.5, not counted.
  - Selection: every candidate that grep + build failed at least once, in task-id order, up to 10 and at least two per
    tool. If fewer than 10 fail, the set is filled with the candidates whose calibration runs cost the most tokens, and
    the results say so.
  - Measurement: 3 fresh runs per arm on Haiku 5.5.
- **Claude Code.** The evals run the version in hand on the day; the results name it.
- **Plugin.** The playbook's refactoring guidance changes if front 2 says so.

## Acceptance Criteria

### Extract by text

- **AC-101** — Given `text` that matches one expression in a C# file, then the diff replaces it with a call to the new
  method, which returns its value; with `apply=true` the file is written and the check is clean.
- **AC-102** — Given `text` that matches whole statements, then the result is the same as for their line range today.
- **AC-103** — Given `text` whose whitespace differs from the file's (indentation, line breaks), then it matches.
- **AC-104** — Given `text` that occurs twice, then the call is refused with both lines; with `startLine` set to one
  of them, that occurrence is extracted.
- **AC-105** — Given `text` that matches nothing, or a selection that is not a whole expression or whole statements,
  or text inside a comment or a string, then the call is refused with a reason that says which.
- **AC-106** — Given a VB file, then AC-101 – AC-105 hold.
- **AC-107** — Given a call with `startLine` and `endLine` and no `text`, then the answer is what 0.4.0 gives.
- **AC-108** — Given `md07`'s fixture and its prompt's expression, then the tool's diff matches `md07`'s reference.

### Front 2

- **AC-109** — Given the transcripts of the 2026-11-30 runs of `lm03` and `lg03` that did not choose the tool, then
  the process log records why each one edited by hand, and every change made for front 2 cites that finding.

### Evals

- **AC-110** — Given the new set, then it has 10 tasks, at least two per tool, each validated, and the selection
  follows the rules in Integrations.
- **AC-111** — Given the new set, 3 runs per arm on Haiku 5.5, then Farol's success rate is at least 10 points higher
  or its tokens per task at least 20% lower than grep + build.
- **AC-112** — Given the new set, then each refactoring tool is chosen in at least 2 of 3 Farol runs of each task made
  for it. *filled: per task, not pooled per tool.*
- **AC-113** — Given the six tasks of the 2026-11-30 round, Farol arm, 3 runs each, then each task's tool is chosen
  in at least 2 of 3 runs, and every run passes.

### Release

- **AC-114** — Given 0.5.0, then the version, CHANGELOG, READMEs, wiki and `server.json` say 0.5.0, the
  `mcp-surface.json` snapshot shows the new parameter, the benchmarks still meet every earlier target, and the smoke
  tests pass. If the server instructions or prompts changed, AC-36 asks a person for V1–V6.

## Deferred Decisions

| Decision | Fallback chosen now | Revisit when |
|---|---|---|
| Choosing the extracted method's parameters | Roslyn decides | A task or a user needs a value kept out of the parameters |
| Text selection for the other tools that take lines | Only `dotnet_extract_method` | Front 2 or a later round shows agents miss them for the same reason |
| Sonnet rounds | Haiku 5.5 only | Haiku's adoption differs from what users report |
| Adoption of extract and change signature on small edits (AC-112, AC-113 not met) | Released as measured in 0.5.0 | A task with many callers shows that the tool saves tokens and agents still skip it. The hook was tested on 2026-12-22 and not shipped: it raises the choice and the cost. Measured with many callers on the same day: where the tool saved tokens, agents chose it in 3 of 4 runs |

## Open Questions

None.
