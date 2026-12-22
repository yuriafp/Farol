using Microsoft.CodeAnalysis;

namespace Farol.Engine.Refactoring;

/// <summary>
/// Uses of a refactored symbol in the output of source generators. There is no file to edit: the generator writes them
/// again from the changed code, so a refactoring leaves them, and says how many.
/// </summary>
internal sealed class GeneratedUses
{
    private readonly HashSet<(DocumentId, int)> _uses = [];
    private readonly SortedSet<string> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a use is in generated output, which is then counted.</summary>
    public bool Take(Document document, int position)
    {
        if (document is not SourceGeneratedDocument generated)
        {
            return false;
        }

        if (_uses.Add((document.Id, position)))
        {
            _files.Add(generated.HintName);
        }

        return true;
    }

    public void AddNoteTo(ICollection<string> notes)
    {
        if (_uses.Count > 0)
        {
            var more = _files.Count > 3 ? $" and {_files.Count - 3} more" : string.Empty;
            notes.Add($"{_uses.Count} use(s) in code a source generator writes ({string.Join(", ", _files.Take(3))}{more}) are left to it: the check after applying shows whether what it writes then still compiles");
        }
    }
}
