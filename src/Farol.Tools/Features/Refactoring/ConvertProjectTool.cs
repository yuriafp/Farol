using System.ComponentModel;
using System.Text;
using Farol.Core;
using Farol.Core.Files;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.Building;
using Farol.Engine.CodeActions;
using Farol.Engine.Conversion;
using Farol.Engine.Packages;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Farol.Tools.Infrastructure.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Refactoring;

[McpServerToolType]
public sealed partial class ConvertProjectTool(WorkspaceManager workspaces, BuildRunner builds, ServerPermissions permissions, CallerContext caller, ILogger<ConvertProjectTool> logger)
{
    private const string Tool = "dotnet_convert_project";

    [McpServerTool(Name = Tool, Title = "Convert a project file to SDK-style or PackageReference", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true, UseStructuredContent = true, OutputSchemaType = typeof(ConvertOutput))]
    [Description(
        "Changes a project file's format, not what it builds. kind=sdk_style turns a classic .csproj/.vbproj into an SDK-style one with the same " +
        ".NET Framework target, files, references and settings (packages.config becomes PackageReference with it); kind=package_reference moves " +
        "packages.config into PackageReference items and keeps the classic format. Returns the diff of the project file and the removed files, and " +
        "what it could not convert; changes no file. With apply=true it writes them, restores, reloads the workspace and compares the project's " +
        "files, references, packages and errors with before. Retargeting (net48 to net10.0) is not done here: see dotnet_migration_plan.")]
    public Task<CallToolResult> Run(
        [Description("The project, by name as dotnet_overview lists it.")] string project,
        [Description("sdk_style (classic project file to SDK-style, same target framework) or package_reference (packages.config to PackageReference).")] string kind,
        [Description("Write the change, restore, reload and compare. Refused when Farol runs with --read-only, or when a file changed since the diff was shown.")] bool apply = false,
        [McpHeader(ToolParameters.WorkspaceHeader), Description(ToolParameters.WorkspaceDescription)] string? workspace = null,
        [Description(ToolParameters.MaxTokensDescription)] int maxTokens = TokenBudget.DefaultTokens,
        [Description(ToolParameters.PreviewOffsetDescription)] int offset = 0,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var conversionKind = (kind ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "sdk_style" or "sdk-style" or "sdk" => ConversionKind.SdkStyle,
                "package_reference" or "packagereference" or "package-reference" => ConversionKind.PackageReference,
                _ => throw new FarolException(ErrorCodes.InvalidArgument, $"'{kind}' is not a conversion.", "Pass kind=sdk_style or kind=package_reference."),
            };
            if (apply)
            {
                permissions.Demand("write files", "Call again without apply=true to get the change as a diff.");
            }

            var session = workspaces.GetSession(workspace);
            var task = TaskCall.Current;
            var owner = task?.ToString() ?? $"A {Tool} call";
            // An extension call converts as a synchronous one does: the claim it takes at once already names its task.
            using var claim = !apply ? null : task is null or { Form: TaskForm.Extension } ? builds.ClaimForConversion(session.Target, owner) : builds.ClaimForTask(session.Target, owner);
            task?.Admit();
            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            var matches = snapshot.Projects.FindByName((project ?? string.Empty).Trim());
            var entry = (matches.Count > 0 ? matches[0] : null)
                ?? throw new FarolException(ErrorCodes.InvalidArgument, $"No project named '{project}'.", $"Projects: {string.Join(", ", snapshot.Projects.Names.Take(40))}.");
            workspaces.Paths.Demand(entry.FilePath, $"Project '{entry.Name}'");

            var conversion = ProjectConverter.Convert(entry.FilePath, conversionKind);
            var encoding = EncodingOf(entry.FilePath);
            var files = new List<FileEdit> { new(entry.FilePath, conversion.OldText, conversion.NewText, encoding, entry.Name, entry.IsSdkStyle, ProjectFileUpdated: true) };
            files.AddRange(conversion.DeletedFiles.Select(path => new FileEdit(path, File.ReadAllText(path, EncodingOf(path)), null, EncodingOf(path), entry.Name, entry.IsSdkStyle, ProjectFileUpdated: true)));
            var changes = new CodeActionChanges(files, []);
            var title = $"convert {entry.Name} to {(conversionKind == ConversionKind.SdkStyle ? "an SDK-style project" : "PackageReference")}";
            var key = ChangeResponse.PreviewKey(session, $"{Tool}|{entry.FilePath}|{conversionKind}");
            var root = workspaces.RootDirectory;
            var text = new ResponseBuilder(maxTokens);
            var fileItems = ChangeResponse.Files(changes, [], root);

            if (!apply)
            {
                ChangeResponse.RememberPage(key, changes, offset, Tool, root);
                text.Line($"preview of {title}: {files.Count} file(s), diff only — no file was changed");
                ChangeResponse.Notes(text, conversion.Notes, []);
                var preview = ChangeResponse.Preview(text, changes, root, offset);
                text.Line("to write it: call again with the same arguments and apply=true; Farol then restores, reloads the workspace and compares the project with before.");
                return ToolOutput.Of(text.ToString(), new ConvertOutput(title, "preview", fileItems, conversion.Notes, preview.Diff, null) { Summary = preview.Summary, DiffFiles = preview.Files });
            }

            ChangeResponse.EnsureAsPreviewed(key, changes, Tool, root);
            var reporter = new ToolProgress(progress);
            var context = NuGetContext.Load(session.Target.Directory);
            var before = await ConversionComparison.CaptureAsync(snapshot, context, entry.FilePath, cancellationToken);

            // The bytes as they are now, so a cancelled conversion puts back exactly these, whatever their encoding.
            var originals = files.Where(f => f.OldText is not null).ToDictionary(f => f.FilePath, f => File.ReadAllBytes(f.FilePath), StringComparer.OrdinalIgnoreCase);

            // The workspace reloads once, after the restore, rather than when the watcher sees the files change.
            session.ExpectProjectWrites(files.Select(f => (f.FilePath, f.NewText ?? string.Empty)));
            IReadOnlyList<string> written;
            var reloading = Task.CompletedTask;
            bool restored;
            string? restoreOutput;
            ConversionDelta delta;
            try
            {
                try
                {
                    written = await CodeActionEditor.ApplyAsync(files, workspaces.Paths, Tool, cancellationToken);
                    LogApplied(logger, title, written.Count, caller.User, caller.Origin);
                    (restored, restoreOutput) = await builds.RestoreAsync(session.Target, entry.FilePath, reporter, cancellationToken, owner);
                }
                finally
                {
                    // Whatever was written, or failed to be, the workspace reads the project files again.
                    reporter.Report("reloading the workspace");
                    reloading = session.ReloadFreshAsync();
                }

                await reloading.WaitAsync(cancellationToken);
                var updated = await session.GetSnapshotAsync(wait: true, cancellationToken);
                var after = await ConversionComparison.CaptureAsync(updated, context, entry.FilePath, cancellationToken);
                delta = ConversionComparison.Compare(before, after);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelled once writing started: the project goes back to how it was (spec 003, AC-77).
                var (undone, failed) = await UndoAsync(session, originals, root);
                TaskCall.Current?.EndAfterCancel(undone, failed);
                throw;
            }

            text.Line($"applied {title}: wrote {string.Join(", ", written.Select(p => DisplayPath.From(root, p)))}");
            ChangeResponse.Notes(text, conversion.Notes, []);
            if (!restored)
            {
                text.Line("restore failed, so packages may be missing from the reload:");
                foreach (var line in (restoreOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    text.Line("  " + line.TrimEnd());
                }
            }

            var reload = Render(text, delta, restored);
            text.Line("diff written:");
            var diff = ChangeResponse.Diff(text, changes, root);
            return ToolOutput.Of(text.ToString(), new ConvertOutput(title, "applied", fileItems, conversion.Notes, diff, reload));
        });

