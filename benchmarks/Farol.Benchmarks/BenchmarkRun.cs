using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Farol.Benchmarks;

/// <summary>
/// One benchmark of one corpus against a running server: load, warm symbol queries, find_references, and dotnet_check
/// after single-file edits, with the spec 001 targets (Non-Functional Requirements, AC-35); dotnet_check with the
/// projects' analyzers (spec 002, AC-59); and, after the server stops, new servers answering from the index the first
/// one wrote (AC-53); and tasks (specs 003 and 004) under the 2026-07-28 tasks extension, at the default threshold: a
/// build answered with a task within the threshold plus 200 ms, tasks/get within 50 ms, and a call that ends before the
/// threshold at most 50 ms slower than without the extension; and the symbol queries again over HTTP (spec 006).
/// </summary>
internal sealed class BenchmarkRun(Corpus corpus, string repository, FarolServer server, int rounds, TextWriter progress)
{
    public Series SymbolQueries { get; } = new("Warm symbol queries", 100);

    public Series FindReferences { get; } = new("dotnet_find_references", 1000);

    public Series Check { get; } = new("dotnet_check after editing one file", 2000);

    public Series CheckWithAnalyzers { get; } = new("dotnet_check with analyzers after editing one file", 4000);

    public Series RenamePreview { get; } = new("dotnet_rename preview", 5000, knownMissUpTo: 9000);

    /// <summary>From a server's start to its first dotnet_rename preview, the load and the first compiles included; no target.</summary>
    public TimeSpan FirstRename { get; private set; }

    public Series Startup { get; } = new("Server start to the first dotnet_find_symbols answer, from the index", 2000);

    public Series TaskCreation { get; } = new("Task created, beyond the threshold (tools/call under the tasks extension)", 200);

    public Series TaskGet { get; } = new("tasks/get", 50);

    public Series ShortCallOverhead { get; } = new("A call that ends before the threshold: extra time under the tasks extension", 50);

    /// <summary>
    /// Spec 006: the same queries on a server over HTTP, at most <see cref="HttpAllowance"/> over the p95 of a stdio
    /// server started the same way, on the workspace the first server indexed. The fast calls are where a transport shows.
    /// </summary>
    public Series HttpQueries { get; private set; } = new("Warm symbol queries over HTTP", 0);

    private const double HttpAllowance = 20;

    public IReadOnlyList<Series> All => [SymbolQueries, HttpQueries, FindReferences, Check, CheckWithAnalyzers, RenamePreview, TaskCreation, TaskGet, ShortCallOverhead, Startup];

    /// <summary>From the warm-up's end until dotnet_workspace reported the index written (the calls are timed after it).</summary>
    public TimeSpan IndexWrite { get; private set; }

    public TimeSpan Load { get; private set; }

    /// <summary>How long the server's background warm-up (compilations and search indexes) took after the load.</summary>
    public TimeSpan WarmUp { get; private set; }

    public string LoadStatus { get; private set; } = "";

    public long PeakWorkingSet { get; private set; }

    public List<string> Failures { get; } = [];

    public const long MemoryTarget = 3L * 1024 * 1024 * 1024;

    public bool Passed =>
        Failures.Count == 0 && All.All(s => s.Passed || s.KnownMiss) && PeakWorkingSet < MemoryTarget;

    /// <summary>Whether every target is met, known misses counted as the misses they are.</summary>
    public bool TargetsMet => Passed && All.All(s => s.Passed);

    /// <summary>Loads the solution, waits until the server is warm and its index written, and times the symbol queries.</summary>
    private async Task<bool> LoadAndQueryAsync(Stopwatch sinceStart, CancellationToken cancellationToken)
    {
        progress.WriteLine($"Loading {corpus.Workspace}...");
        var load = await server.CallAsync("dotnet_workspace", Arguments(("action", "load")), cancellationToken);
        Load = sinceStart.Elapsed;
        LoadStatus = load.Text;
        if (load.IsError)
        {
            Failures.Add($"dotnet_workspace load failed: {load.Text}");
            return false;
        }

        progress.WriteLine($"Loaded in {Load.TotalSeconds:N0} s; waiting for the server's background warm-up...");
        WarmUp = await WaitForWarmUpAsync(cancellationToken);
        progress.WriteLine($"Server warm-up took {WarmUp.TotalSeconds:N0} s; waiting for the index...");
        IndexWrite = await WaitForAsync("index: written", "The index was not written", cancellationToken);
        progress.WriteLine($"Index written {IndexWrite.TotalSeconds:N0} s after the warm-up; warming the queries up...");

        // Warm-up, not timed: every query once, and one reference search.
        foreach (var query in corpus.SymbolQueries)
        {
            await CallAsync(query.Tool, query.Arguments.ToDictionary(a => a.Key, a => (object?)a.Value), query.Label, series: null, cancellationToken);
        }

        await CallAsync("dotnet_find_references", Arguments(("symbol", corpus.References[0])), $"warm-up {corpus.References[0]}", series: null, cancellationToken);

        progress.WriteLine($"Symbol queries: {corpus.SymbolQueries.Count} x {rounds}...");
        for (var round = 0; round < rounds; round++)
        {
            foreach (var query in corpus.SymbolQueries)
            {
                await CallAsync(query.Tool, query.Arguments.ToDictionary(a => a.Key, a => (object?)a.Value), query.Label, SymbolQueries, cancellationToken);
            }
        }

        return true;
    }

