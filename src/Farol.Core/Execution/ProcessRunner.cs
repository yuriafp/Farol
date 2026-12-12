using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Farol.Core.Execution;

public sealed record ProcessSpec(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, TimeSpan Timeout)
{
    /// <summary>Extra environment variables for the child process.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Receives each line of standard output as it arrives, e.g. to report progress. Must not throw.</summary>
    public Action<string>? OnOutputLine { get; init; }
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Elapsed, bool TimedOut);

/// <summary>
/// Runs external tools (dotnet, msbuild, vswhere, vstest). The local implementation starts child
/// processes; a server host can swap in a sandboxed runner without touching the callers.
/// </summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken);
}

public sealed class LocalProcessRunner : IProcessRunner
{
    /// <summary>
    /// The most characters kept of each stream: past it, the start and the end are kept and the lines in between are
    /// counted, so a runaway tool cannot fill the server's memory.
    /// </summary>
    public const int MaxOutputChars = 4_000_000;

    public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var startInfo = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Under stdio our stdin/stdout carry MCP traffic: children must never inherit either.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in spec.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // MSBuild node reuse leaves processes behind that lock files in the user's repository.
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";

        // Tool output reaches agents in English whatever the machine's language (dotnet CLI, MSBuild.exe).
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        startInfo.Environment["VSLANG"] = "1033";
        foreach (var (name, value) in spec.Environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        var stdout = new CappedOutput(MaxOutputChars);
        var stderr = new CappedOutput(MaxOutputChars);
        var stdoutGate = new Lock();
        var stderrGate = new Lock();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stdoutGate)
                {
                    stdout.Add(e.Data);
                }

                spec.OnOutputLine?.Invoke(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stderrGate)
                {
                    stderr.Add(e.Data);
                }
            }
        };

        var stopwatch = Stopwatch.StartNew();
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(spec.Timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // It exited on its own meanwhile, or a child could not be stopped: wait for what is left.
            }

            await process.WaitForExitAsync(CancellationToken.None);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            timedOut = true;
        }

        lock (stdoutGate)
        {
            lock (stderrGate)
            {
                return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString(), stopwatch.Elapsed, timedOut);
            }
        }
    }
}

/// <summary>A stream's lines, up to a size: past it, the first half and the last half are kept.</summary>
internal sealed class CappedOutput(int maxChars)
{
    private readonly StringBuilder _head = new();
    private readonly Queue<string> _tail = new();
    private bool _headFull;
    private int _tailChars;
    private long _leftOut;

    public void Add(string line)
    {
        var half = maxChars / 2;
        if (line.Length > half)
        {
            line = line[..half];
        }

        if (!_headFull && _head.Length + line.Length + 1 <= half)
        {
            _head.AppendLine(line);
            return;
        }

        _headFull = true;
        _tail.Enqueue(line);
        _tailChars += line.Length + 1;
        while (_tailChars > half && _tail.Count > 1)
        {
            _tailChars -= _tail.Dequeue().Length + 1;
            _leftOut++;
        }
    }

    public override string ToString()
    {
        var text = new StringBuilder(_head.Length + _tailChars + 64).Append(_head);
        if (_leftOut > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"[... {_leftOut} lines of output left out ...]").AppendLine();
        }

        foreach (var line in _tail)
        {
            text.AppendLine(line);
        }

        return text.ToString();
    }
}
