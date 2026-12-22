using Farol.Core;
using Farol.Engine.Navigation;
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

    /// <summary>A symbol that only a generator's output declares has no file to change: its generator writes it again.</summary>
    public static void RefuseIfDeclaredByGenerator(Solution solution, ISymbol symbol)
    {
        var declarations = symbol.DeclaringSyntaxReferences;
        if (declarations.Length > 0 && declarations.All(d => solution.GetDocument(d.SyntaxTree) is SourceGeneratedDocument))
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                $"{SymbolFormatter.Display(symbol)} is declared only in code a source generator writes ({Path.GetFileName(declarations[0].SyntaxTree.FilePath)}), so there is no file to change.",
                "Change the code or the settings the generator reads.");
        }
    }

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
