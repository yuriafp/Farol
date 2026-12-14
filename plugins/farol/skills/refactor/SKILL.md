---
name: refactor
description: >
  Refactoring C# and VB with Farol's compiler-backed tools: rename, change a signature, move a type, extract a method,
  each previewed as a diff and checked after it is written, markup included.
---

# Refactoring with Farol

Prefer these tools to editing every use by hand. Each one previews a unified diff and changes no file; call it again
with the same arguments and `apply=true` to write it. The write is refused with `conflict` when a file changed since
the preview, and its answer ends with a fresh `dotnet_check`.

- `dotnet_rename`: a type, member, parameter or local in every C# and VB file and in WebForms and XAML markup; a type's
  file (and its markup and project items) follows its name. A name that clashes or would rebind is refused.
- `dotnet_change_signature`: reorder, remove and add parameters, updating every call in C# and VB.
- `dotnet_move_type`: a type to its own file, another namespace or both, with the `using`/`Imports` its users need.
- `dotnet_extract_method`: an expression or whole statements into a new method; pass the code as `text`, copied from the file.
- `dotnet_code_actions`: the compiler's own fixes and refactorings at a line: listed, then one previewed as a diff, then
  written with `apply=true`.

Before removing code, `dotnet_find_references` and `dotnet_call_hierarchy` show every use, markup included. After a
series of changes, `dotnet_test` with `affectedBy='changes'` runs only the tests that reach them.

Under `--read-only`, every tool still previews, and nothing is written.
