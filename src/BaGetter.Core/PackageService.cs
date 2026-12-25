using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Serilog;

namespace BaGetter.Core;

public class PackageService(
    IPackageDatabase db,
    IUpstreamClient upstream,
    IPackageIndexingService indexer,
    IEnumerable<IPackageStorageSynchronizer> storageSynchronizers,
    ILogger logger)
    : IPackageService
{
    public async Task<IReadOnlyList<NuGetVersion>> FindPackageVersionsAsync(
        string id,
        CancellationToken cancellationToken)
    {
        await SyncPackageListAsync(id, cancellationToken);

        var upstreamVersions = await upstream.ListPackageVersionsAsync(id, cancellationToken);

        // Merge the local package versions into the upstream package versions.
        var localPackages = await db.FindAsync(id, includeUnlisted: true, cancellationToken);
        var localVersions = localPackages.Select(p => p.Version);

        if (!upstreamVersions.Any()) return localVersions.ToList();
        if (!localPackages.Any()) return upstreamVersions;

        return upstreamVersions.Concat(localVersions).Distinct().ToList();
    }

    public async Task<IReadOnlyList<Package>> FindPackagesAsync(string id, CancellationToken cancellationToken)
    {
        await SyncPackageListAsync(id, cancellationToken);

        var upstreamPackages = await upstream.ListPackagesAsync(id, cancellationToken);

        var localPackages = await db.FindAsync(id, includeUnlisted: true, cancellationToken);

        if (!upstreamPackages.Any()) return localPackages;
        if (!localPackages.Any()) return upstreamPackages;

        // Merge the local packages into the upstream packages.
        var result = upstreamPackages.ToDictionary(p => p.Version);
        var local = localPackages.ToDictionary(p => p.Version);

        foreach (var localPackage in local)
        {
            result[localPackage.Key] = localPackage.Value;
        }

        return result.Values.ToList();
    }

    public async Task<Package> FindPackageOrNullAsync(
        string id,
        NuGetVersion version,
        CancellationToken cancellationToken)
    {
        if (!await MirrorAsync(id, version, cancellationToken))
        {
            return null;
        }

        return await db.FindOrNullAsync(id, version, includeUnlisted: true, cancellationToken);
    }

    public async Task<bool> ExistsAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        return await MirrorAsync(id, version, cancellationToken);
    }

    public async Task AddDownloadAsync(string packageId, NuGetVersion version, CancellationToken cancellationToken)
    {
        await db.AddDownloadAsync(packageId, version, cancellationToken);
    }

    /// <summary>
    /// Index the package from an upstream if it does not exist locally.
    /// </summary>
    /// <param name="id">The package ID to index from an upstream.</param>
    /// <param name="version">The package version to index from an upstream.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>True if the package exists locally or was indexed from an upstream source.</returns>
    private async Task<bool> MirrorAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        await SyncAsync(cancellationToken);

        if (await db.ExistsAsync(id, version, cancellationToken))
        {
            return true;
        }

        foreach (var storageSynchronizer in storageSynchronizers)
        {
            logger.InterpolatedInformation(
                $"Package {new { PackageId = id }} {new { PackageVersion = version }} does not exist locally. Checking storage synchronizer {new { Synchronizer = storageSynchronizer.GetType().Name }}...");

            try
            {
                if (await storageSynchronizer.TrySyncPackageAsync(id, version, cancellationToken))
                {
                    logger.InterpolatedInformation(
                        $"Finished indexing package {new { PackageId = id }} {new { PackageVersion = version }} from storage synchronizer {new { Synchronizer = storageSynchronizer.GetType().Name }}");

                    return true;
                }
            }
            catch (Exception e)
            {
                logger.InterpolatedError(
                    e,
                    $"Failed to index package {new { PackageId = id }} {new { PackageVersion = version }} from storage synchronizer {new { Synchronizer = storageSynchronizer.GetType().Name }}");
            }
        }

        var cacheFeedUrl = upstream.GetServiceIndexUrl();

        logger.InterpolatedInformation(
            $"Package {new { PackageId = id }} {new { PackageVersion = version }} does not exist locally. Checking upstream feed ({new { CacheFeedUrl = cacheFeedUrl }})...");

        try
        {
            using var packageStream = await upstream.DownloadPackageOrNullAsync(id, version, cancellationToken);
            if (packageStream == null)
            {
                logger.InterpolatedWarning(
                    $"Upstream feed does not have package {new { PackageId = id }} {new { PackageVersion = version }}");
                return false;
            }

            logger.InterpolatedInformation(
                $"Downloaded package {new { PackageId = id }} {new { PackageVersion = version }}, indexing...");

            var result = await indexer.IndexAsync(packageStream, cacheFeedUrl, cancellationToken);

            logger.InterpolatedInformation(
                $"Finished indexing package {new { PackageId = id }} {new { PackageVersion = version }} from upstream feed with result {new { Result = result }}");

            return result == PackageIndexingResult.Success;
        }
        catch (Exception e)
        {
            logger.InterpolatedError(
                e,
                $"Failed to index package {new { PackageId = id }} {new { PackageVersion = version }} from upstream");

            return false;
        }
    }

    private async Task SyncAsync(CancellationToken cancellationToken)
    {
        foreach (var storageSynchronizer in storageSynchronizers)
        {
            try
            {
                await storageSynchronizer.TrySyncAsync(cancellationToken);
            }
            catch (Exception e)
            {
                logger.InterpolatedError(
                    e,
                    $"Failed to refresh packages from storage synchronizer {new { Synchronizer = storageSynchronizer.GetType().Name }}");
            }
        }
    }

    private async Task SyncPackageListAsync(string id, CancellationToken cancellationToken)
    {
        foreach (var storageSynchronizer in storageSynchronizers)
        {
            try
            {
                await storageSynchronizer.TrySyncPackageListAsync(id, cancellationToken);
            }
            catch (Exception e)
            {
                logger.InterpolatedError(
                    e,
                    $"Failed to refresh package list {new { PackageId = id }} from storage synchronizer {new { Synchronizer = storageSynchronizer.GetType().Name }}");
            }
        }
    }
}
