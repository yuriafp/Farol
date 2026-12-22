namespace Farol.Engine.Conversion;

/// <summary>The Directory.* files above a project that MSBuild may import for it.</summary>
internal static class SharedBuildFiles
{
    private static readonly string[] Names = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    /// <summary>Those that exist, nearest first, none above <paramref name="root"/>.</summary>
    public static IEnumerable<string> Above(string projectFile, string root)
    {
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(projectFile)!); directory is not null; directory = directory.Parent)
        {
            foreach (var file in Names.Select(f => Path.Combine(directory.FullName, f)).Where(File.Exists))
            {
                yield return file;
            }

            if (directory.FullName.Equals(top, StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }
        }
    }
}
