using Farol.Core;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Farol.Engine.Packages;

/// <summary>A version to move to, extracted on disk, and what to say about it.</summary>
public sealed record ChosenPackage(NuGetVersion Version, string Folder, IReadOnlyList<string> Notes);

/// <summary>Finds the version an upgrade moves to: the one asked for, or the newest stable one every target framework accepts.</summary>
public static class PackageChoice
{
    // Versions to open before giving up. The feed's dependency groups leave out most of those that do not fit.
    private const int MaxOpened = 8;

    public static async Task<ChosenPackage> ChooseAsync(PackageFeeds feeds, NuGetContext context, string id, string? version, NuGetVersion installed, IReadOnlyList<NuGetFramework> frameworks, string projectDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feeds);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frameworks);
        if (!string.IsNullOrWhiteSpace(version))
        {
            if (!NuGetVersion.TryParse(version.Trim(), out var exact))
            {
                throw new FarolException(ErrorCodes.InvalidArgument, $"'{version}' is not a package version.", "Pass an exact version such as 13.0.3; ranges are not accepted.");
            }

            var (folder, problems) = await LocateAsync(feeds, context, new PackageIdentity(id, exact), projectDirectory, cancellationToken);
            if (folder is null)
            {
                throw new FarolException(
                    ErrorCodes.PackageNotAvailable,
                    $"{id} {exact.ToNormalizedString()} is {(feeds.Offline ? "not in the local NuGet caches, and Farol runs with --offline" : "neither in the local NuGet caches nor on the feeds")}.{Problems(problems)}",
                    feeds.Offline ? $"Versions there: {Listed(context, id)}." : "Check the version, or leave it out for the newest one.");
            }

            var refusing = frameworks.Where(f => !Supports(folder, f)).Select(f => f.GetShortFolderName()).ToList();
            return new ChosenPackage(exact, folder, refusing.Count == 0 ? [] : [$"{id} {exact.ToNormalizedString()} has nothing for {string.Join(", ", refusing)}: the restore will fail or warn there"]);
        }

        IReadOnlyList<(NuGetVersion Version, IReadOnlyList<NuGetFramework> Groups)> candidates;
        IReadOnlyList<string> met = [];
        if (feeds.Offline)
        {
            candidates = [.. context.InstalledVersions(id).Select(v => (v, (IReadOnlyList<NuGetFramework>)[]))];
        }
        else
        {
            (candidates, met) = await feeds.VersionsAsync(context, id, cancellationToken);
        }

        if (candidates.Count == 0)
        {
            throw new FarolException(
                feeds.Offline ? ErrorCodes.PackageNotAvailable : ErrorCodes.SymbolNotFound,
                feeds.Offline ? $"No version of {id} is in the local NuGet caches, and Farol runs with --offline." : $"No package {id} was found on the feeds.{Problems(met)}",
                feeds.Offline ? "Restore a project that uses the version you want, or start Farol without --offline." : "Check the ID; dotnet_packages lists the packages the workspace uses.");
        }

        var opened = 0;
        NuGetVersion? newest = null;
        var unread = new List<string>();
        foreach (var (candidate, groups) in candidates.Where(c => !c.Version.IsPrerelease && c.Version >= installed).OrderByDescending(c => c.Version))
        {
            newest ??= candidate;
            if (groups.Count > 0 && !frameworks.All(f => NuGetFrameworkUtility.GetNearest(groups, f, g => g) is not null))
            {
                continue;
            }

            if (++opened > MaxOpened)
            {
                break;
            }

            var (folder, problems) = await LocateAsync(feeds, context, new PackageIdentity(id, candidate), projectDirectory, cancellationToken);
            if (folder is null)
            {
                unread.Add($"{candidate.ToNormalizedString()} could not be downloaded, so it was passed over{Problems(problems)}");
            }
            else if (frameworks.All(f => Supports(folder, f)))
            {
                return new ChosenPackage(candidate, folder, candidate == newest || unread.Count > 0 ? unread : [$"{newest.ToNormalizedString()} is newer, but does not support {string.Join(", ", frameworks.Select(f => f.GetShortFolderName()))}"]);
            }
        }

        // An upgrade never goes down by itself.
        if ((await LocateAsync(feeds, context, new PackageIdentity(id, installed), projectDirectory, cancellationToken)).Folder is { } current)
        {
            string[] none = [$"no stable version above {installed.ToNormalizedString()} supports {string.Join(", ", frameworks.Select(f => f.GetShortFolderName()))}: pass version for another one"];
            return new ChosenPackage(installed, current, [.. none, .. unread]);
        }

        throw new FarolException(
            ErrorCodes.PackageNotAvailable,
            $"No stable version of {id} {(feeds.Offline ? "in the local NuGet caches" : "among the newest")} supports {string.Join(", ", frameworks.Select(f => f.GetShortFolderName()))}.{Problems([.. met, .. unread])}",
            "Pass version to choose one.");
    }

    /// <summary>Whether a project of the framework can use the package: some of its assemblies, or its dependencies, are for it.</summary>
    public static bool Supports(string folder, NuGetFramework framework)
    {
        using var reader = new PackageFolderReader(folder);
        var assemblies = reader.GetLibItems().Concat(reader.GetItems("ref")).Select(g => g.TargetFramework).Distinct().ToList();
        var groups = assemblies.Count > 0 ? assemblies : [.. reader.NuspecReader.GetDependencyGroups().Select(g => g.TargetFramework)];
        return groups.Count == 0 || NuGetFrameworkUtility.GetNearest(groups, framework, g => g) is not null;
    }

    public static async Task<(string? Folder, IReadOnlyList<string> Problems)> LocateAsync(PackageFeeds feeds, NuGetContext context, PackageIdentity identity, string projectDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feeds);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(identity);
        if ((context.FindInstalled(identity.Id, identity.Version) ?? context.FindInRepository(projectDirectory, identity)) is { } folder)
        {
            return (folder, []);
        }

        var (downloaded, _, problems) = await feeds.DownloadAsync(context, identity, cancellationToken);
        return (downloaded, problems);
    }

    private static string Listed(NuGetContext context, string id) =>
        context.InstalledVersions(id) is { Count: > 0 } versions ? string.Join(", ", versions.OrderDescending().Take(10).Select(v => v.ToNormalizedString())) : "none";

    private static string Problems(IReadOnlyList<string> problems) => problems.Count == 0 ? string.Empty : $" ({string.Join("; ", problems)})";
}
