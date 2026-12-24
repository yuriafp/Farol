using Farol.Core.Files;
using Farol.Core.Paths;
using Farol.Engine.Building;
using Farol.Engine.CodeActions;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Farol.Tools.Infrastructure.Tasks;
using ModelContextProtocol.Protocol;

namespace Farol.Tools.Features.Refactoring;

/// <summary>What an applied project-file change left: the files written, the restore's answer, and the project as captured after the reload.</summary>
internal sealed record ProjectChangeResult<T>(IReadOnlyList<string> Written, bool Restored, string? RestoreOutput, T After);

/// <summary>
/// Writes a change of project files, restores, reloads the workspace and captures the result. A cancellation once
/// writing started puts every file back (spec 003, AC-77).
/// </summary>
internal static class ProjectChange
{
    /// <param name="workspaces">The server's workspaces.</param>
    /// <param name="builds">Runs the restore.</param>
    /// <param name="session">The workspace the files belong to.</param>
    /// <param name="files">The change.</param>
    /// <param name="tool">The tool a conflict says to call again.</param>
    /// <param name="owner">Who holds the build turn, for the message others get.</param>
    /// <param name="restore">The project or solution to restore.</param>
    /// <param name="useSdk">Restore with the .NET SDK even when Visual Studio is there.</param>
    /// <param name="capture">Reads the reloaded workspace.</param>
    /// <param name="reporter">Progress.</param>
    /// <param name="cancellationToken">Undoes the change.</param>
    /// <param name="restored">Files the restore may write, put back with the change's.</param>
    public static async Task<ProjectChangeResult<T>> ApplyAsync<T>(
        WorkspaceManager workspaces,
        BuildRunner builds,
        WorkspaceSession session,
        IReadOnlyList<FileEdit> files,
        string tool,
        string owner,
        string restore,
        bool useSdk,
        Func<WorkspaceSnapshot, Task<T>> capture,
        ToolProgress reporter,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? restored = null)
    {
        // The bytes as they are now, so a cancelled change puts back exactly these, whatever their encoding.
        var originals = files.Where(f => f.OldText is not null).Select(f => f.FilePath).Union(restored ?? [], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(f => f, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

        // The workspace reloads once, after the restore, rather than when the watcher sees the files change.
        session.ExpectProjectWrites(files.Select(f => (f.FilePath, f.NewText ?? string.Empty)));
        IReadOnlyList<string> written;
        var reloading = Task.CompletedTask;
        bool succeeded;
        string? restoreOutput;
        try
        {
            try
            {
                written = await CodeActionEditor.ApplyAsync(files, workspaces.Paths, tool, cancellationToken);
                (succeeded, restoreOutput) = await builds.RestoreAsync(session.Target, restore, reporter, cancellationToken, owner, useSdk);
            }
            finally
            {
                // Whatever was written, or failed to be, the workspace reads the project files again.
                reporter.Report("reloading the workspace");
                reloading = session.ReloadFreshAsync();
            }

            await reloading.WaitAsync(cancellationToken);
            var after = await capture(await session.GetSnapshotAsync(wait: true, cancellationToken));
            return new ProjectChangeResult<T>(written, succeeded, restoreOutput, after);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var (undone, failed) = await UndoAsync(session, originals, workspaces.RootDirectory);
            TaskCall.Current?.EndAfterCancel(undone, failed);
            throw;
        }
    }

    /// <summary>
    /// Puts back the original content of every file the change writes or deletes, then reloads the workspace. Says
    /// which files could not be restored; those make the result an error.
    /// </summary>
    private static async Task<(CallToolResult Result, bool Failed)> UndoAsync(WorkspaceSession session, IReadOnlyDictionary<string, byte[]> originals, string root)
    {
        var restored = new List<string>();
        var failed = new List<string>();
        foreach (var (path, bytes) in originals)
        {
            try
            {
                if (!File.Exists(path) || !(await File.ReadAllBytesAsync(path, CancellationToken.None)).AsSpan().SequenceEqual(bytes))
                {
                    await AtomicFile.WriteAllBytesAsync(path, bytes, CancellationToken.None);
                    restored.Add(DisplayPath.From(root, path));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add($"{DisplayPath.From(root, path)} ({ex.Message})");
            }
        }

        // A reload started while the changed files were on disk may still run: let it end, then load what is there now.
        try
        {
            await session.ReloadFreshAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failed.Add($"the workspace reload ({ex.Message}); call dotnet_workspace with action='reload'");
        }

        var text = failed.Count == 0
            ? $"cancelled: {(restored.Count == 0 ? "no file had been written" : $"restored {string.Join(", ", restored)}")}; the project is as it was, and the workspace reloaded."
            : $"cancelled, but not everything was undone: {string.Join(", ", failed)}. Restore what is left from version control.";
        return (new CallToolResult { IsError = failed.Count > 0, Content = [new TextContentBlock { Text = text }] }, failed.Count > 0);
    }
}