    public async Task RunAsync(Stopwatch sinceStart, CancellationToken cancellationToken)
    {
        if (!await LoadAndQueryAsync(sinceStart, cancellationToken))
        {
            return;
        }

        // Each symbol once: a repeated search reuses the semantic models the first one built, and agents rarely repeat one.
        progress.WriteLine($"References: {corpus.References.Count - 1}...");
        foreach (var symbol in corpus.References.Skip(1))
        {
            await CallAsync("dotnet_find_references", Arguments(("symbol", symbol)), symbol, FindReferences, cancellationToken);
        }

        progress.WriteLine($"Edits: {corpus.Edits.Count}...");
        foreach (var edit in corpus.Edits)
        {
            await TimeEditAsync(edit, analyzers: false, cancellationToken);
        }

        // The analyzers load, once per session, on the first check that runs them on a file: the first edit untimed.
        progress.WriteLine($"Edits with analyzers: {corpus.Edits.Count}...");
        await TimeEditAsync(corpus.Edits[^1], analyzers: true, cancellationToken, timed: false);
        foreach (var edit in corpus.Edits)
        {
            await TimeEditAsync(edit, analyzers: true, cancellationToken);
        }

        // Each symbol once, as with references.
        progress.WriteLine($"Rename previews: {corpus.Renames.Count - 1}...");
        foreach (var symbol in corpus.Renames.Skip(1))
        {
            await CallAsync("dotnet_rename", Rename(symbol), symbol, RenamePreview, cancellationToken);
        }

        await MeasureTasksAsync(cancellationToken);

        PeakWorkingSet = server.PeakWorkingSet;
    }

