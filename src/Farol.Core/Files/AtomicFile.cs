using System.Text;

namespace Farol.Core.Files;

/// <summary>
/// Writes through a temporary file in the same directory, then renames it over the target: compilers, editors and
/// file watchers see the old content or the new one, never a partial file.
/// </summary>
public static class AtomicFile
{
    public static Task WriteAllTextAsync(string path, string content, Encoding encoding, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(encoding);
        return WriteAsync(path, temporary => File.WriteAllTextAsync(temporary, content, encoding, cancellationToken));
    }

    /// <summary>As <see cref="WriteAllTextAsync"/>, with the exact bytes.</summary>
    public static Task WriteAllBytesAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        return WriteAsync(path, temporary => File.WriteAllBytesAsync(temporary, content, cancellationToken));
    }

    private static async Task WriteAsync(string path, Func<string, Task> write)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await write(temporary);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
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
            // The original failure matters more than a leftover temporary file.
        }
    }
}
