using System.ComponentModel;
using Farol.Core;
using Farol.Engine.Toolchain;
using Farol.Engine.Workspaces;
using Farol.Tools.Infrastructure;
using Farol.Tools.Infrastructure.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Workspaces;

[McpServerToolType]
public sealed partial class WorkspaceTool(WorkspaceManager workspaces, ToolchainProbe toolchain, ServerPermissions permissions, CallerContext caller, ILogger<WorkspaceTool> logger)
{
    [McpServerTool(Name = "dotnet_workspace", Title = "Load or inspect a .NET workspace", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(WorkspaceOutput))]
    [Description(
        "Loads a C#/VB .NET solution — legacy .NET Framework (classic csproj/vbproj) or modern .NET — and reports its state: " +
        "projects loaded, failures and why, target frameworks, and the MSBuild/Visual Studio toolchain in use. " +
        "Source and project-file edits are picked up automatically; action='reload' forces a fresh load. Other dotnet_* tools load the workspace on demand, so calling this first is optional.")]
    public Task<CallToolResult> Run(
        [McpHeader(ToolParameters.WorkspaceHeader), Description(ToolParameters.WorkspaceDescription)] string? workspace = null,
        [Description("status (default): report without waiting, starting a background load if needed · load: wait until loaded · reload: discard and load again")] string action = "status",
        [Description("Skip this many load issues, or groups of them when they do not fit, as a cut list suggests.")] int offset = 0,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        ToolGuard.RunAsync(async () =>
        {
            var session = workspaces.GetSession(workspace);
            var verb = action.Trim().ToUpperInvariant();
            if (verb is "STATUS" or "LOAD" or "RELOAD")
            {
                TaskCall.Current?.Admit();
            }

            switch (verb)
            {
                case "STATUS":
                    _ = session.StartLoading();
                    break;
                case "LOAD":
                    await LoadAsync(session, new ToolProgress(progress), cancellationToken);
                    break;
                case "RELOAD":
                    LogReload(logger, session.Target.Path, caller.User, caller.Origin);
                    await session.ReloadAsync().WaitAsync(cancellationToken);
                    break;
                default:
                    throw new FarolException(ErrorCodes.InvalidArgument, $"Unknown action '{action}'.", "Use status, load or reload.");
            }

            var info = await toolchain.ProbeAsync(session.Target.Directory, cancellationToken);
            var index = session.State == WorkspaceState.Loading ? workspaces.Indexes.Open(session.Target)?.WrittenAt : null;
            return WorkspaceStatusRenderer.Render(session, info, workspaces.RootDirectory, permissions.ReadOnly, index, offset);
        });

    /// <summary>
    /// Waits for the workspace's load, joining one already running (the autoload's, for one), and reports its evaluation
    /// steps every second: a load task's status message. Cancelling stops the wait, never the load (spec 003, AC-76).
    /// </summary>
    private static async Task LoadAsync(WorkspaceSession session, ToolProgress progress, CancellationToken cancellationToken)
    {
        var loading = session.GetSolutionAsync(wait: true, cancellationToken);
        while (await Task.WhenAny(loading, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken)) != loading)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report($"loading {session.Target.DisplayName}: {session.EvaluationSteps} project evaluation step(s)");
        }

        await loading;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Reload of {Workspace} requested by {User} via {Origin}")]
    private static partial void LogReload(ILogger logger, string workspace, string user, string origin);
}
