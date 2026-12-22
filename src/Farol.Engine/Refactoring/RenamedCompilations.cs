using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Farol.Engine.Refactoring;

/// <summary>
/// The compilations a rename's references are bound against: the ones the workspace already has, with the renamed files
/// and the renamed references put in their place. The workspace would build them again, source generators included, for
/// every project that sees the renamed one, and a use in generated code is not checked here anyway.
/// </summary>
internal sealed class RenamedCompilations(Solution before, Solution after)
{
    private readonly HashSet<ProjectId> _changed = [.. after.GetChanges(before).GetProjectChanges().Select(p => p.ProjectId)];
    private readonly ConcurrentDictionary<ProjectId, Lazy<Task<Compilation?>>> _compilations = new();
    private readonly ConcurrentDictionary<ProjectId, bool> _affected = new();

    public async Task<SemanticModel?> ModelAsync(Document renamed, CancellationToken cancellationToken) =>
        await GetAsync(renamed.Project.Id).WaitAsync(cancellationToken) is { } compilation && await renamed.GetSyntaxTreeAsync(cancellationToken) is { } tree && compilation.ContainsSyntaxTree(tree)
            ? compilation.GetSemanticModel(tree)
            : await renamed.GetSemanticModelAsync(cancellationToken);

    private bool Affected(ProjectId id) =>
        _affected.GetOrAdd(id, key => _changed.Contains(key) || before.GetProject(key)!.ProjectReferences.Any(r => before.GetProject(r.ProjectId) is not null && Affected(r.ProjectId)));

    private Task<Compilation?> GetAsync(ProjectId id) =>
        _compilations.GetOrAdd(id, key => new Lazy<Task<Compilation?>>(() => Task.Run(() => ComputeAsync(key)))).Value;

    private async Task<Compilation?> ComputeAsync(ProjectId id)
    {
        var project = before.GetProject(id)!;
        var compilation = await project.GetCompilationAsync();
        if (compilation is null || !Affected(id))
        {
            return compilation;
        }

        // A reference to a project in another language is a metadata image the workspace emits: rebuild that one its way.
        if (project.ProjectReferences.Any(r => before.GetProject(r.ProjectId) is { } referenced && referenced.Language != project.Language && Affected(r.ProjectId)))
        {
            return await after.GetProject(id)!.GetCompilationAsync();
        }

        foreach (var document in after.GetProject(id)!.Documents)
        {
            if (before.GetDocument(document.Id) is { } old && await old.GetSyntaxTreeAsync() is { } oldTree && await document.GetSyntaxTreeAsync() is { } newTree && oldTree != newTree)
            {
                compilation = compilation.ReplaceSyntaxTree(oldTree, newTree);
            }
        }

        foreach (var reference in compilation.References.OfType<CompilationReference>().ToList())
        {
            if (before.GetProject(reference.Compilation.Assembly)?.Id is { } referenced && Affected(referenced) && await GetAsync(referenced) is { } replacement)
            {
                compilation = compilation.ReplaceReference(reference, replacement.ToMetadataReference(reference.Properties.Aliases, reference.Properties.EmbedInteropTypes));
            }
        }

        return compilation;
    }
}
