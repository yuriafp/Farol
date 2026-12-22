using System.ComponentModel;
using Farol.Core;
using Farol.Core.Paths;
using Farol.Core.Text;
using Farol.Engine.Legacy;
using Farol.Engine.Workspaces;
using Farol.Tools.Features.Refactoring;
using Farol.Tools.Infrastructure;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Farol.Tools.Features.Legacy;

[McpServerToolType]
public sealed partial class AppSettingsTool(WorkspaceManager workspaces, ServerPermissions permissions, CallerContext caller, ILogger<AppSettingsTool> logger)
{
    private const string Tool = "dotnet_appsettings";

    [McpServerTool(Name = Tool, Title = "Write appsettings.json from a web.config or app.config", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ChangeOutput))]
    [Description(
        "Writes the app settings and connection strings of a web.config or app.config to appsettings.json, and those its transforms set to " +
        "appsettings.<Name>.json. Secrets are written empty and named; keys already there keep their value. Lists the ConfigurationManager reads " +
        "to replace. Returns a unified diff and changes no file; with apply=true it writes the files. Never changes the config files.")]
    public Task<CallToolResult> Run(
        [Description("The web.config or app.config, relative to the root as responses write paths (e.g. Legacy.Web/Web.config).")] string config,
        [Description("The project to write into, by name: usually the new ASP.NET Core or console project. Default: the one the config file is in.")] string? project = null,
        [Description("Write the files. Refused when Farol runs with --read-only, or when a file changed since the diff was shown.")] bool apply = false,
        [McpHeader(ToolParameters.WorkspaceHeader), Description(ToolParameters.WorkspaceDescription)] string? workspace = null,
        [Description(ToolParameters.MaxTokensDescription)] int maxTokens = TokenBudget.DefaultTokens,
        [Description(ToolParameters.PreviewOffsetDescription)] int offset = 0,
        CancellationToken cancellationToken = default) =>
        ToolGuard.RunAsync(async () =>
        {
            if (apply)
            {
                permissions.Demand("write files", "Call again without apply=true to get the change as a diff.");
            }

            if (string.IsNullOrWhiteSpace(config))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, "'config' is empty.", "Pass a web.config or app.config; dotnet_config_inspect lists them.");
            }

            var root = workspaces.RootDirectory;
            var session = workspaces.GetSession(workspace, config);
            var file = workspaces.Paths.Resolve(config, session.Target.Directory);
            if (!File.Exists(file))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, $"'{config}' does not exist.", "dotnet_config_inspect lists the workspace's configuration files.");
            }

            if (Path.GetFileName(file) is var name && !(name.Equals("web.config", StringComparison.OrdinalIgnoreCase) || name.Equals("app.config", StringComparison.OrdinalIgnoreCase)))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, $"'{name}' is not a web.config or app.config.", "Pass the config file itself: its transforms are read with it.");
            }

            var snapshot = await session.GetSnapshotAsync(wait: true, cancellationToken);
            var owners = snapshot.Projects.ProjectsContaining(file);
            ProjectEntry? target;
            if (string.IsNullOrWhiteSpace(project))
            {
                target = owners.Select(snapshot.Projects.Get).OfType<ProjectEntry>().FirstOrDefault()
                    ?? throw new FarolException(ErrorCodes.InvalidArgument, $"'{config}' is in no project of the workspace.", "Pass project, the one to write appsettings.json into.");
            }
            else
            {
                target = snapshot.Projects.FindByName(project) is [var named, ..]
                    ? named
                    : throw new FarolException(ErrorCodes.InvalidArgument, $"No project named '{project}'.", $"Projects: {string.Join(", ", snapshot.Projects.Names.Take(40))}.");
            }

            // The code that reads the config file: its project's, and that of the libraries it runs.
            var graph = snapshot.Solution.GetProjectDependencyGraph();
            var readers = owners.Concat(owners.SelectMany(graph.GetProjectsThatThisProjectTransitivelyDependsOn)).Distinct().Select(snapshot.Solution.GetProject).OfType<Microsoft.CodeAnalysis.Project>();
            var reads = await ConfigurationReads.FindAsync(readers, cancellationToken);
            var (changes, notes) = AppSettingsWriter.Compute(file, target, reads, root);
            var title = $"write {DisplayPath.From(root, file)} to {target.Name} as appsettings.json";
            var text = new ResponseBuilder(maxTokens);
            var request = new ChangeRequest(Tool, title, $"{Tool}|{file}|{target.FilePath}", changes, [], notes, apply) { Offset = offset };
            var output = await ChangeResponse.RespondAsync(request, session, workspaces, text, cancellationToken);
            if (apply && output.Data.Mode == "applied")
            {
                LogApplied(logger, title, changes.Files.Count, caller.User, caller.Origin);
            }

            return output;
        });

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Change} in {Files} file(s) for {User} via {Origin}")]
    private static partial void LogApplied(ILogger logger, string change, int files, string user, string origin);
}
