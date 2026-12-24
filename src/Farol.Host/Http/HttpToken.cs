using System.Buffers.Text;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Farol.Host.Http;

/// <summary>
/// The token Farol generates on its first start over HTTP, in a file that only the user can read. Later starts reuse it;
/// deleting the file rotates it (spec 006, AC-146).
/// </summary>
internal static class HttpToken
{
    public static string PathIn(string directory) => Path.Combine(directory, "token");

    public static string ReadOrCreate(string directory)
    {
        var path = PathIn(directory);
        try
        {
            Directory.CreateDirectory(directory);
            if (!File.Exists(path))
            {
                Create(path);
            }

            // A file restored from a backup or written by hand may be open to others.
            Protect(path);
            var token = File.ReadAllText(path).Trim();
            HttpOptions.Check(token, $"The token in {path}");
            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StartupException($"Farol cannot keep its HTTP token in {path}: {ex.Message} Fix that, or set the token in Farol__HttpToken.");
        }
    }

    /// <summary>Written whole under another name first: two servers that start at once end up with one token.</summary>
    private static void Create(string path)
    {
        var draft = $"{path}.{Guid.NewGuid():N}";
        try
        {
            using (var stream = OpenPrivate(draft))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));
            }

            File.Move(draft, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // The other server's came first.
        }
        finally
        {
            File.Delete(draft);
        }
    }

    /// <summary>A new file no other user could open, not even while it is empty.</summary>
    private static FileStream OpenPrivate(string path) => OperatingSystem.IsWindows()
        ? new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, UserOnly())
        : new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });

    private static void Protect(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            new FileInfo(path).SetAccessControl(UserOnly());
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity UserOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
