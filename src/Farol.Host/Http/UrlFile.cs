using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Farol.Host.Http;

/// <summary>
/// <c>&lt;port&gt;.url</c>: where a running server answers, on its first line, and its process id on the second, for whoever
/// started it with <c>--http-port 0</c> (spec 006, AC-147). It never holds the token.
/// </summary>
internal sealed class UrlFile : IDisposable
{
    private readonly string _path;

    private UrlFile(string path) => _path = path;

    public static UrlFile Write(string directory, int port, string url)
    {
        var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{port}.url"));
        try
        {
            Directory.CreateDirectory(directory);
            RemoveStale(directory);
            File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"{url}\n{Environment.ProcessId}\n"));
            return new UrlFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StartupException($"Farol cannot write {path}: {ex.Message}");
        }
    }

    public void Dispose() => TryDelete(_path);

    /// <summary>Removes the files of servers that did not stop by themselves.</summary>
    private static void RemoveStale(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.url"))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // Being written, or gone.
            }

            if (lines.Length >= 2 && int.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && !Runs(id, File.GetLastWriteTime(file)))
            {
                TryDelete(file);
            }
        }
    }

    /// <summary>Whether the process that wrote the file still runs: one that started later only reuses its id.</summary>
    private static bool Runs(int id, DateTime written)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.StartTime <= written.AddSeconds(2); // File systems round times.
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true; // Another user's process: it runs, and cannot be asked more.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
