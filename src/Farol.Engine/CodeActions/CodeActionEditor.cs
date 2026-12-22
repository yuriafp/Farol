using System.Text;
using System.Text.RegularExpressions;
using Farol.Core;
using Farol.Core.Files;
using Farol.Core.Paths;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.Text;

namespace Farol.Engine.CodeActions;

/// <summary>
/// One file an action creates, changes or deletes; a null text means the file does not exist on that side.
/// <see cref="ProjectFileUpdated"/> says the same change set edits the project file to match, so a classic project may
/// gain or lose it (a rename that moves a file).
/// </summary>
public sealed record FileEdit(string FilePath, string? OldText, string? NewText, Encoding Encoding, string Project, bool InSdkStyleProject, bool ProjectFileUpdated = false)
{
    /// <summary>The texts to show in a diff instead of the real ones, when the file holds values that must not be shown.</summary>
    public (string? Old, string? New)? Shown { get; init; }
}

/// <summary>What an action would do: source file edits, plus the changes Farol does not apply (references, projects).</summary>
public sealed record CodeActionChanges(IReadOnlyList<FileEdit> Files, IReadOnlyList<string> NotApplied)
{
    /// <summary>Files the change was computed from but does not write: an apply is refused when one changed since the preview.</summary>
    public IReadOnlyList<string> Inputs { get; init; } = [];
}

/// <summary>Turns a code action into file edits (for a diff) and writes them safely (for apply).</summary>
public static partial class CodeActionEditor
{
    public static async Task<CodeActionChanges> ComputeAsync(WorkspaceSnapshot snapshot, CodeAction action, Document trigger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(trigger);

        var operations = await action.GetOperationsAsync(cancellationToken);
        if (operations.OfType<ApplyChangesOperation>().FirstOrDefault() is not { } apply)
        {
            return new CodeActionChanges([], ["it changes no files (it needs an interactive editor)"]);
        }

        var encoding = (await trigger.GetTextAsync(cancellationToken)).Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return await ComputeAsync(snapshot, apply.ChangedSolution, encoding, cancellationToken);
    }

    /// <summary>The file edits between the snapshot's solution and a changed one; <paramref name="encoding"/> is for new files.</summary>
    public static async Task<CodeActionChanges> ComputeAsync(WorkspaceSnapshot snapshot, Solution changed, Encoding encoding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(changed);

        var original = snapshot.Solution;
        var files = new Dictionary<string, FileEdit>(StringComparer.OrdinalIgnoreCase);
        var notApplied = new List<string>();
        var changes = changed.GetChanges(original);
        notApplied.AddRange(changes.GetAddedProjects().Select(p => $"adds project {p.Name}"));
        notApplied.AddRange(changes.GetRemovedProjects().Select(p => $"removes project {p.Name}"));
        foreach (var project in changes.GetProjectChanges())
        {
            var entry = snapshot.Projects.Get(project.ProjectId);
            var name = entry?.Name ?? project.NewProject.Name;
            var sdkStyle = entry?.IsSdkStyle ?? true;
            foreach (var id in project.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            {
                var before = original.GetDocument(id)!;
                if (before.FilePath is { } path && !files.ContainsKey(path))
                {
                    var oldText = await before.GetTextAsync(cancellationToken);
                    var newText = await KeepLineBreaksAsync(before, changed.GetDocument(id)!, oldText, cancellationToken);
                    files[path] = new FileEdit(path, oldText.ToString(), newText, oldText.Encoding ?? encoding, name, sdkStyle);
                }
            }

            foreach (var id in project.GetAddedDocuments())
            {
                var document = changed.GetDocument(id)!;
                var path = document.FilePath
                    ?? (Path.GetDirectoryName(project.NewProject.FilePath) is { } directory ? Path.Combine([directory, .. document.Folders, document.Name]) : null);
                if (path is not null && !files.ContainsKey(path))
                {
                    files[path] = new FileEdit(path, null, (await document.GetTextAsync(cancellationToken)).ToString(), encoding, name, sdkStyle);
                }
            }

            foreach (var id in project.GetRemovedDocuments())
            {
                var document = original.GetDocument(id)!;
                if (document.FilePath is { } path && !files.ContainsKey(path))
                {
                    files[path] = new FileEdit(path, (await document.GetTextAsync(cancellationToken)).ToString(), null, encoding, name, sdkStyle);
                }
            }

            if (project.GetAddedProjectReferences().Any() || project.GetRemovedProjectReferences().Any()
                || project.GetAddedMetadataReferences().Any() || project.GetRemovedMetadataReferences().Any())
            {
                notApplied.Add($"changes the references of {name}");
            }

            if (project.GetAddedAdditionalDocuments().Any() || project.GetChangedAdditionalDocuments().Any() || project.GetRemovedAdditionalDocuments().Any()
                || project.GetAddedAnalyzerConfigDocuments().Any() || project.GetChangedAnalyzerConfigDocuments().Any() || project.GetRemovedAnalyzerConfigDocuments().Any())
            {
                notApplied.Add($"changes non-source files of {name}");
            }
        }

        return new CodeActionChanges([.. files.Values.OrderBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)], [.. notApplied.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// Writes the edits after vetting all of them: inside the trusted directories, unchanged on disk since the
    /// snapshot, and not adding or removing files in classic projects (their project file lists every source file).
    /// Returns the paths written.
    /// </summary>
    public static Task<IReadOnlyList<string>> ApplyAsync(IReadOnlyList<FileEdit> files, PathSandbox paths, CancellationToken cancellationToken) =>
        ApplyAsync(files, paths, "dotnet_code_actions", cancellationToken);

    /// <summary>As <see cref="ApplyAsync(IReadOnlyList{FileEdit}, PathSandbox, CancellationToken)"/>; <paramref name="tool"/> is the one a conflict says to call again.</summary>
    public static async Task<IReadOnlyList<string>> ApplyAsync(IReadOnlyList<FileEdit> files, PathSandbox paths, string tool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(paths);

        foreach (var file in files)
        {
            var display = DisplayPath.From(paths.Root, file.FilePath);
            paths.Demand(file.FilePath, $"File '{display}'");
            if ((file.OldText is null || file.NewText is null) && !file.InSdkStyleProject && !file.ProjectFileUpdated)
            {
                throw new FarolException(
                    ErrorCodes.InvalidArgument,
                    $"The action {(file.OldText is null ? "adds" : "removes")} '{display}' in {file.Project}, a classic project whose project file lists every source file.",
                    "Apply it by hand: take the diff, then add or remove the matching <Compile Include=\"...\" /> item in the project file.");
            }

            var onDisk = File.Exists(file.FilePath) ? await File.ReadAllTextAsync(file.FilePath, file.Encoding, cancellationToken) : null;
            if (!string.Equals(onDisk, file.OldText, StringComparison.Ordinal))
            {
                throw new FarolException(
                    ErrorCodes.Conflict,
                    file.OldText is null ? $"'{display}' already exists." : $"'{display}' changed on disk while the action was computed.",
                    $"Call {tool} again: it computes the change on the current content.");
            }
        }

        var written = new List<FileEdit>();
        foreach (var file in files)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.NewText is null)
                {
                    File.Delete(file.FilePath);
                }
                else
                {
                    await AtomicFile.WriteAllTextAsync(file.FilePath, file.NewText, file.Encoding, cancellationToken);
                }

                written.Add(file);
            }
            catch (OperationCanceledException)
            {
                // Half an edit across files may not even compile: put back what was written, then stop.
                await RestoreAsync(written);
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var notRestored = await RestoreAsync(written);
                var restored = written.Count == 0
                    ? string.Empty
                    : notRestored.Count == 0
                        ? " The files already written were put back as they were."
                        : $" These files already written could not be put back: {string.Join(", ", notRestored.Select(p => DisplayPath.From(paths.Root, p)))}.";
                throw new FarolException(
                    ErrorCodes.WriteFailed,
                    $"Could not write '{DisplayPath.From(paths.Root, file.FilePath)}': {ex.Message}{restored}",
                    "Check that the file is not read-only or locked by another program, then call again.");
            }
        }

        return [.. written.Select(f => f.FilePath)];
    }

