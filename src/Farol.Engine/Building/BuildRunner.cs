using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Farol.Core;
using Farol.Core.Execution;
using Farol.Core.Paths;
using Farol.Engine.Toolchain;
using Farol.Engine.Workspaces;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Farol.Engine.Building;

/// <summary>
/// Builds with the toolchain that works for the code: <c>dotnet build</c> for SDK-style projects, Visual Studio's
/// MSBuild (with packages.config restore) as soon as a classic .NET Framework project is involved. Builds and test
/// runs of one workspace never overlap, and every build writes the binary log its issues are read from.
/// </summary>
public sealed partial class BuildRunner(IProcessRunner runner, ToolchainProbe toolchain, IOptions<FarolEngineOptions> options, ILogger<BuildRunner> logger)
{
    private const int TailLines = 25;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _claims = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _stopping = new(StringComparer.Ordinal);

    private TimeSpan Timeout => TimeSpan.FromMinutes(Math.Max(1, options.Value.BuildTimeoutMinutes));

    /// <summary>
    /// A build configuration as MSBuild names one: letters, digits, '.', '_' and '-'. It reaches MSBuild as
    /// <c>-p:Configuration=…</c>, where a ';' would start another property (an import of targets from anywhere, for one),
    /// so any other character is refused.
    /// </summary>
    public static string CheckConfiguration(string configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var name = configuration.Trim();
        if (name.Length is 0 or > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                "The build configuration must be a name such as Debug or Release.",
                "Pass a name of letters, digits, '.', '_' and '-' only, at most 64 characters.");
        }