    /// <summary>
    /// Puts back the original content of every file the conversion writes or deletes, then reloads the workspace. Says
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

        // A reload started while the converted files were on disk may still run: let it end, then load what is there now.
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

    private static ReloadOutput Render(ResponseBuilder text, ConversionDelta delta, bool restored)
    {
        var same = delta.Same && restored;
        text.Line(same
            ? "after reloading: same source files, references and packages, and no new error"
            : !delta.Loaded
                ? "after reloading, the workspace has no source files for the project: the comparison proves nothing (see dotnet_workspace for load errors)"
                : "after reloading, the project differs from before:");
        void List(string label, IReadOnlyList<string> items)
        {
            if (items.Count > 0)
            {
                text.Line($"  {label} ({items.Count}): {string.Join(", ", items.Take(20))}{(items.Count > 20 ? ", …" : string.Empty)}");
            }
        }

        List("source files no longer compiled", delta.MissingDocuments);
        List("source files now compiled", delta.AddedDocuments);
        List("references lost", delta.MissingReferences);
        List("references the SDK adds", delta.AddedReferences);
        List("packages lost", delta.MissingPackages);
        List("packages now resolved", delta.AddedPackages);
        foreach (var error in delta.NewErrors.Take(20))
        {
            text.Line($"  new error: {error}");
        }

        text.More(delta.NewErrors.Count - Math.Min(20, delta.NewErrors.Count), "new errors");
        return new ReloadOutput(same, restored, delta.MissingDocuments, delta.AddedDocuments, delta.MissingReferences, delta.AddedReferences, delta.MissingPackages, delta.AddedPackages, delta.NewErrors);
    }

    // The file's own encoding, by its byte order mark: a UTF-16 project file stays UTF-16, as its XML declaration says.
    private static Encoding EncodingOf(string path)
    {
        var bytes = new byte[3];
        int read;
        using (var stream = File.OpenRead(path))
        {
            read = stream.ReadAtLeast(bytes, 3, throwOnEndOfStream: false);
        }

        return bytes.AsSpan(0, read) switch
        {
            [0xFF, 0xFE, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            [0xFE, 0xFF, ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            [0xEF, 0xBB, 0xBF] => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}

/// <summary>Structured output of dotnet_convert_project: the change, as a preview or applied, and how the reloaded project compares.</summary>
public sealed record ConvertOutput(
    string Change,
    [property: Description("preview (nothing written) or applied.")] string Mode,
    IReadOnlyList<ChangedFileItem> Files,
    IReadOnlyList<string> Notes,
    string? Diff,
    ReloadOutput? Reload)
{
    /// <summary>Set when a preview's diff does not fit the budget (spec 006, AC-117).</summary>
    [Description("Set when the preview's diff does not fit the budget: its changed lines and files by project, as the text leads with them.")]
    public PreviewSummary? Summary { get; init; }

    [Description("Set when the preview is paged: the files whose diff this page shows. Pass nextOffset as offset for the rest.")]
    public Page<string>? DiffFiles { get; init; }
}

/// <summary>The project after the restore and reload, compared with before the conversion.</summary>
public sealed record ReloadOutput(
    [property: Description("True when nothing was lost (files, references, packages) and no error is new.")] bool Same,
    bool Restored,
    IReadOnlyList<string> MissingDocuments,
    IReadOnlyList<string> AddedDocuments,
    IReadOnlyList<string> MissingReferences,
    IReadOnlyList<string> AddedReferences,
    IReadOnlyList<string> MissingPackages,
    IReadOnlyList<string> AddedPackages,
    IReadOnlyList<string> NewErrors);
