using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Core.Usage;
using Farol.Engine;
using Farol.Engine.Diagnostics;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Verify;

[McpServerToolType]
public sealed class CheckTool(WorkspaceManager workspaces, IOptions<FarolEngineOptions> options)
{
    private const string NothingToSay = "{}";

    private static readonly JsonSerializerOptions HookJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [McpServerTool(Name = "dotnet_check", Title = "Check C#/VB edits for new errors", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(CheckOutput))]
    [Description(
        "Compiler errors and warnings introduced since the workspace loaded — not the ones that were already there — in the edited files and in every " +
        "project their declaration changes can break, across C#, VB and every target framework. Call it after editing .cs/.vb files instead of " +
        "building: edits on disk are picked up automatically, and it takes about a second. With analyzers=true it also runs the projects' analyzers (CA and IDE rules, NuGet analyzers) on the edited files (the file or the project's files with scope=file|project).")]
    public Task<CallToolResult> Run(
        [Description("changed (default): files edited since load, plus the projects that depend on their declarations · file: one file ('path') · project: one project ('project') · solution: every project")] string? scope = null,
        [Description("Source file for scope=file, relative to the root as responses write paths.")] string? path = null,
        [Description("Project name for scope=project, as dotnet_overview lists it.")] string? project = null,
        [Description("Also list, separately, the diagnostics that already existed when the workspace loaded. Default false.")] bool includeExisting = false,
        [Description("Also run the projects' analyzers (CA/IDE rules, NuGet analyzers) on the edited files (the file or the project's files with scope=file|project), as the build would report them; slower. Default: the server's Farol:CheckAnalyzers (false unless set).")] bool? analyzers = null,
        [Description("text (default), or hook: the JSON a Claude Code PostToolUse hook returns — the new errors as a blocking reason, new warnings as added context, {} when the edits are clean, a note while the workspace loads.")] string format = "text",
        [Description("For editor hooks: the file just edited, read before checking so the answer never lags the edit.")] string? edited = null,
        [McpHeader(ToolParameters.WorkspaceHeader), Description(ToolParameters.WorkspaceDescription)] string? workspace = null,
        [Description(ToolParameters.MaxTokensDescription)] int maxTokens = TokenBudget.DefaultTokens,
        [Description(ToolParameters.OffsetDescription)] int offset = 0,
        CancellationToken cancellationToken = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var hook = ParseFormat(format);
            var kind = ParseScope(scope, path, project);
            if (hook && !string.IsNullOrWhiteSpace(edited) && !MayBeOurs(edited.Trim()))
            {
                // A hook fires for every edit the agent makes; one outside the trusted directories or in a non-C#/VB file is not ours to check.
                return Hook(NothingToSay);
            }

            WorkspaceSession session;
            try
            {
                session = workspaces.GetSession(workspace, edited ?? path);
            }
            catch (FarolException ex) when (hook && ex.Code is ErrorCodes.WorkspaceAmbiguous or ErrorCodes.WorkspaceNotFound)
            {
                // A hook error is never shown to the agent: say it once in its context, and keep the failure in the usage log.
                ToolCallOutcome.Current?.Fail(ex.Code);
                return Hook(workspaces.FirstUnresolvedNotice() ? UnresolvedNotice(ex, Shown(edited)) : NothingToSay);
            }

            var fullPath = kind == CheckScope.File && !string.IsNullOrWhiteSpace(path) ? workspaces.Paths.Resolve(path, session.Target.Directory) : null;
            if (fullPath is not null && IsSource(fullPath))
            {
                // Read before checking, like 'edited': a file created or changed a moment ago is never missed.
                session.NotifyEdited([fullPath]);
            }

            string? editedFile = null;
            if (!string.IsNullOrWhiteSpace(edited))
            {
                // A relative path can still resolve outside the trusted directories, from the workspace's folder.
                editedFile = TryResolve(edited, session.Target.Directory);
                if (editedFile is null || !IsSource(editedFile))
                {
                    return hook ? Hook(NothingToSay) : throw new FarolException(ErrorCodes.InvalidArgument, $"'{edited}' is not a C# or VB file Farol can read.", "Pass a .cs or .vb file inside the workspace.");
                }

                session.NotifyEdited([editedFile]);
            }

            WorkspaceSnapshot snapshot;
            try
            {
                // A hook must not hold the agent while a large solution loads: it waits only for a load that is done within
                // Farol:HookLoadWaitSeconds of its start, as on a small solution, and otherwise says the edit is checked later (AC-49).
                snapshot = hook
                    ? await session.GetSnapshotAsync(HookLoadWait, cancellationToken)
                    : await session.GetSnapshotAsync(wait: true, cancellationToken);
            }
            catch (FarolException ex) when (hook && ex.Code == ErrorCodes.WorkspaceNotReady)
            {
                return Hook(LoadingNotice(session, Shown(edited)));
            }
            catch (FarolException ex) when (hook && ex.Code == ErrorCodes.WorkspaceLoadFailed)
            {
                // The hook waited for a load that failed: a hook error is never shown, so say why in the agent's context.
                ToolCallOutcome.Current?.Fail(ex.Code);
                return Hook(LoadFailedNotice(ex, Shown(edited)));
            }

            if (fullPath is not null)
            {
                SourceDocuments.Find(snapshot, fullPath, path!.Trim());
            }

            var result = await DiagnosticCheck.RunAsync(snapshot, new CheckRequest(kind, fullPath, project, includeExisting, analyzers ?? options.Value.CheckAnalyzers, TimeSpan.FromSeconds(Math.Clamp(options.Value.AnalyzerTimeoutSeconds, 1, 600))), cancellationToken);
            var text = new ResponseBuilder(maxTokens);
            var data = CheckRenderer.Render(text, result, snapshot, workspaces.RootDirectory, kind, offset);
            if (!hook)
            {
                return ToolOutput.Of(text.ToString(), data);
            }

            var json = HookOutput(result, text.ToString(), editedFile is null ? null : DisplayPath.From(workspaces.RootDirectory, editedFile));
            return ToolOutput.Of(json, data with { Hook = json });
        });

    private static ToolOutput<CheckOutput> Hook(string json) => ToolOutput.Of(json, CheckOutput.ForHook(json));

    private TimeSpan HookLoadWait => TimeSpan.FromSeconds(Math.Clamp(options.Value.HookLoadWaitSeconds, 0, FarolEngineOptions.MaxHookLoadWaitSeconds));

    /// <summary>
    /// Claude Code reads a PostToolUse hook's output as JSON: "decision": "block" puts the reason in front of the agent,
    /// additionalContext adds a reminder, and anything else stays in the debug log.
    /// </summary>
    private static string HookOutput(CheckResult result, string text, string? edited)
    {
        if (result.New.Count == 0)
        {
            return NothingToSay;
        }

        var after = edited is null ? "since the workspace loaded" : $"after the edit to {edited}";
        if (result.New.Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error))
        {
            return JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["decision"] = "block",
                ["reason"] = $"Farol (dotnet_check) found new compiler errors {after}. Fix them before going on:\n{text}",
            }, HookJson);
        }

        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["hookSpecificOutput"] = new Dictionary<string, string>
            {
                ["hookEventName"] = "PostToolUse",
                ["additionalContext"] = $"Farol (dotnet_check) found new compiler warnings {after}:\n{text}",
            },
        }, HookJson);
    }

    // The edit is not lost: the load keeps it out of its baseline, and the first check after the load reports it.
    private static string LoadingNotice(WorkspaceSession session, string? edited)
    {
        var what = edited is null ? "the edits" : $"the edit to {edited}";
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["hookSpecificOutput"] = new Dictionary<string, string>
            {
                ["hookEventName"] = "PostToolUse",
                ["additionalContext"] =
                    $"Farol (dotnet_check): {session.Target.DisplayName} is still loading, so {what} is checked once the load is done, " +
                    "in the hook answer to the next edit (or call dotnet_check).",
            },
        }, HookJson);
    }

    private static string LoadFailedNotice(FarolException ex, string? edited)
    {
        var what = edited is null ? "the edits" : $"the edit to {edited}";
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["hookSpecificOutput"] = new Dictionary<string, string>
            {
                ["hookEventName"] = "PostToolUse",
                ["additionalContext"] = $"Farol (dotnet_check) could not check {what}. {ex.Message} {ex.Hint}",
            },
        }, HookJson);
    }

    private static string UnresolvedNotice(FarolException ex, string? edited)
    {
        var what = edited is null ? "the edits" : $"the edit to {edited}";
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["hookSpecificOutput"] = new Dictionary<string, string>
            {
                ["hookEventName"] = "PostToolUse",
                ["additionalContext"] =
                    $"Farol (dotnet_check) could not check {what}: it cannot tell which solution the file belongs to. {ex.Message} " +
                    "If it belongs to one, name that solution once with dotnet_workspace (action 'load', workspace set to it); later " +
                    "edits in its folder are then checked against it. This note is not repeated.",
            },
        }, HookJson);
    }

    // Decided before a workspace is picked: an edit Farol would not check never brings up the note on an unresolved workspace.
    private bool MayBeOurs(string edited)
    {
        try
        {
            return IsSource(edited) && (!Path.IsPathRooted(edited) || workspaces.Paths.Contains(edited));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            // A path the file system refuses (a null character, a loop of links) is no file Farol could check.
            return false;
        }
    }

    private string? Shown(string? edited) =>
        string.IsNullOrWhiteSpace(edited) ? null
        : Path.IsPathRooted(edited.Trim()) ? DisplayPath.From(workspaces.RootDirectory, edited.Trim())
        : edited.Trim().Replace('\\', '/');

    private string? TryResolve(string path, string workspaceDirectory)
    {
        try
        {
            return workspaces.Paths.Resolve(path, workspaceDirectory);
        }
        catch (FarolException ex) when (ex.Code == ErrorCodes.PathNotTrusted)
        {
            return null;
        }
    }

    private static bool IsSource(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase);

    private static bool ParseFormat(string? format) => (format ?? "text").Trim().ToUpperInvariant() switch
    {
        "TEXT" or "" => false,
        "HOOK" => true,
        _ => throw new FarolException(ErrorCodes.InvalidArgument, $"Unknown format '{format}'.", "Use text or hook."),
    };

    // Without an explicit scope, a path means one file and a project name means that project.
    private static CheckScope ParseScope(string? scope, string? path, string? project)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return !string.IsNullOrWhiteSpace(path) ? CheckScope.File
                : !string.IsNullOrWhiteSpace(project) ? CheckScope.Project
                : CheckScope.Changed;
        }

        return scope.Trim().ToUpperInvariant() switch
        {
            "CHANGED" => CheckScope.Changed,
            "FILE" => CheckScope.File,
            "PROJECT" => CheckScope.Project,
            "SOLUTION" => CheckScope.Solution,
            _ => throw new FarolException(ErrorCodes.InvalidArgument, $"Unknown scope '{scope}'.", "Use changed, file, project or solution."),
        };
    }
}