        return name;
    }

    /// <summary>Builds the whole workspace, or one project file and the projects it references.</summary>
    public async Task<BuildResult> BuildAsync(
        WorkspaceSnapshot snapshot, WorkspaceTarget target, string? projectFile, string configuration, IProgress<string>? progress, CancellationToken cancellationToken, string? task = null)
    {
        using var turn = await AcquireAsync(target, progress, cancellationToken, task);
        return await BuildCoreAsync(snapshot, target, projectFile, configuration, progress, cancellationToken);
    }

    /// <summary>
    /// Two MSBuild processes writing the same obj/ folders fail: one build or test run per workspace at a time, across
    /// Farol processes too, as when two clients work on the same repository.
    /// </summary>
    /// <remarks>
    /// Synchronous calls wait for each other's turn, as they always did. A task (<paramref name="task"/>, its
    /// <see cref="ClaimForTask"/> held) never waits behind another call in this process, and a call made while another
    /// task holds the workspace is refused with <c>conflict</c> naming it (spec 003). An extension call (spec 004) names
    /// its task too, but holds no claim until it becomes one: until then it waits like a synchronous call, and says so.
    /// </remarks>
    internal async Task<IDisposable> AcquireAsync(WorkspaceTarget target, IProgress<string>? progress, CancellationToken cancellationToken, string? task = null)
    {
        var gate = _gates.GetOrAdd(target.Path, _ => new SemaphoreSlim(1, 1));
        lock (_claims)
        {
            if (_claims.TryGetValue(target.Path, out var holder) && holder != task)
            {
                throw Busy(target, holder);
            }
        }

        if (!await gate.WaitAsync(0, cancellationToken))
        {
            progress?.Report($"waiting for another build or test run of {target.DisplayName} to end");
            await gate.WaitAsync(cancellationToken);
        }

        try
        {
            // A task may have claimed the workspace between the check above and this turn: it never waits behind this
            // call, so this call is the one refused.
            lock (_claims)
            {
                if (_claims.TryGetValue(target.Path, out var holder) && holder != task)
                {
                    throw Busy(target, holder);
                }
            }

            return new Turn(gate, await HoldTurnFileAsync(target, progress, cancellationToken));
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    /// <summary>
    /// Claims the workspace for a task before it starts (and before it waits for the load), so a second task or a
    /// synchronous build or test of the same workspace is refused with <c>conflict</c> instead of queuing behind it.
    /// Refused when a build or test of the workspace already runs in this process. <paramref name="task"/> names the task
    /// in those refusals.
    /// </summary>
    public IDisposable ClaimForTask(WorkspaceTarget target, string task) => Take(target, task, waitForRunning: false);

    /// <summary>
    /// Claims the workspace while a project conversion writes and restores, task or not, so a build or test task cannot
    /// start in the middle of it. A synchronous build or test already running is waited for, as in 0.2.0; a task holding
    /// the workspace refuses the conversion before it writes anything.
    /// </summary>
    public IDisposable ClaimForConversion(WorkspaceTarget target, string owner) => Take(target, owner, waitForRunning: true);

    /// <summary>
    /// Refuses with <c>conflict</c>, naming the task, when a task holds the workspace: an extension call checks this
    /// before it is admitted (spec 004), as a 2025-11-25 task does with its claim, so it never becomes a task only to
    /// be refused.
    /// </summary>
    public void ThrowIfClaimed(WorkspaceTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_claims)
        {
            if (_claims.TryGetValue(target.Path, out var holder))
            {
                throw Busy(target, holder);
            }
        }
    }

    /// <summary>
    /// Claims the workspace for a call that has just become a task under the tasks extension (spec 004), whether it
    /// already runs, waits for its turn or has not got there yet. Null when another task holds the workspace: the call
    /// is then refused when it asks for its turn.
    /// </summary>
    public IDisposable? ClaimAtSwitch(WorkspaceTarget target, string task)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_claims)
        {
            if (!_claims.TryAdd(target.Path, task))
            {
                return null;
            }
        }

        return new Claim(this, target.Path, task);
    }

    /// <summary>
    /// The task was cancelled but its call still holds the workspace until it returns (a test host stopping, a convert
    /// putting its files back): a call refused meanwhile is told so, rather than seeing a task its client already shows
    /// as cancelled said to be building.
    /// </summary>
    public void MarkStopping(string task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_claims)
        {
            if (_claims.ContainsValue(task))
            {
                _stopping.Add(task);
            }
        }
    }

    private Claim Take(WorkspaceTarget target, string owner, bool waitForRunning)
    {
        ArgumentNullException.ThrowIfNull(target);
        var gate = _gates.GetOrAdd(target.Path, _ => new SemaphoreSlim(1, 1));
        lock (_claims)
        {
            if (_claims.TryGetValue(target.Path, out var holder))
            {
                throw Busy(target, holder);
            }

            if (gate.CurrentCount == 0 && !waitForRunning)
            {
                throw Busy(target, null);
            }

            _claims[target.Path] = owner;
        }

        return new Claim(this, target.Path, owner);
    }

    // Called with _claims locked.
    private FarolException Busy(WorkspaceTarget target, string? task) => task switch
    {
        null => new FarolException(ErrorCodes.Conflict, $"A build or test run of {target.DisplayName} is already running.", "Wait for it to end, then try again."),
        _ when _stopping.Contains(task) => new FarolException(
            ErrorCodes.Conflict,
            $"{task} was cancelled and is still stopping; it holds {target.DisplayName} until its build, test or conversion has ended.",
            "Try again in a few seconds."),
        _ => new FarolException(ErrorCodes.Conflict, $"{task} is building, testing or converting {target.DisplayName}.", "Wait for it to end (a task: follow it with tasks/get, or stop it with tasks/cancel), then try again."),
    };

    private sealed class Claim(BuildRunner owner, string path, string holder) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                lock (owner._claims)
                {
                    owner._claims.Remove(path);
                    owner._stopping.Remove(holder);
                }
            }
        }
    }

    /// <summary>The file a Farol process holds open while it builds or tests the workspace.</summary>
    public static string TurnFile(string workspacePath) => Path.Combine(ArtifactDirectory.For("builds", workspacePath), "turn.lock");

    // The system lets the file go when its holder exits, crashed or not, so a turn is never left taken. The other process
    // holds it for at most a build and a test run, each bounded by its timeout; progress repeats so clients keep waiting.
    private async Task<FileStream> HoldTurnFileAsync(WorkspaceTarget target, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var path = TurnFile(target.Path);
        var limit = TimeSpan.FromMinutes(Math.Max(1, options.Value.BuildTimeoutMinutes) + Math.Max(1, options.Value.TestTimeoutMinutes));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var reported = TimeSpan.MinValue;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsHeldByAnother(ex) && File.Exists(path))
            {
                if (waited.Elapsed > limit)
                {
                    throw new FarolException(
                        ErrorCodes.Conflict,
                        $"Another Farol process has been building or testing {target.DisplayName} for {(int)limit.TotalMinutes} minutes.",
                        "Wait for that client's build or test run to end, or stop it, then try again.");
                }

                if (reported == TimeSpan.MinValue || waited.Elapsed - reported >= TimeSpan.FromSeconds(15))
                {
                    if (reported == TimeSpan.MinValue)
                    {
                        LogWaiting(logger, target.Path);
                    }

                    reported = waited.Elapsed;
                    progress?.Report($"waiting for another Farol process that is building or testing this workspace ({(int)waited.Elapsed.TotalSeconds} s)");
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    // Windows says which IOException means the file is open elsewhere (sharing or lock violation); elsewhere any one does.
    private static bool IsHeldByAnother(IOException ex) => !OperatingSystem.IsWindows() || (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>Builds without taking the workspace's turn: the caller holds it.</summary>
    internal async Task<BuildResult> BuildCoreAsync(
        WorkspaceSnapshot snapshot, WorkspaceTarget target, string? projectFile, string configuration, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        configuration = CheckConfiguration(configuration);
        var command = await PlanAsync(snapshot, target, projectFile, configuration, cancellationToken);
        if (File.Exists(command.BinaryLog))
        {
            File.Delete(command.BinaryLog);
        }

        progress?.Report($"building {Path.GetFileName(command.Path)} with {command.Toolchain}");
        LogBuilding(logger, command.Path, command.Toolchain);
        var spec = new ProcessSpec(command.FileName, command.Arguments, command.WorkingDirectory, Timeout)
        {
            OnOutputLine = line =>
            {
                if (BuiltProject().Match(line) is { Success: true } match)
                {
                    progress?.Report($"built {match.Groups["project"].Value}");
                }
            },
        };

        var run = await runner.RunAsync(spec, cancellationToken);
        LogBuilt(logger, command.Path, run.ExitCode, command.BinaryLog);
        var log = BuildLogReader.ReadBinaryLog(command.BinaryLog) ?? BuildLogReader.ReadConsoleOutput(run.StandardOutput);
        var (errors, warnings) = log.Issues();
        var succeeded = run.ExitCode == 0 && !run.TimedOut;
        return new BuildResult(
            succeeded,
            run.ExitCode,
            run.TimedOut,
            run.Elapsed,
            command.Toolchain,
            command.Path,
            configuration,
            errors,
            warnings,
            log.Outputs.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase),
            File.Exists(command.BinaryLog) ? command.BinaryLog : null,
            succeeded || errors.Count > 0 ? null : Tail(run.StandardOutput + run.StandardError));
    }

    private async Task<BuildCommand> PlanAsync(WorkspaceSnapshot snapshot, WorkspaceTarget target, string? projectFile, string configuration, CancellationToken cancellationToken)
    {
        if (target.Kind == WorkspaceTargetKind.BinaryLog && projectFile is null)
        {
            throw new FarolException(
                ErrorCodes.InvalidArgument,
                "This workspace is a binary log: there is no solution to build.",
                "Name a project, or open the solution itself as the workspace to build it.");
        }

        var path = projectFile ?? target.Path;
        var scope = Scope(snapshot, projectFile);
        var binaryLog = Path.Combine(ArtifactDirectory.For("builds", target.Path), Path.GetFileNameWithoutExtension(path) + ".binlog");
        string[] common = ["-nologo", "-v:m", "-clp:NoSummary", $"-bl:{binaryLog}", "-p:PreferredUILang=en-US"];
        var directory = Path.GetDirectoryName(path)!;

        // VS's MSBuild builds SDK-style projects too, but only it builds classic web, WPF and resx-heavy ones.
        if (scope.All(p => p.IsSdkStyle))
        {
            var sdk = (await toolchain.ProbeAsync(directory, cancellationToken)).DotnetSdkVersion;
            return new BuildCommand("dotnet", ["build", path, "-c", configuration, .. common], directory, $"dotnet build (.NET SDK {sdk ?? "not found"})", path, binaryLog);
        }

        if ((await toolchain.ProbeAsync(target.Directory, cancellationToken)).PreferredVisualStudio is not { MSBuildPath: { } msbuild } visualStudio)
        {
            // A heuristic load read the classic projects without MSBuild: building them needs the MSBuild it did not have.
            if (snapshot.Load.IsHeuristic)
            {
                throw new FarolException(
                    ErrorCodes.InvalidArgument,
                    "This workspace loaded heuristically (no MSBuild here can evaluate .NET Framework projects): building and testing classic projects needs the MSBuild of Visual Studio or Build Tools.",
                    "dotnet_check finds the compiler errors an edit introduced without a build; build these projects on Windows with Visual Studio or Build Tools.");
            }

            throw new FarolException(
                ErrorCodes.InvalidArgument,
                "Building classic .NET Framework projects needs the MSBuild of Visual Studio or Build Tools, and none was found.",
                "Install Visual Studio Build Tools with the .NET desktop and web build workloads, or build these projects on a machine that has them.");
        }

        var arguments = new List<string> { path, "-restore", $"-p:Configuration={configuration}", "-m", "-nodeReuse:false" };
        arguments.AddRange(common);
        if (scope.Any(p => File.Exists(Path.Combine(Path.GetDirectoryName(p.FilePath)!, "packages.config"))))
        {
            arguments.Add("-p:RestorePackagesConfig=true");
        }

        // packages.config restores into the solution's packages folder; a project built alone must be told where it is.
        if (projectFile is not null && target.Kind is WorkspaceTargetKind.Solution or WorkspaceTargetKind.SolutionFilter)
        {
            arguments.Add($"-p:SolutionDir={target.Directory}{Path.DirectorySeparatorChar}");
        }

        return new BuildCommand(msbuild, arguments, target.Directory, $"MSBuild {visualStudio.ShortVersion} ({visualStudio.DisplayName})", path, binaryLog);
    }

    /// <summary>
    /// Restores one project file and what it references, as a build would before compiling: Visual Studio's MSBuild when
    /// there is one (it restores classic and SDK-style projects alike), else <c>dotnet restore</c>. With <paramref name="useSdk"/>,
    /// always the latter: an older Visual Studio does not know the newest target frameworks.
    /// </summary>
    public async Task<(bool Succeeded, string? Output)> RestoreAsync(WorkspaceTarget target, string projectFile, IProgress<string>? progress, CancellationToken cancellationToken, string? task = null, bool useSdk = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFile);
        using var turn = await AcquireAsync(target, progress, cancellationToken, task);
        var directory = Path.GetDirectoryName(projectFile)!;
        ProcessSpec spec;
        if (!useSdk && (await toolchain.ProbeAsync(target.Directory, cancellationToken)).PreferredVisualStudio is { MSBuildPath: { } msbuild })
        {
            List<string> arguments = [projectFile, "-t:Restore", "-p:RestorePackagesConfig=true", "-nologo", "-v:m", "-nodeReuse:false", "-p:PreferredUILang=en-US"];
            if (target.Kind is WorkspaceTargetKind.Solution or WorkspaceTargetKind.SolutionFilter)
            {
                arguments.Add($"-p:SolutionDir={target.Directory}{Path.DirectorySeparatorChar}");
            }

            spec = new ProcessSpec(msbuild, arguments, target.Directory, Timeout);
        }
        else
        {
            spec = new ProcessSpec("dotnet", ["restore", projectFile, "-nologo", "-v:m"], directory, Timeout);
        }

        progress?.Report($"restoring {Path.GetFileName(projectFile)}");
        var run = await runner.RunAsync(spec, cancellationToken);
        var succeeded = run.ExitCode == 0 && !run.TimedOut;
        return (succeeded, succeeded ? Warnings(run.StandardOutput) : Tail(run.StandardOutput + run.StandardError));
    }

    // The projects a build touches: everything, or the project and what it references.
    private static List<ProjectEntry> Scope(WorkspaceSnapshot snapshot, string? projectFile)
    {
        var solution = snapshot.Solution;
        if (projectFile is null)
        {
            return [.. solution.ProjectIds.Select(snapshot.Projects.Get).OfType<ProjectEntry>()];
        }

        var graph = solution.GetProjectDependencyGraph();
        var roots = solution.Projects.Where(p => string.Equals(p.FilePath, projectFile, StringComparison.OrdinalIgnoreCase)).Select(p => p.Id).ToList();
        return [.. roots.Concat(roots.SelectMany(graph.GetProjectsThatThisProjectTransitivelyDependsOn)).Distinct().Select(snapshot.Projects.Get).OfType<ProjectEntry>()];
    }

    // NuGet's own warnings: a downgrade, a version conflict, a package restored for another framework.
    private static string? Warnings(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.IndexOf("warning NU", StringComparison.Ordinal) is >= 0 and var at ? l[at..] : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    private static string Tail(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('\n', lines.TakeLast(TailLines));
    }

    [GeneratedRegex(@"^\s*(?<project>[^\s>]+) -> ")]
    private static partial Regex BuiltProject();

    [LoggerMessage(Level = LogLevel.Information, Message = "Building {Path} with {Toolchain}")]
    private static partial void LogBuilding(ILogger logger, string path, string toolchain);

    // The binary log stays out of tool responses (its path is outside the workspace); people find it here.
    [LoggerMessage(Level = LogLevel.Information, Message = "Built {Path} (exit code {ExitCode}); binary log: {BinaryLog}")]
    private static partial void LogBuilt(ILogger logger, string path, int exitCode, string binaryLog);

    private sealed record BuildCommand(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, string Toolchain, string Path, string BinaryLog);

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for another Farol process that is building or testing {Path}")]
    private static partial void LogWaiting(ILogger logger, string path);

    private sealed class Turn(SemaphoreSlim gate, FileStream turnFile) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                try
                {
                    turnFile.Dispose();
                }
                finally
                {
                    gate.Release();
                }
            }
        }
    }
}
