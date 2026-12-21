using System.Collections.Concurrent;
using System.Text;
using Farol.Core;
using Farol.Core.Usage;
using Farol.Engine.Indexing;
using Farol.Engine.Loading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;

namespace Farol.Engine.Workspaces;

public enum WorkspaceState
{
    NotLoaded,
    Loading,
    Ready,
    Failed,
}

/// <summary>
/// One solution or project. It loads once in the background and then serves immutable snapshots:
/// readers never lock, file changes produce the next snapshot right before the next request, and a
/// reload swaps everything atomically.
/// </summary>
public sealed partial class WorkspaceSession : IAsyncDisposable
{
    private const int ReadAttempts = 5;

    // File times can lag the clock by a timer tick: a file written as the load starts may carry a slightly earlier time.
    private static readonly TimeSpan FileTimeSlack = TimeSpan.FromSeconds(1);

    private readonly WorkspaceLoader _loader;
    private readonly IReadOnlyDictionary<string, string> _properties;
    private readonly ILogger _logger;
    private readonly IUsageLog _usage;
    private readonly WorkspaceIndexes? _indexes;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, byte> _written = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _edited = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<SourceMove> _moves = new();

    // How long a queued move waits for its file: Farol queues it before writing, so a refresh in between keeps it.
    private static readonly TimeSpan MoveLifetime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<SourceMove, DateTimeOffset> _moveDeadlines = new();

    // New source files Farol writes into classic projects, with the project file that now lists them.
    private readonly ConcurrentDictionary<string, string> _classicAdds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _editedBeforeLoad = new(StringComparer.OrdinalIgnoreCase);

    private Task? _loadTask;
    private Task? _warmup;
    private Task? _indexing;
    private long _indexedTicks = -1;
    private LoadedWorkspace? _loaded;
    private WorkspaceSnapshot? _snapshot;
    private WorkspaceWatcher? _watcher;
    private Exception? _failure;
    private int _evaluationSteps;
    private DateTimeOffset _loadStartedAt;
    private DateTimeOffset _warmupStartedAt;
    private long _warmedInTicks = -1;
    private long _lastLoadTicks = -1;

    internal WorkspaceSession(WorkspaceTarget target, WorkspaceLoader loader, IReadOnlyDictionary<string, string> properties, ILogger logger, IUsageLog usage, WorkspaceIndexes? indexes = null)
    {
        _indexes = indexes;
        Target = target;
        _loader = loader;
        _properties = properties;
        _logger = logger;
        _usage = usage;
    }

    public WorkspaceTarget Target { get; }

    public WorkspaceState State
    {
        get
        {
            lock (_gate)
            {
                if (_snapshot is not null)
                {
                    return WorkspaceState.Ready;
                }

                if (_loadTask is { IsCompleted: false })
                {
                    return WorkspaceState.Loading;
                }

                return _failure is null ? WorkspaceState.NotLoaded : WorkspaceState.Failed;
            }
        }
    }

    public WorkspaceSnapshot? CurrentSnapshot => Volatile.Read(ref _snapshot);

    public Solution? CurrentSolution => CurrentSnapshot?.Solution;

    public LoadReport? Report => Volatile.Read(ref _loaded)?.Report;

    public string? FailureMessage => Volatile.Read(ref _failure)?.Message;

    /// <summary>Project evaluation steps completed by the current load (one per project and target framework).</summary>
    public int EvaluationSteps => Volatile.Read(ref _evaluationSteps);

    public TimeSpan LoadingFor => DateTimeOffset.UtcNow - _loadStartedAt;

    /// <summary>How long the last load of this workspace that completed in this server took; null before one has.</summary>
    public TimeSpan? LastLoadTook => Volatile.Read(ref _lastLoadTicks) is >= 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;

    /// <summary>Whether compilations and search indexes are still being built in the background after the load.</summary>
    public bool IsWarming => Volatile.Read(ref _warmup) is { IsCompleted: false };

    public TimeSpan WarmingFor => DateTimeOffset.UtcNow - _warmupStartedAt;

