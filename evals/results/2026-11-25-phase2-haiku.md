# Eval results, 2026-11-25: Claude Haiku 5.5, Phase 2 round

The eval round of [spec 002](../../docs/specs/002-phase-2.md)'s exit criteria: the Phase 2 tools (the refactorings,
project conversion, analyzers in `dotnet_check`) against grep + build. Spec 002 asks for the round, not for a margin;
the spec 001 criterion in the table is reported for comparison. Model `claude-haiku-5-5`, Claude Code 2.1.312, Farol
built from commit `d6e41c7`. 7 tasks × 2 arms × 3 runs: 42 runs, all valid, $0.40 as Claude Code reported it.

The tasks: three where a Phase 2 tool fits and grep + build alone had passed before (`lm03` a new parameter through
every caller, `lg03` an SDK-style project, `lg04` packages.config to PackageReference), the rename `md04`, and three new
ones on the modern fixture (`md06` a type moved to its own file and namespace, `md07` an extracted method, `md08` a null
guard with a test under the projects' analyzer rules).

## Result

| | Farol | grep + build | Difference | Spec 001's criterion |
|---|---:|---:|---:|---|
| Success rate | 100% (21/21) | 100% (21/21) | +0 pts | at least +10 pts: not met |
| Tokens per task | 254k | 317k | −20% | at most −20%: not met (−19.9%) |
| Turns per task | 14.8 | 14.7 | | |
| Minutes per task | 0.7 | 0.9 | | |

| Task | Repository | Farol | Baseline | Farol tokens | Baseline tokens | Farol runs using its tools |
|---|---|---:|---:|---:|---:|---:|
| lg03-sdk-style-core | legacy | 3/3 | 3/3 | 465k | 762k | 0/3 |
| lg04-packagereference-tests | legacy | 3/3 | 3/3 | 472k | 707k | 3/3 |
| lm03-add-parameter | legacy | 3/3 | 3/3 | 262k | 257k | 3/3 |
| md04-rename-total | modern | 3/3 | 3/3 | 133k | 125k | 3/3 |
| md06-move-system-clock | modern | 3/3 | 3/3 | 173k | 113k | 0/3 |
| md07-extract-discount | modern | 3/3 | 3/3 | 102k | 97k | 0/3 |
| md08-null-prices-guard | modern | 3/3 | 3/3 | 169k | 154k | 0/3 |

## Reading

- Every run of both arms passed: on the fixtures, these tasks are within reach of grep + build for this model, so the
  round shows cost, not success. The two migrations are where Farol saves the most (−39% and −33% tokens).
- The agent did not call the refactoring tools: in `md06` and `md07`, the tasks they were made for, it moved and
  extracted the code by hand, and it reached for Farol only for references, checks and the package conversion. The
  tools' descriptions and the plugin's playbook are the place to make them the first choice; that is a candidate for
  the next phase, measured with a harder set like spec 001's.
- In `lg03` the Farol arm made no Farol calls either: the agent rewrote the project file by hand and built it.
