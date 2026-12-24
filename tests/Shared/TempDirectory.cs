namespace Farol.Testing;

/// <summary>An empty directory of the test's own, deleted with it.</summary>
public sealed class TempDirectory : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("farol-test-").FullName;

    public string PathOf(string name) => Path.Combine(_root, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Left to the system's own cleanup.
        }
    }
}