    /// <summary>How long the background warm-up of the current load took; null while it runs or if it did not finish.</summary>
    public TimeSpan? WarmedIn => Volatile.Read(ref _warmedInTicks) is >= 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;

    /// <summary>How often the index is written again while the workspace changes (AC-50: kept up to date in the background).</summary>
    internal static TimeSpan IndexRefreshInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>When this server last wrote the workspace's persistent index; null before it has.</summary>
    public DateTimeOffset? IndexWrittenAt => Volatile.Read(ref _indexedTicks) is >= 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>False when file changes cannot be observed (e.g. the file watcher could not start).</summary>
    public bool TracksFileChanges => Volatile.Read(ref _watcher) is not null;

    /// <summary>Starts loading in the background unless the workspace is already loaded or loading.</summary>
    public Task StartLoading()
    {
        lock (_gate)
        {
            if (_snapshot is not null)
            {
                return Task.CompletedTask;
            }

            if (_loadTask is { IsCompleted: false } running)
            {
                return running;
            }

            _failure = null;
            _evaluationSteps = 0;
            _loadStartedAt = DateTimeOffset.UtcNow;
            _loadTask = Task.Run(() => LoadAsync(_lifetime.Token));
            return _loadTask;
        }
    }

    /// <summary>Returns an up-to-date snapshot: loads first when needed, then applies pending file changes.</summary>
    public async Task<WorkspaceSnapshot> GetSnapshotAsync(bool wait, CancellationToken cancellationToken)
    {
        if (CurrentSnapshot is null)
        {
            var loading = StartLoading();
            if (!wait && !loading.IsCompleted)
            {
                throw new FarolException(
                    ErrorCodes.WorkspaceNotReady,
                    $"Workspace '{Target.DisplayName}' is still loading ({EvaluationSteps} project evaluation step(s) so far).",
                    "Retry shortly, or call dotnet_workspace with action='load' to wait for it.");
            }

            if ((await LoadedAsync(loading, cancellationToken)).Failure is { } failure)
            {
                throw new FarolException(
                    ErrorCodes.WorkspaceLoadFailed,
                    $"Workspace '{Target.DisplayName}' failed to load: {failure.Message}",
                    "Fix the cause, then call dotnet_workspace with action='reload'.");
            }
        }

        return await RefreshAsync(cancellationToken);
    }

    /// <summary>
    /// For editor hooks: like <see cref="GetSnapshotAsync(bool, CancellationToken)"/> without waiting, except that a load
    /// still running is waited for until it has run for <paramref name="waitWhileLoadRunsFor"/>. The time counts from the
    /// load's start, so the hook answers to later edits during the same load are not held again. A load that fails during
    /// the wait reports its failure instead of starting again, so a solution that cannot load never holds every edit.
    /// </summary>
    public async Task<WorkspaceSnapshot> GetSnapshotAsync(TimeSpan waitWhileLoadRunsFor, CancellationToken cancellationToken)
    {
        if (CurrentSnapshot is null && waitWhileLoadRunsFor > TimeSpan.Zero)
        {
            var loading = StartLoading();
            var left = waitWhileLoadRunsFor - LoadingFor;
            if (!loading.IsCompleted && left > TimeSpan.Zero)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Task.WhenAny(loading, Task.Delay(left, stop.Token));
                await stop.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (loading.IsCompleted && CurrentSnapshot is null && Volatile.Read(ref _failure) is { } failure)
                {
                    throw new FarolException(
                        ErrorCodes.WorkspaceLoadFailed,
                        $"Workspace '{Target.DisplayName}' failed to load: {failure.Message}",
                        "Fix the cause, then call dotnet_workspace with action='reload'.");
                }
            }
        }

