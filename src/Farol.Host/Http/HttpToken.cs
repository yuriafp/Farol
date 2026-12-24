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
            CreateDirectory(directory);
            if (!File.Exists(path))
            {
                Create(path);
            }

            if (OperatingSystem.IsWindows())
            {
                CheckOwner(path);
            }

            // A file restored from a backup or written by hand may be open to others.
            Protect(path);
            var token = File.ReadAllText(path).Trim();
            HttpOptions.Check(token, $"The token in {path}");
            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or PrivilegeNotHeldException)
        {
            throw new StartupException($"Farol cannot keep its HTTP token in {path}: {ex.Message} Fix that, or set the token in Farol__HttpToken.");
        }
    }

    /// <summary>
    /// Takes a configured token out of the environment, however its variable was written: builds and tests inherit it, run
    /// the repository's code, and have no use for it.
    /// </summary>
    public static void ForgetEnvironment()
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().ToList())
        {
            var key = name.Replace("__", ":", StringComparison.Ordinal);
            if (EnvironmentPrefixes.Any(p => key.Equals($"{p}{HostConfiguration.Section}:HttpToken", StringComparison.OrdinalIgnoreCase)))
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    // What the host's configuration reads variables with.
    private static readonly string[] EnvironmentPrefixes = ["", "DOTNET_", "ASPNETCORE_"];

    /// <summary>The directory, open to the user only when Farol is the one to create it.</summary>
    public static void CreateDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        if (Path.GetDirectoryName(directory) is { Length: > 0 } parent)
        {
            Directory.CreateDirectory(parent);
        }

        if (OperatingSystem.IsWindows())
        {
            new DirectoryInfo(directory).Create(UserOnlyDirectory());
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// Refuses a token file that another user put there first: its owner can always read it again. Elsewhere, only the
    /// owner can change a file's mode, so <see cref="Protect"/> fails.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void CheckOwner(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = (SecurityIdentifier?)new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));

        // An elevated process may leave its files to the administrators.
        if (owner != identity.User && owner != identity.Owner && owner?.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) != true)
        {
            throw new StartupException(
                $"{path} belongs to another user, who could read the token, or is on a drive that does not say whose it is. " +
                "Delete it, or choose another Farol:HttpDirectory, on a local drive.");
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
    private static DirectorySecurity UserOnlyDirectory()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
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
