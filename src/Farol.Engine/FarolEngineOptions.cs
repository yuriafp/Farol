namespace Farol.Engine;

public sealed class FarolEngineOptions
{
    /// <summary>Directory used to discover the default workspace. Defaults to the process working directory. Trusted.</summary>
    public string RootDirectory { get; set; } = Environment.CurrentDirectory;

    /// <summary>
    /// Explicit default workspace: a .sln, .slnx, .slnf, .csproj or .vbproj file, or a directory.
    /// When null, it is discovered under <see cref="RootDirectory"/>.
    /// </summary>
    public string? DefaultWorkspace { get; set; }

    /// <summary>Start loading the default workspace in the background at startup.</summary>
    public bool AutoLoad { get; set; } = true;

    /// <summary>
    /// Directories besides <see cref="RootDirectory"/> whose solutions may be loaded and whose files may be read or
    /// written. Loading a solution runs its build logic, so anything else is refused.
    /// </summary>
    public IList<string> TrustedPaths { get; } = [];

    /// <summary>Refuse writing files, building and running tests (<c>--read-only</c>).</summary>
    public bool ReadOnly { get; set; }

    /// <summary>
    /// Never touch the network (<c>--offline</c>): package checks use only what restore left on disk, and package APIs only
    /// the local NuGet caches.
    /// </summary>
    public bool Offline { get; set; }

    /// <summary>A build that runs longer is stopped, with its whole process tree.</summary>
    public int BuildTimeoutMinutes { get; set; } = 15;

    /// <summary>A test run (per test project) that runs longer is stopped, with its whole process tree.</summary>
    public int TestTimeoutMinutes { get; set; } = 20;

    /// <summary>
    /// How long, from the start of a workspace load, the hook format of dotnet_check waits for the load before it answers
    /// with a note instead (AC-49). 0 never waits. At most <see cref="MaxHookLoadWaitSeconds"/>, within a hook's timeout.
    /// </summary>
    public int HookLoadWaitSeconds { get; set; } = 20;

    public const int MaxHookLoadWaitSeconds = 30;

    /// <summary>
    /// Which loader opens workspaces: "auto" (MSBuild when it can evaluate every project, else the heuristic loader for
    /// classic .NET Framework projects), "msbuild" or "heuristic".
    /// </summary>
    public string? Loader { get; set; } = "auto";

    /// <summary>
    /// A binary log (.binlog) to load the workspace from when a call names none: the projects as that build compiled
    /// them, without MSBuild. Must be inside the root or a trusted path.
    /// </summary>
    public string? Binlog { get; set; }

    /// <summary>Whether dotnet_check runs the projects' analyzers when a call does not say (the edit hook included). Off by default.</summary>
    public bool CheckAnalyzers { get; set; }

    /// <summary>How long the analyzers of one dotnet_check may run; those still running then are named in the answer.</summary>
    public int AnalyzerTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Whether a persistent index of each workspace is written after its load and read at the next start, so navigation
    /// and dotnet_overview answer before the load is done (AC-50). False reads and writes none.
    /// </summary>
    public bool Index { get; set; } = true;

    /// <summary>Where indexes live; defaults to Farol/index under the local application data folder.</summary>
    public string? IndexDirectory { get; set; }

    /// <summary>
    /// Whether the server offers MCP tasks for its long operations (spec 003). False declares no task capability, and every
    /// call runs synchronously.
    /// </summary>
    public bool Tasks { get; set; } = true;

    /// <summary>
    /// How long an ended task keeps its result, in minutes (1 to <see cref="MaxTaskRetentionMinutes"/>). A client's shorter
    /// <c>ttl</c> wins; a longer one is capped at this. Running tasks are never dropped.
    /// </summary>
    public int TaskRetentionMinutes { get; set; } = 60;

    public const int MaxTaskRetentionMinutes = 1440;

    /// <summary>
    /// Under the tasks extension of MCP 2026-07-28 (spec 004), how long an admitted call of a task tool runs before the
    /// server makes it a task, in seconds (0 to <see cref="MaxTaskAfterSeconds"/>). A call that ends sooner answers
    /// with its result; 0 makes every admitted call a task. 2025-11-25 tasks are created at once, as the client asks.
    /// </summary>
    public double TaskAfterSeconds { get; set; } = 2;

    public const double MaxTaskAfterSeconds = 3600;

    /// <summary>Global MSBuild properties for design-time builds, e.g. Configuration=Release.</summary>
    public IDictionary<string, string> MSBuildProperties { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