    /// <summary>Puts the files already written back as they were, newest first; returns those it could not.</summary>
    private static async Task<List<string>> RestoreAsync(List<FileEdit> written)
    {
        var failed = new List<string>();
        for (var i = written.Count - 1; i >= 0; i--)
        {
            var file = written[i];
            try
            {
                if (file.OldText is null)
                {
                    File.Delete(file.FilePath);
                }
                else
                {
                    await AtomicFile.WriteAllTextAsync(file.FilePath, file.OldText, file.Encoding, CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(file.FilePath);
            }
        }

        return failed;
    }

    // Generated code uses the host's default line break; keep the file's own, so the diff and git show only the real change.
    private static async Task<string> KeepLineBreaksAsync(Document before, Document after, SourceText oldText, CancellationToken cancellationToken)
    {
        var changes = await after.GetTextChangesAsync(before, cancellationToken);
        if (DominantLineBreak(oldText) is not { } lineBreak)
        {
            return oldText.WithChanges(changes).ToString();
        }

        // A file with one kind of line break keeps it throughout. Changes are not converted one by one here, as one can
        // hold half of a CR LF, which would become a break of its own.
        if (LineBreak().Matches(oldText.ToString()).All(m => m.Value == lineBreak))
        {
            return LineBreak().Replace(oldText.WithChanges(changes).ToString(), lineBreak);
        }

        return oldText.WithChanges(changes.Select(c => new TextChange(c.Span, LineBreak().Replace(c.NewText ?? string.Empty, lineBreak)))).ToString();
    }

    private static string? DominantLineBreak(SourceText text)
    {
        int crlf = 0, lf = 0;
        foreach (var line in text.Lines)
        {
            switch (line.EndIncludingLineBreak - line.End)
            {
                case 2:
                    crlf++;
                    break;
                case 1 when text[line.End] == '\n':
                    lf++;
                    break;
            }
        }

        return crlf == 0 && lf == 0 ? null : crlf >= lf ? "\r\n" : "\n";
    }

    [GeneratedRegex("\r\n|\r|\n")]
    private static partial Regex LineBreak();
}