        return await GetSnapshotAsync(wait: false, cancellationToken);
    }

    /// <summary>
    /// Waits for a load and returns its snapshot, or its failure. A reload can discard the snapshot before this request
    /// reads it; the request then waits for the new load rather than report a failure that did not happen.
    /// </summary>
    private async Task<(WorkspaceSnapshot? Snapshot, Exception? Failure)> LoadedAsync(Task loading, CancellationToken cancellationToken)
    {
        while (true)
        {
            await loading.WaitAsync(cancellationToken);
            if (CurrentSnapshot is { } snapshot)
            {
                return (snapshot, null);
            }

            if (Volatile.Read(ref _failure) is { } failure)
            {
                return (null, failure);
            }

            ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
            loading = StartLoading();
        }
    }

    public async Task<Solution> GetSolutionAsync(bool wait, CancellationToken cancellationToken) =>
        (await GetSnapshotAsync(wait, cancellationToken)).Solution;

    /// <summary>
    /// Queues source files Farol itself just wrote, so the next snapshot includes them without waiting for
    /// file-system events (which arrive later and then find nothing new).
    /// </summary>
    public void NotifyChanged(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var path in paths)
        {
            _written.TryAdd(Path.GetFullPath(path), 0);
        }
    }

    /// <summary>
    /// Project files Farol is about to rewrite to follow source files it moves: called before writing them, so their
    /// file-system events do not reload the workspace (<see cref="NotifyMoved"/> moves the documents instead).
    /// </summary>
    public void ExpectProjectWrites(IEnumerable<(string Path, string Text)> projectFiles)
    {
        ArgumentNullException.ThrowIfNull(projectFiles);
        foreach (var (path, text) in projectFiles)
        {
            Volatile.Read(ref _watcher)?.ExpectWrite(Path.GetFullPath(path), text);
        }
    }

    /// <summary>Records lines a refactoring Farol applied rewrote, for the checks that follow until the next load (see <see cref="WorkspaceLoad.LineEdits"/>).</summary>
    public void NotifyLinesRewritten(IEnumerable<(string Path, string Old, string New)> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (Volatile.Read(ref _snapshot)?.Load is not { } load)
        {
            return;
        }

        foreach (var (path, oldLine, newLine) in lines)
        {
            load.LineEdits.Enqueue((Path.GetFullPath(path), oldLine.Trim(), newLine.Trim()));
        }
    }

    /// <summary>Records a rename Farol applied, for the checks that follow until the next load (see <see cref="WorkspaceLoad.Renames"/>).</summary>
    public void NotifyRenamed(string oldName, string newName) => Volatile.Read(ref _snapshot)?.Load.Renames.Enqueue((oldName, newName));

    /// <summary>
    /// Records source files Farol is about to move, before writing them: the snapshot that first sees the new file moves
    /// their documents (in classic projects too), keeping their identity, so the load's diagnostics still apply to them.
    /// </summary>
    public void NotifyMoved(IEnumerable<SourceMove> moves)
    {
        ArgumentNullException.ThrowIfNull(moves);
        var load = Volatile.Read(ref _snapshot)?.Load;
        foreach (var move in moves)
        {
            var full = new SourceMove(Path.GetFullPath(move.From), Path.GetFullPath(move.To));
            _moveDeadlines[full] = DateTimeOffset.UtcNow + MoveLifetime;
            _moves.Enqueue(full);
            load?.Moves.Enqueue((full.From, full.To));
        }
    }

    /// <summary>
    /// Records new source files Farol is about to write into classic projects, whose project file it rewrites to list
    /// them (expected, so no reload): the snapshot that sees the file adds it to that project, as globbing would.
    /// </summary>
    public void NotifyAdded(IEnumerable<(string Path, string ProjectFile)> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (var (path, projectFile) in files)
        {
            _classicAdds[Path.GetFullPath(path)] = Path.GetFullPath(projectFile);
        }
    }

    /// <summary>Drops moves recorded by <see cref="NotifyMoved"/> whose write failed.</summary>
    public void ForgetMoves(IEnumerable<SourceMove> moves)
    {
        ArgumentNullException.ThrowIfNull(moves);
        foreach (var move in moves)
        {
            _moveDeadlines.TryRemove(new SourceMove(Path.GetFullPath(move.From), Path.GetFullPath(move.To)), out _);
        }
    }

    /// <summary>
    /// Queues source files an agent says it just changed, so the next snapshot reads them without waiting for file-system
    /// events. Unlike <see cref="NotifyChanged"/>, a claim never widens the workspace: a file it does not compile joins only
    /// when it is new since the load and outside bin and obj, so one the project leaves out stays out. A claim made before
    /// the load is done keeps the file out of the load's baseline: the load may read it already edited.
    /// </summary>
    public void NotifyEdited(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var path in paths)
        {
            var fullPath = Path.GetFullPath(path);
            lock (_gate)
            {
                // Under the gate, so a load cannot publish its snapshot between this test and the record.
                if (_snapshot is null)
                {
                    _editedBeforeLoad.Add(fullPath);
                }
            }

            _edited.TryAdd(fullPath, 0);
        }
    }

    /// <summary>Discards the current snapshot and loads again, e.g. after project files changed.</summary>
    public Task ReloadAsync()
    {
        LoadedWorkspace? previous;
        WorkspaceWatcher? watcher;
        lock (_gate)
        {
            if (_loadTask is { IsCompleted: false } running)
            {
                return running;
            }

            previous = _loaded;
            watcher = _watcher;
            _indexedTicks = -1;
            _loaded = null;
            _snapshot = null;
            _watcher = null;
        }

        watcher?.Dispose();
        var loading = StartLoading();
        if (previous is not null)
        {
            // Calls that took a snapshot of the previous load may still be using its solution: dispose it once the new
            // load is done, not under them.
            _ = DisposeAfterAsync(previous.Workspace, loading);
        }

        return loading;
    }

    /// <summary>
    /// Reloads from the files as they are now. A load already running may have read them before a change the caller just
    /// made: it is let end, then another starts.
    /// </summary>
    public async Task ReloadFreshAsync()
    {
        Task? running;
        lock (_gate)
        {
            running = _loadTask is { IsCompleted: false } task ? task : null;
        }

        if (running is not null)
        {
            await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await ReloadAsync();
    }

    private static async Task DisposeAfterAsync(Workspace workspace, Task loading)
    {
        await loading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        workspace.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        if (_loadTask is not null)
        {
            await _loadTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (Volatile.Read(ref _warmup) is { } warmup)
        {
            await warmup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (Volatile.Read(ref _indexing) is { } indexing)
        {
            await indexing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        Volatile.Read(ref _watcher)?.Dispose();
        Volatile.Read(ref _loaded)?.Workspace.Dispose();
        _refreshGate.Dispose();
        _lifetime.Dispose();
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var loaded = await _loader.LoadAsync(Target, _properties, OnProgress, cancellationToken);
            var projects = ProjectCatalog.Build(loaded.Solution, loaded.Report);
            var watcher = StartWatcher(projects);
            var writtenDuringLoad = WrittenSince(loaded.Solution, _loadStartedAt - FileTimeSlack);
            lock (_gate)
            {
                var changedDuringLoad = new HashSet<string>(
                    writtenDuringLoad.Concat(_editedBeforeLoad.Where(path => IsDocument(loaded.Solution, path))), StringComparer.OrdinalIgnoreCase);
                _editedBeforeLoad.Clear();

                // Read again before the next request: the watcher started after the load, so it never saw these changes.
                foreach (var path in changedDuringLoad)
                {
                    _edited.TryAdd(path, 0);
                }

                _loaded = loaded;
                _watcher = watcher;
                _snapshot = new WorkspaceSnapshot(loaded.Solution, 1, projects, new WorkspaceLoad(loaded.Solution, DateTimeOffset.UtcNow, changedDuringLoad) { Loader = loaded.Report.Loader }, Target);
                _warmupStartedAt = DateTimeOffset.UtcNow;
                _warmedInTicks = -1;
                _lastLoadTicks = loaded.Report.Elapsed.Ticks;
                _warmup = Task.Run(() => WarmAsync(loaded, cancellationToken), CancellationToken.None);
            }

            RecordUsage(UsageEventKind.Load, loaded.Report.Elapsed, loaded.Report);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Disposed while loading.
        }
#pragma warning disable CA1031 // A load failure must become state the agent can read, never an unobserved task exception.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Volatile.Write(ref _failure, ex);
            LogLoadFailed(_logger, ex, Target.Path);
            RecordUsage(UsageEventKind.Load, LoadingFor, error: ex);
        }
    }

    private async Task WarmAsync(LoadedWorkspace loaded, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await WorkspaceWarmup.RunAsync(loaded.Solution, cancellationToken);
            Volatile.Write(ref _warmedInTicks, clock.Elapsed.Ticks);
            LogWarm(_logger, Target.Path, clock.Elapsed.TotalSeconds);
            RecordUsage(UsageEventKind.Warm, clock.Elapsed);
            if (_indexes is { Enabled: true } indexes)
            {
                Volatile.Write(ref _indexing, Task.Run(() => IndexAsync(indexes, loaded, cancellationToken), CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Disposed while warming.
        }
#pragma warning disable CA1031 // Warming is an optimization: a failure must not surface as an unobserved task exception.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogWarmFailed(_logger, ex, Target.Path);
            RecordUsage(UsageEventKind.Warm, clock.Elapsed, error: ex);
            if (_indexes is { Enabled: true } indexes && !cancellationToken.IsCancellationRequested)
            {
                Volatile.Write(ref _indexing, Task.Run(() => IndexAsync(indexes, loaded, cancellationToken), CancellationToken.None));
            }
        }
    }

    /// <summary>
    /// Writes the persistent index after the warm-up, then again every <see cref="IndexRefreshInterval"/> while the
    /// workspace changes, until the next load (whose warm-up starts its own) or the end of the session. Each write is from
    /// an up-to-date snapshot, so the file times it records match the code it indexes.
    /// </summary>
    private async Task IndexAsync(WorkspaceIndexes indexes, LoadedWorkspace loaded, CancellationToken cancellationToken)
    {
        var written = -1;
        var interval = IndexRefreshInterval;
        while (!cancellationToken.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _loaded), loaded))
        {
            try
            {
                if (CurrentSnapshot is not null)
                {
                    var snapshot = await RefreshAsync(cancellationToken);
                    if (snapshot.Version != written && ReferenceEquals(Volatile.Read(ref _loaded), loaded))
                    {
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        await indexes.WriteAsync(snapshot, loaded.Report, () => ReferenceEquals(Volatile.Read(ref _loaded), loaded), cancellationToken);

                        // A large solution's write takes minutes: written again no more than a tenth of the time, and at
                        // least every half hour.
                        interval = TimeSpan.FromTicks(Math.Clamp(clock.Elapsed.Ticks * 10, IndexRefreshInterval.Ticks, Math.Max(IndexRefreshInterval.Ticks, TimeSpan.FromMinutes(30).Ticks)));
                        if (!ReferenceEquals(Volatile.Read(ref _loaded), loaded))
                        {
                            return;
                        }

                        written = snapshot.Version;
                        Volatile.Write(ref _indexedTicks, DateTimeOffset.UtcNow.UtcTicks);
                    }
                }

                await Task.Delay(interval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The index is an optimization: a failure is logged and the next round tries again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogIndexFailed(_logger, ex, Target.Path);
                try
                {
                    await Task.Delay(IndexRefreshInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>A load or warm-up for the usage log: the workspace only as a hash of its file name.</summary>
    private void RecordUsage(string kind, TimeSpan elapsed, LoadReport? report = null, Exception? error = null)
    {
        if (!_usage.Enabled)
        {
            return;
        }

        _usage.Write(new UsageEvent
        {
            Kind = kind,
            Workspace = UsageEvent.HashName(Target.Path),
            Outcome = error is null ? UsageOutcome.Ok : UsageOutcome.Error,
            Error = error is null ? null : (error as FarolException)?.Code ?? ErrorCodes.Unexpected,
            Exception = error is null or FarolException ? null : error.GetType().Name,
            Ms = (long)elapsed.TotalMilliseconds,
            Projects = report?.ProjectFiles,
            LoadErrors = report?.Issues.Count(i => i.Severity == "error"),
            LoadWarnings = report?.Issues.Count(i => i.Severity == "warning"),
        });
    }

    private WorkspaceWatcher? StartWatcher(ProjectCatalog projects)
    {
        try
        {
            return new WorkspaceWatcher([Target.Directory, .. projects.ProjectDirectories]);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            LogWatcherUnavailable(_logger, ex, Target.Path);
            return null;
        }
    }

    private bool HasPendingChanges => !_written.IsEmpty || !_edited.IsEmpty || !_moves.IsEmpty || Volatile.Read(ref _watcher) is { HasChanges: true };

    private async Task<WorkspaceSnapshot> RefreshAsync(CancellationToken cancellationToken)
    {
        if (!HasPendingChanges && CurrentSnapshot is { } unchanged)
        {
            return unchanged;
        }

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            if (CurrentSnapshot is { } current)
            {
                return await ApplyPendingChangesAsync(current, cancellationToken);
            }
        }
        finally
        {
            _refreshGate.Release();
        }

        // Another request started a reload: wait for it outside the gate, which is not reentrant.
        return await GetSnapshotAsync(wait: true, cancellationToken);
    }

    private async Task<WorkspaceSnapshot> ApplyPendingChangesAsync(WorkspaceSnapshot current, CancellationToken cancellationToken)
    {
        var watcher = Volatile.Read(ref _watcher);
        var changes = DrainChanges(current, watcher);
        if (changes.IsEmpty)
        {
            return current;
        }

        var (solution, unreadable) = await ApplyAsync(current, changes, cancellationToken);
        if (watcher is not null)
        {
            watcher.Requeue(unreadable);
        }
        else
        {
            NotifyChanged(unreadable);
        }

        if (changes.ReloadRequired)
        {
            LogReloading(_logger, Target.Path);
            var (reloaded, failure) = await LoadedAsync(ReloadAsync(), cancellationToken);
            return reloaded ?? throw new FarolException(
                ErrorCodes.WorkspaceLoadFailed,
                $"Workspace '{Target.DisplayName}' failed to reload after project changes: {failure?.Message}",
                "Fix the project files, then call dotnet_workspace with action='reload'.");
        }

        // Files touched without new content (or written by Farol and then seen by the watcher) keep the snapshot.
        if (ReferenceEquals(solution, current.Solution) && !changes.MarkupChanged)
        {
            return current;
        }

        var next = current with { Solution = solution, Version = current.Version + 1 };
        Volatile.Write(ref _snapshot, next);
        return next;
    }

    private WorkspaceChanges DrainChanges(WorkspaceSnapshot current, WorkspaceWatcher? watcher)
    {
        DateTimeOffset loadStartedAt;
        lock (_gate)
        {
            loadStartedAt = _loadStartedAt;
        }

        var moves = new List<SourceMove>();
        while (_moves.TryDequeue(out var move))
        {
            moves.Add(move);
        }

        var written = Take(_written);
        written.AddRange(Take(_edited).Where(path => IsDocument(current, path) || IsNewSource(path, loadStartedAt, Target.Directory)));

        if (watcher?.Drain(path => IsDocument(current, path)) is not { } watched)
        {
            return new WorkspaceChanges(written, ReloadRequired: false, MarkupChanged: false) { Moves = moves };
        }

        return written.Count == 0
            ? watched with { Moves = moves }
            : watched with { TouchedSources = [.. watched.TouchedSources.Union(written, StringComparer.OrdinalIgnoreCase)], Moves = moves };
    }

    private static List<string> Take(ConcurrentDictionary<string, byte> queue)
    {
        var taken = new List<string>();
        foreach (var path in queue.Keys)
        {
            if (queue.TryRemove(path, out _))
            {
                taken.Add(path);
            }
        }

        return taken;
    }

    private static bool IsDocument(WorkspaceSnapshot current, string path) => IsDocument(current.Solution, path);

    private static bool IsDocument(Solution solution, string path) => solution.GetDocumentIdsWithFilePath(path).Length > 0;

    /// <summary>
    /// The C# and VB sources of the solution written since <paramref name="since"/>: changed while the load ran, for a
    /// client that never says what it edits. Build output in bin and obj (which the load itself writes) does not count.
    /// </summary>
    private static List<string> WrittenSince(Solution solution, DateTimeOffset since)
    {
        var written = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects)
        {
            var directory = Path.GetDirectoryName(project.FilePath);
            foreach (var path in project.Documents.Select(d => d.FilePath).OfType<string>())
            {
                if (seen.Add(path) && IsSourceFile(path) && (directory is null || !WorkspaceWatcher.IsIgnored(Path.GetRelativePath(directory, path)))
                    && WrittenAt(path) >= since.UtcDateTime)
                {
                    written.Add(path);
                }
            }
        }

        return written;
    }

    private static bool IsSourceFile(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase);

    private static DateTime WrittenAt(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    // Created after the load started, so the load could not have seen it; bin and obj (below the workspace's folder) hold
    // build output, not sources.
    private static bool IsNewSource(string path, DateTimeOffset loadStartedAt, string directory) =>
        File.Exists(path) && File.GetCreationTimeUtc(path) >= loadStartedAt.UtcDateTime
        && !WorkspaceWatcher.IsIgnored(Path.GetRelativePath(directory, path));

    private async Task<(Solution Solution, IReadOnlyList<string> Unreadable)> ApplyAsync(
        WorkspaceSnapshot current, WorkspaceChanges changes, CancellationToken cancellationToken)
    {
        var solution = current.Solution;
        var loaded = current.Load.Solution;
        var reverted = false;
        var unreadable = new List<string>();
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var move in changes.Moves)
        {
            // The documents leave the old path for the new one in the same projects; their text is the moved file's.
            if (!_moveDeadlines.TryGetValue(move, out var deadline))
            {
                // Forgotten: its write failed.
                continue;
            }

            var ids = solution.GetDocumentIdsWithFilePath(move.From);
            if (ids.Length == 0)
            {
                _moveDeadlines.TryRemove(move, out _);
                continue;
            }

            if (await ReadTextAsync(move.To, null, SourceHashAlgorithm.Sha256, cancellationToken) is not { } text)
            {
                // Not written yet: wait for it, for a while.
                if (deadline > DateTimeOffset.UtcNow)
                {
                    _moves.Enqueue(move);
                }
                else
                {
                    _moveDeadlines.TryRemove(move, out _);
                }

                continue;
            }

            // Same document ids: the baseline finds each document's diagnostics at load, recorded under the old path.
            foreach (var id in ids)
            {
                var document = solution.GetDocument(id)!;
                solution = solution.RemoveDocument(id).AddDocument(id, Path.GetFileName(move.To), text, document.Folders, move.To);
            }

            _moveDeadlines.TryRemove(move, out _);
            moved.Add(move.From);
            moved.Add(move.To);
        }

        foreach (var path in changes.TouchedSources.Where(p => !moved.Contains(p)))
        {
            var ids = solution.GetDocumentIdsWithFilePath(path);
            var exists = File.Exists(path);
            if (ids.Length > 0 && !exists)
            {
                solution = solution.RemoveDocuments(ids);
            }
            else if (ids.Length > 0)
            {
                var previous = await solution.GetDocument(ids[0])!.GetTextAsync(cancellationToken);
                if (await ReadTextAsync(path, previous.Encoding, previous.ChecksumAlgorithm, cancellationToken) is not { } text)
                {
                    unreadable.Add(path);
                    continue;
                }

                if (text.ContentEquals(previous))
                {
                    continue;
                }

                foreach (var id in ids)
                {
                    solution = solution.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
                }

                reverted |= loaded.GetDocument(ids[0]) is { } original && (await original.GetTextAsync(cancellationToken)).ContentEquals(text);
            }
            else if (exists && Path.GetExtension(path).ToUpperInvariant() is (".CS" or ".VB"))
            {
                // New file: SDK-style projects include it by globbing; one a refactoring listed in a project file (which
                // reloads) goes to that project, whatever folder it is in. A project file it edited is no source.
                var projects = current.Projects.SdkProjectsContaining(path);
                if (_classicAdds.TryRemove(path, out var projectFile))
                {
                    projects = [.. solution.ProjectIds.Where(id => string.Equals(current.Projects.Get(id)?.FilePath, projectFile, StringComparison.OrdinalIgnoreCase))];
                }

                if (projects.Count == 0)
                {
                    continue;
                }

                if (await ReadTextAsync(path, null, SourceHashAlgorithm.Sha256, cancellationToken) is not { } text)
                {
                    unreadable.Add(path);
                    continue;
                }

                foreach (var projectId in projects)
                {
                    var projectDirectory = Path.GetDirectoryName(current.Projects.Get(projectId)!.FilePath)!;
                    var folders = Path.GetRelativePath(projectDirectory, Path.GetDirectoryName(path)!)
                        .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                        .Where(f => f != ".");
                    solution = solution.AddDocument(DocumentId.CreateNewId(projectId), Path.GetFileName(path), text, folders, path);
                }
            }
        }

        return (reverted ? await RebaseAsync(loaded, solution, cancellationToken) : solution, unreadable);
    }

    /// <summary>
    /// A file put back as it was at load (git checkout, an undone edit) still forks every compilation that depends on it.
    /// Rebuilt on the load solution, the snapshot shares the load's compilations wherever nothing differs any more,
    /// and becomes the load solution itself when no difference is left.
    /// </summary>
    private static async Task<Solution> RebaseAsync(Solution loaded, Solution solution, CancellationToken cancellationToken)
    {
        var rebased = loaded;
        foreach (var project in solution.GetChanges(loaded).GetProjectChanges())
        {
            if (project.GetAddedDocuments().Any() || project.GetRemovedDocuments().Any()
                || project.GetAddedAdditionalDocuments().Any() || project.GetRemovedAdditionalDocuments().Any() || project.GetChangedAdditionalDocuments().Any()
                || project.GetAddedProjectReferences().Any() || project.GetRemovedProjectReferences().Any()
                || project.GetAddedMetadataReferences().Any() || project.GetRemovedMetadataReferences().Any())
            {
                return solution;
            }

            foreach (var id in project.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            {
                var text = await solution.GetDocument(id)!.GetTextAsync(cancellationToken);
                if (!text.ContentEquals(await loaded.GetDocument(id)!.GetTextAsync(cancellationToken)))
                {
                    rebased = rebased.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
                }
            }
        }

        return rebased;
    }

    // Writers (editors, agents) may still hold the file: retry briefly. Reuse the encoding Roslyn detected
    // at load time so legacy code-page files (e.g. Windows-1252) keep their characters.
    private static async Task<SourceText?> ReadTextAsync(string path, Encoding? encoding, SourceHashAlgorithm checksum, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SourceText.From(stream, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), checksum);
            }
            catch (IOException) when (attempt < ReadAttempts)
            {
                await Task.Delay(50, cancellationToken);
            }
            catch (IOException)
            {
                return null;
            }
        }

        return null;
    }

    private void OnProgress(ProjectLoadProgress progress)
    {
        if (progress.Operation == ProjectLoadOperation.Evaluate)
        {
            Interlocked.Increment(ref _evaluationSteps);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to load {Workspace}")]
    private static partial void LogLoadFailed(ILogger logger, Exception exception, string workspace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File changes will not be tracked for {Workspace}")]
    private static partial void LogWatcherUnavailable(ILogger logger, Exception exception, string workspace);

    [LoggerMessage(Level = LogLevel.Information, Message = "Project files changed; reloading {Workspace}")]
    private static partial void LogReloading(ILogger logger, string workspace);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compilations and search indexes of {Workspace} ready in {Seconds:N1} s")]
    private static partial void LogWarm(ILogger logger, string workspace, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Writing the index of {Workspace} failed; the next round tries again")]
    private static partial void LogIndexFailed(ILogger logger, Exception exception, string workspace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background warm-up of {Workspace} failed; queries build what they need")]
    private static partial void LogWarmFailed(ILogger logger, Exception exception, string workspace);
}
