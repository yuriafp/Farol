# Phase 5 plan: refactoring tools the agent chooses

From [spec 005](../specs/005-refactoring-adoption.md), approved on 2026-12-14. Each slice ends with its tests green on
CI, and decisions made along the way are logged in the spec.

| # | Slice | Acceptance criteria | Status |
|---|---|---|---|
| 0 | Why the agent edited by hand: the transcripts of the 2026-11-30 runs of `lm03` and `lg03`, the changes they justify, and how extract method reaches Roslyn | AC-109 (findings) | done (2026-12-14: discovery in 4 of 6 runs; the convert preview's unexplained removals; a needless Visual Basic note; five changes logged in the spec) |
| 1 | Extract by text: `text` resolved to one span with flexible whitespace, occurrences picked by `startLine`, expressions as well as statements, C# and VB, refusals with their reason | AC-101 – AC-108 | done (2026-12-14: `TextSelection` with flexible whitespace and VB continuations; refusals for comments, strings and partial expressions or statements; expressions through Roslyn's own provider; 9 unit and 4 MCP tests) |
| 2 | Front 2: the five changes of slice 0 (PDB format, reference set, preview notes, server instructions, the Visual Basic note) | AC-109 | done (2026-12-14: PDB format and the same reference set after a conversion, preview notes, server instructions, the Visual Basic note only when a value may read differently; tests in `ProjectConverterTests`, `ConversionToolsTests`, `ChangeSignatureValueTests` and `RefactoringToolsTests`) |
| 3 | The harder refactoring set: at least 16 candidates on DNN Platform, Umbraco and eShop, validated, calibrated with 2 grep + build runs each, 10 selected | AC-110 | done 2026-12-15 |
| 4 | Eval rounds on Haiku 5.5: the new set, both arms, 3 runs; the six tasks of 2026-11-30, Farol arm, 3 runs | AC-111 – AC-113 | done 2026-12-18: AC-111 met on tokens (−40%); AC-112 and AC-113 not met on extract and on two small signature changes, released as measured by my decision |
| 5 | Release 0.5.0: version, CHANGELOG, READMEs, wiki, `server.json`, surface snapshot, benchmarks, smoke tests, V1–V6 by a person | AC-114 | released 2026-12-21: nuget.org, tag `v0.5.0` at `8ea00c0`, GitHub release, MCP Registry and wiki; benchmarks and the scripted V1–V6 pass. Still open: V1–V6 by a person in Visual Studio, and the Claude Code checks (C1–C9) on the package |
