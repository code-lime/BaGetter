using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using NuGet.Versioning;
using Serilog;

namespace BaGetter.Core;

public class PackageDeletionService(
    IPackageDatabase packages,
    IPackageStorageService storage,
    IOptionsSnapshot<BaGetterOptions> options,
    ILogger logger)
    : IPackageDeletionService
{
    public async Task<bool> TryDeletePackageAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        if (storage is IAtomicPackageStorageService { Enabled: true })
            throw new NotSupportedException("The incremental Git index does not support package deletion.");

        switch (options.Value.PackageDeletionBehavior)
        {
            case PackageDeletionBehavior.Unlist:
                return await TryUnlistPackageAsync(id, version, cancellationToken);

            case PackageDeletionBehavior.HardDelete:
                return await TryHardDeletePackageAsync(id, version, cancellationToken);

            default:
                throw new InvalidOperationException($"Unknown deletion behavior '{options.Value.PackageDeletionBehavior}'");
        }
    }

    private async Task<bool> TryUnlistPackageAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        logger.InterpolatedInformation($"Unlisting package {new { PackageId = id }} {new { PackageVersion = version }}...");

        if (!await packages.UnlistPackageAsync(id, version, cancellationToken))
        {
            logger.InterpolatedWarning($"Could not find package {new { PackageId = id }} {new { PackageVersion = version }}");

            return false;
        }

        logger.InterpolatedInformation($"Unlisted package {new { PackageId = id }} {new { PackageVersion = version }}");

        return true;
    }

    private async Task<bool> TryHardDeletePackageAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        logger.InterpolatedInformation(
            $"Hard deleting package {new { PackageId = id }} {new { PackageVersion = version }} from the database...");

        var found = await packages.HardDeletePackageAsync(id, version, cancellationToken);
        if (!found)
        {
            logger.InterpolatedWarning(
                $"Could not find package {new { PackageId = id }} {new { PackageVersion = version }} in the database");
        }

        // Delete the package from storage. This is necessary even if the package isn't
        // in the database to ensure that the storage is consistent with the database.
        logger.InterpolatedInformation(
            $"Hard deleting package {new { PackageId = id }} {new { PackageVersion = version }} from storage...");

        await storage.DeleteAsync(id, version, cancellationToken);

        logger.InterpolatedInformation(
            $"Hard deleted package {new { PackageId = id }} {new { PackageVersion = version }} from storage");

        return found;
    }

    private static List<NuGetVersion> GetValidVersions<S, T>(IEnumerable<NuGetVersion> versions, Func<NuGetVersion, S> getParent, Func<NuGetVersion,T> getSelector, int versionsToKeep)
            where S : IComparable<S>, IEquatable<S>
            where T : IComparable<T>, IEquatable<T>
    {
        var validVersions = versions
            // for each parent group
            .GroupBy(v => getParent(v))
            // get all versions by selector
            .SelectMany(g => g.Select(k => (parent: g.Key, selector: getSelector(k)))
                .Distinct()
                .OrderByDescending(k => k.selector)
                .Take(versionsToKeep))
            .ToList();
        return versions.Where(k => validVersions.Any(v => getParent(k).Equals(v.parent) && getSelector(k).Equals(v.selector))).ToList();
    }

    public async Task<int> DeleteOldVersionsAsync(Package package, uint? maxMajor, uint? maxMinor, uint? maxPatch, uint? maxPrerelease, CancellationToken cancellationToken)
    {
        if (storage is IAtomicPackageStorageService { Enabled: true })
            throw new NotSupportedException("The incremental Git index does not support retention.");

        // list all versions of the package
        var packageVersions = await packages.FindAsync(package.Id, includeUnlisted: true, cancellationToken);
        if (packageVersions is null || packageVersions.Count <= maxMajor) return 0;

        var goodVersions = new HashSet<NuGetVersion>();

        if (maxMajor.HasValue)
        {
            goodVersions = GetValidVersions(packageVersions.Select(t => t.Version), v => 0, v => v.Major, (int)maxMajor).ToHashSet();
        }
        else
        {
            goodVersions = packageVersions.Select(p => p.Version).ToHashSet();
        }

        if (maxMinor.HasValue)
        {
            goodVersions.IntersectWith(GetValidVersions(goodVersions, v => (v.Major), v => v.Minor, (int)maxMinor));
        }

        if (maxPatch.HasValue)
        {
            goodVersions.IntersectWith(GetValidVersions(goodVersions, v => (v.Major, v.Minor), v => v.Patch, (int)maxPatch));
        }

        if (maxPrerelease.HasValue)
        {
            var allPreReleaseValidVersions = GetValidPrereleaseVersions(packageVersions.Where(p => goodVersions.Contains(p.Version)).ToList(), maxPrerelease.Value);

            goodVersions.RemoveWhere(v => v.IsPrerelease);
            goodVersions.UnionWith(allPreReleaseValidVersions);
        }

        // sort by version and take everything except the last maxPackages
        var versionsToDelete = packageVersions.Where(p => !goodVersions.Contains(p.Version)).ToList();

        var deleted = 0;
        foreach (var version in versionsToDelete)
        {
            if (await TryHardDeletePackageAsync(package.Id, version.Version, cancellationToken)) deleted++;
        }
        return deleted;
    }

    /// <summary>
    /// Filters out prereleases that should be removed
    /// </summary>
    /// <param name="packages">All packages versions</param>
    /// <param name="maxPrereleaseVersions">Max numbers of prereleases</param>
    /// <returns>All prereleases that should be kept</returns>
    private HashSet<NuGetVersion> GetValidPrereleaseVersions
        (IReadOnlyList<Package> packages, uint maxPrereleaseVersions)
    {
        var preReleasesParentGroups = packages
            .Where(p => p.Version.IsPrerelease)
            .GroupBy(v => new { v.Version.Major, v.Version.Minor, v.Version.Patch });

        var preReleaseValidVersions = new HashSet<NuGetVersion>();

        foreach (var versions in preReleasesParentGroups)
        {
            var preReleasesSemVersions = versions
                .Select(p => p.Version)
                .Where(preRelease => preRelease.IsSemVer2)
                .ToHashSet();

            if (preReleasesSemVersions.Count > 0)
            {
                // this will give us 'alpha' or 'beta' etc
                var prereleaseTypes = preReleasesSemVersions
                    .Select(v => v.ReleaseLabels?.FirstOrDefault())
                    .Where(lb => lb is not null)
                    .Distinct();

                foreach (var preReleaseType in prereleaseTypes)
                {
                    var preReleaseVersions = preReleasesSemVersions
                        .Where(p =>
                            p.ReleaseLabels!.FirstOrDefault() == preReleaseType
                            && GetPreReleaseBuild(p) is not null).ToList();

                    preReleaseValidVersions.UnionWith(
                        GetValidVersions(preReleaseVersions,
                            v => (v.Major, v.Minor, v.Patch), v => GetPreReleaseBuild(v).Value, (int)maxPrereleaseVersions));
                }
            }

            preReleaseValidVersions.UnionWith(
                versions.Where(pr => !pr.Version.IsSemVer2).OrderByDescending(pr => pr.Published).Take((int)maxPrereleaseVersions).Select(x => x.Version).ToHashSet());
        }

        return preReleaseValidVersions;
    }

    /// <summary>
    /// Tries to get the version number of a pre-release build.<br/>
    /// If we have 1.1.1-alpha.1 , this will return 1 or <c>null</c> if not valid.
    /// </summary>
    /// <returns>The version as <c>int</c> or <c>null</c> if not found.</returns>
    private int? GetPreReleaseBuild(NuGetVersion nuGetVersion)
    {
        if (nuGetVersion.IsPrerelease && nuGetVersion.ReleaseLabels != null)
        {
            // Assuming the last part of the release label is the build number
            var lastLabel = nuGetVersion.ReleaseLabels.LastOrDefault();
            if (int.TryParse(lastLabel, out var buildNumber))
            {
                return buildNumber;
            }
            else
            {
                logger.InterpolatedWarning($"Could not parse build number from prerelease label {new { PrereleaseLabel = nuGetVersion }} - prerelease number is expected to be like 2.3.4-alpha.1 where 1 is prerelease");
            }
        }
        return null;
    }

}