    /// <summary>
    /// Specs 003 and 004: status calls that end before the threshold, each timed with and without the extension
    /// declared, the extra time being what the extension costs a short call; then build tasks of the loaded solution,
    /// timed beyond the threshold, read while they build, and cancelled (the next build task waits until the cancelled
    /// build has stopped).
    /// </summary>
    private async Task MeasureTasksAsync(CancellationToken cancellationToken)
    {
        const int ShortCalls = 20;
        const int BuildTasks = 3;
        var threshold = TimeSpan.FromSeconds(FarolServer.TaskAfterSeconds);
        progress.WriteLine($"Tasks: {ShortCalls} short calls with and without the extension, {BuildTasks} build tasks cancelled...");
        for (var i = 1; i <= ShortCalls; i++)
        {
            var plain = await server.CallTaskAsync("dotnet_workspace", Arguments(("action", "status")), cancellationToken, declareExtension: false);
            var declared = await server.CallTaskAsync("dotnet_workspace", Arguments(("action", "status")), cancellationToken);
            if (declared.TaskId is not null)
            {
                Failures.Add($"status call {i}: became a task before the threshold");
                return;
            }

            var extra = declared.Elapsed - plain.Elapsed;
            ShortCallOverhead.Add($"status call {i} ({declared.Elapsed.TotalMilliseconds:0} ms against {plain.Elapsed.TotalMilliseconds:0} ms)", extra > TimeSpan.Zero ? extra : TimeSpan.Zero);
        }

        for (var i = 1; i <= BuildTasks; i++)
        {
            string? id = null;
            var waited = Stopwatch.StartNew();
            while (id is null)
            {
                // Refused while the previous build's process stops: untimed, until it has.
                var created = await server.CallTaskAsync("dotnet_build", new(), cancellationToken);
                if (created.TaskId is { } taskId)
                {
                    var beyond = created.Elapsed - threshold;
                    TaskCreation.Add($"build task {i} ({created.Elapsed.TotalMilliseconds:0} ms)", beyond > TimeSpan.Zero ? beyond : TimeSpan.Zero);
                    id = taskId;
                }
                else if (!IsBusy(created.Text) || waited.Elapsed > TimeSpan.FromMinutes(2))
                {
                    Failures.Add($"build task {i}: no task: {FirstLine(created.Text)}");
                    return;
                }
                else
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                }
            }

            for (var poll = 1; poll <= 10; poll++)
            {
                var (_, elapsed) = await GetTaskAsync(id, cancellationToken);
                TaskGet.Add($"build task {i}, read {poll}", elapsed);
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }

            await server.RequestAsync("tasks/cancel", new() { ["taskId"] = id }, cancellationToken);
        }
    }

    // The conflict a build task gets while another task holds the workspace, or while the cancelled one is stopping.
    private static bool IsBusy(string text) =>
        text.Contains("is building", StringComparison.Ordinal) || text.Contains("is still stopping", StringComparison.Ordinal);

    private async Task<(string? Status, TimeSpan Elapsed)> GetTaskAsync(string id, CancellationToken cancellationToken)
    {
        var (result, elapsed) = await server.RequestAsync("tasks/get", new() { ["taskId"] = id }, cancellationToken);
        return ((string?)result?["status"], elapsed);
    }

    /// <summary>
    /// AC-53: servers started on the indexed workspace, each timed from its process start to its first
    /// dotnet_find_symbols answer, which must come from the index while the load runs.
    /// </summary>
    public async Task MeasureStartupAsync(Func<int, Task<FarolServer>> start, int starts, CancellationToken cancellationToken)
    {
        var query = corpus.SymbolQueries.FirstOrDefault(q => q.Tool == "dotnet_find_symbols");
        if (query is null)
        {
            Failures.Add("The corpus has no dotnet_find_symbols query to time the start with.");
            return;
        }

        progress.WriteLine($"Starts from the index: {starts}...");
        for (var attempt = 1; attempt <= starts; attempt++)
        {
            await using var restarted = await start(attempt);
            var answer = await restarted.CallAsync(query.Tool, query.Arguments.ToDictionary(a => a.Key, a => (object?)a.Value), cancellationToken);
            var elapsed = restarted.SinceStart;
            if (answer.IsError || !answer.Text.StartsWith("from the index written ", StringComparison.Ordinal))
            {
                Failures.Add($"Start {attempt}: the first {query.Label} did not answer from the index: {FirstLine(answer.Text)}");
                continue;
            }

            Startup.Add($"start {attempt}, {query.Label}", elapsed);
        }
    }

    /// <summary>Spec 006, AC-128: a server started on the workspace, timed from its process start to its first rename preview.</summary>
    public async Task MeasureFirstRenameAsync(Func<Task<FarolServer>> start, CancellationToken cancellationToken)
    {
        progress.WriteLine("Start to the first rename preview...");
        await using var restarted = await start();
        var answer = await restarted.CallAsync("dotnet_rename", Rename(corpus.Renames[0]), cancellationToken);
        FirstRename = restarted.SinceStart;
        if (answer.IsError || IsAmbiguous(answer.Text))
        {
            Failures.Add($"First rename of {corpus.Renames[0]}: {FirstLine(answer.Text)}");
        }
    }

    /// <summary>Spec 006: the symbol queries on a server over HTTP, as warm as the stdio one was.</summary>
    public async Task MeasureHttpAsync(Func<Task<FarolServer>> stdio, Func<Task<FarolServer>> http, CancellationToken cancellationToken)
    {
        // Not against this run's first server: it wrote the index, and the queries take other times on one that found it.
        var baseline = await QueriesOfAsync("stdio, on the indexed workspace", stdio, cancellationToken);
        var overHttp = await QueriesOfAsync("HTTP", http, cancellationToken);
        StdioQueries = baseline.P95;
        HttpQueries = new(HttpQueries.Name, baseline.P95 + HttpAllowance);
        foreach (var sample in overHttp.Samples)
        {
            HttpQueries.Add(sample.Label, TimeSpan.FromMilliseconds(sample.Milliseconds));
        }
    }

    /// <summary>The p95 <see cref="HttpQueries"/> is held against, in milliseconds.</summary>
    public double StdioQueries { get; private set; }

    private async Task<Series> QueriesOfAsync(string transport, Func<Task<FarolServer>> start, CancellationToken cancellationToken)
    {
        progress.WriteLine($"The symbol queries over {transport}...");
        var clock = Stopwatch.StartNew();
        await using var restarted = await start();
        var run = new BenchmarkRun(corpus, repository, restarted, rounds, progress);
        await run.LoadAndQueryAsync(clock, cancellationToken);
        Failures.AddRange(run.Failures.Select(f => $"Over {transport}: {f}"));
        return run.SymbolQueries;
    }

    private static Dictionary<string, object?> Rename(string symbol)
    {
        // An id may end with its parameters: M:Namespace.Type.Member(System.Int32).
        var name = symbol.Split('(')[0];
        return Arguments(("symbol", symbol), ("newName", name[(name.LastIndexOf('.') + 1)..] + "Renamed"));
    }

    // An ambiguous name answers with candidates instead of the call meant to be timed: fast, and not an error.
    private static bool IsAmbiguous(string text) => text.Contains("Call again with the id", StringComparison.Ordinal);

    /// <summary>
    /// Waits until dotnet_workspace reports the background warm-up done: the targets are for a warm server, and on a
    /// small machine a call made meanwhile shares the processors with it.
    /// </summary>
    private async Task<TimeSpan> WaitForAsync(string line, string failure, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var status = await server.CallAsync("dotnet_workspace", Arguments(("action", "status")), cancellationToken);
            if (status.Text.Contains(line, StringComparison.Ordinal))
            {
                return clock.Elapsed;
            }

            if (status.IsError || clock.Elapsed > TimeSpan.FromMinutes(20))
            {
                Failures.Add($"{failure}: {status.Text}");
                return clock.Elapsed;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private async Task<TimeSpan> WaitForWarmUpAsync(CancellationToken cancellationToken)
    {
        const string Ready = "search indexes ready in ";
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var status = await server.CallAsync("dotnet_workspace", Arguments(("action", "status")), cancellationToken);
            var at = status.Text.IndexOf(Ready, StringComparison.Ordinal);
            if (at >= 0)
            {
                var seconds = status.Text.AsSpan(at + Ready.Length);
                return TimeSpan.FromSeconds(double.Parse(seconds[..seconds.IndexOf('s')], CultureInfo.InvariantCulture));
            }

            if (status.IsError || !status.Text.Contains("warm-up: building", StringComparison.Ordinal) || clock.Elapsed > TimeSpan.FromMinutes(15))
            {
                Failures.Add($"The server's background warm-up did not finish: {status.Text}");
                return clock.Elapsed;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    /// <summary>Applies the edit, times dotnet_check the way the plugin's hook calls it, then puts the file back.</summary>
    private async Task TimeEditAsync(SourceEdit edit, bool analyzers, CancellationToken cancellationToken, bool timed = true)
    {
        var path = Path.Combine(repository, edit.Path);
        var original = await File.ReadAllBytesAsync(path, cancellationToken);
        var encoding = DetectEncoding(original);
        var text = encoding.GetString(original.AsSpan(encoding.Preamble.Length));
        var at = text.IndexOf(edit.Find, StringComparison.Ordinal);
        if (at < 0 || text.IndexOf(edit.Find, at + 1, StringComparison.Ordinal) >= 0)
        {
            Failures.Add($"Edit of {edit.Path}: the text to find must occur exactly once.");
            return;
        }

        var edited = string.Concat(text.AsSpan(0, at), edit.Replace, text.AsSpan(at + edit.Find.Length));
        try
        {
            await File.WriteAllBytesAsync(path, [.. encoding.Preamble, .. encoding.GetBytes(edited)], cancellationToken);
            await CallAsync("dotnet_check", new() { ["edited"] = edit.Path, ["analyzers"] = analyzers }, $"{edit.Kind} edit of {edit.Path}", !timed ? null : analyzers ? CheckWithAnalyzers : Check, cancellationToken);
        }
        finally
        {
            await File.WriteAllBytesAsync(path, original, CancellationToken.None);
        }

        // Back to the loaded state, untimed, so each edit is measured alone.
        await CallAsync("dotnet_check", Arguments(("edited", edit.Path)), $"revert {edit.Path}", series: null, cancellationToken);
    }

    private async Task CallAsync(string tool, Dictionary<string, object?> arguments, string label, Series? series, CancellationToken cancellationToken)
    {
        var answer = await server.CallAsync(tool, arguments, cancellationToken);
        if (answer.IsError)
        {
            Failures.Add($"{label}: {FirstLine(answer.Text)}");
            return;
        }

        if (IsAmbiguous(answer.Text))
        {
            Failures.Add($"{label}: the name is ambiguous; name the symbol by its id in the corpus file.");
            return;
        }

        series?.Add(label, answer.Elapsed);

        // What the analyzers took, as the answer says it, for reading a slow check in the log.
        if (series == CheckWithAnalyzers && answer.Text.Split('\n').FirstOrDefault(l => l.Contains("analyzer", StringComparison.OrdinalIgnoreCase)) is { } line)
        {
            progress.WriteLine($"  {label}: {answer.Elapsed.TotalMilliseconds:N0} ms; {line.Trim()}");
        }
    }

    private static Dictionary<string, object?> Arguments(params (string Name, string Value)[] arguments) =>
        arguments.ToDictionary(a => a.Name, a => (object?)a.Value);

    private static UTF8Encoding DetectEncoding(byte[] bytes) =>
        bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true) : new UTF8Encoding(false);

    private static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();
}
