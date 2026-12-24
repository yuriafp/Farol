using System.Diagnostics;
using Farol.Benchmarks;

// Times Farol on a pinned open-source solution against the performance targets of spec 001 (AC-35) and spec 002
// (AC-53 startup from the index, AC-59 dotnet_check with analyzers), and spec 006 (AC-128 dotnet_rename previews, AC-149 calls over HTTP).
// Usage: Farol.Benchmarks --corpus benchmarks/corpora/<name>.json --repo <checkout of its commit, restored>
//        [--host <Farol.Host.dll>] [--out <directory>] [--rounds <n>]
// Exit code: 0 every target met or a known miss within its limit, 1 another target missed or a call failed, 2 bad arguments or setup.

var options = Options.Parse(args);
if (options is null)
{
    await Console.Error.WriteLineAsync("Usage: Farol.Benchmarks --corpus <corpus.json> --repo <checkout> [--host <Farol.Host.dll>] [--out <dir>] [--rounds <n>]");
    return 2;
}

var corpus = Corpus.Load(options.CorpusPath);
var head = Git.Head(options.Repository);
if (!head.StartsWith(corpus.Commit, StringComparison.OrdinalIgnoreCase))
{
    await Console.Error.WriteLineAsync($"{options.Repository} is at {head}, but {Path.GetFileName(options.CorpusPath)} names {corpus.Commit}: the queries only fit that commit.");
    return 2;
}

if (!File.Exists(options.Host))
{
    await Console.Error.WriteLineAsync($"No Farol host at {options.Host}: build src/Farol.Host first, or pass --host.");
    return 2;
}

var size = CorpusSize.Measure(options.Repository);
Directory.CreateDirectory(options.Output);
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};

Console.WriteLine($"{corpus.Name}: {size.Lines:N0} lines in {size.Files:N0} files; server log in {options.Output}");
// Spike: which part of a slow call over HTTP is a collection.
var run = new BenchmarkRun(corpus, options.Repository, null!, options.Rounds, Console.Out);
var step = 0;
foreach (var name in Environment.GetEnvironmentVariable("SPIKE")!.Split(' '))
{
    var parts = name.Split('+');
    var log = Path.Combine(options.Output, $"{step++}-{name.Replace("+", "-", StringComparison.Ordinal)}.log");
    Environment.SetEnvironmentVariable("DOTNET_gcConcurrent", parts.Contains("noconc") ? "0" : null);
    Environment.SetEnvironmentVariable("DOTNET_GCgen0size", parts.Contains("gen0") ? "0x10000000" : null);
    Environment.SetEnvironmentVariable("SPIKE_CLASSIC", parts.Contains("classic") ? "1" : null);
    var series = await run.QueriesOfAsync(name, () => parts[0] == "http"
        ? FarolServer.StartHttpAsync(options.Host, options.Repository, corpus.Workspace, log, cancel.Token)
        : FarolServer.StartAsync(options.Host, options.Repository, corpus.Workspace, log, cancel.Token), cancel.Token);
    Console.WriteLine($"SPIKE {name} p95 {series.P95:F1} [{string.Join(' ', series.Samples.Select(s => $"{s.Milliseconds:F0}"))}]");
}

run.Failures.ForEach(Console.WriteLine);
return 0;
