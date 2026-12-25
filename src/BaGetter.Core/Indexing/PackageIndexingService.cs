using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using NuGet.Packaging;
using Serilog;

namespace BaGetter.Core;

public class PackageIndexingService(
    IPackageDatabase packages,
    IPackageStorageService storage,
    IPackageDeletionService packageDeletionService,
    ISearchIndexer search,
    SystemTime time,
    IOptionsSnapshot<BaGetterOptions> options,
    IOptionsSnapshot<RetentionOptions> retentionOptions,
    ILogger logger)
    : IPackageIndexingService
{
    public Task<PackageIndexingResult> IndexAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        return IndexAsync(stream, null, cancellationToken);
    }

    public async Task<PackageIndexingResult> IndexAsync(Stream packageStream, string cacheFeedUrl = null, CancellationToken cancellationToken = default)
    {
        // Try to extract all the necessary information from the package.
        Package package;
        using var content = new ExtractedContent();

        try
        {
            using var packageReader = new PackageArchiveReader(packageStream, leaveStreamOpen: true);
            package = packageReader.GetPackageMetadata();
            package.CachedFrom = cacheFeedUrl;
            package.Published = time.UtcNow;

            using var nuspec = await packageReader.GetNuspecAsync(cancellationToken);
            content.Nuspec = await nuspec.AsTemporaryFileStreamAsync(cancellationToken);

            if (package.HasReadme)
            {
                using var readme = await packageReader.GetReadmeAsync(cancellationToken);
                content.Readme = await readme.AsTemporaryFileStreamAsync(cancellationToken);
            }

            if (package.HasEmbeddedIcon)
            {
                using var icon = await packageReader.GetIconAsync(cancellationToken);
                content.Icon = await icon.AsTemporaryFileStreamAsync(cancellationToken);
            }
        }
        catch (Exception e)
        {
            logger.InterpolatedError(e, $"Uploaded package is invalid");

            return PackageIndexingResult.InvalidPackage;
        }

        // The Git tree, not the request's potentially stale DbContext, decides duplicates.
        // Publication also reconciles the index, including any intervening remote commits.
        if (storage is IAtomicPackageStorageService { Enabled: true } atomic)
        {
            packageStream.Position = 0;
            var published = await atomic.PublishAsync(
                package, packageStream, content.Nuspec, content.Readme, content.Icon, cancellationToken);
            return published switch
            {
                StoragePutResult.Success => PackageIndexingResult.Success,
                StoragePutResult.AlreadyExists => PackageIndexingResult.PackageAlreadyExists,
                _ => PackageIndexingResult.InvalidPackage,
            };
        }

        // The package is well-formed. Ensure this is a new package.
        if (await packages.ExistsAsync(package.Id, package.Version, cancellationToken))
        {
            if (options.Value.AllowPackageOverwrites == PackageOverwriteAllowed.False ||
                (options.Value.AllowPackageOverwrites == PackageOverwriteAllowed.PrereleaseOnly && !package.IsPrerelease))
            {
                return PackageIndexingResult.PackageAlreadyExists;
            }

            await packages.HardDeletePackageAsync(package.Id, package.Version, cancellationToken);
            await storage.DeleteAsync(package.Id, package.Version, cancellationToken);
        }

        // TODO: Add more package validations
        // TODO: Call PackageArchiveReader.ValidatePackageEntriesAsync
        logger.InterpolatedInformation(
            $"Validated package {new { PackageId = package.Id }} {new { PackageVersion = package.NormalizedVersionString }}, persisting content to storage...");

        try
        {
            packageStream.Position = 0;

            await storage.SavePackageContentAsync(
                package,
                packageStream,
                content.Nuspec,
                content.Readme,
                content.Icon,
                cancellationToken);
        }
        catch (Exception e)
        {
            // This may happen due to concurrent pushes.
            // TODO: Make IPackageStorageService.SavePackageContentAsync return a result enum so this
            // can be properly handled.
            logger.InterpolatedError(
                e,
                $"Failed to persist package {new { PackageId = package.Id }} {new { PackageVersion = package.NormalizedVersionString }} content to storage");

            throw;
        }

        logger.InterpolatedInformation(
            $"Persisted package {new { Id = package.Id }} {new { Version = package.NormalizedVersionString }} content to storage, saving metadata to database...");

        var result = await packages.AddAsync(package, cancellationToken);
        if (result == PackageAddResult.PackageAlreadyExists)
        {
            logger.InterpolatedWarning(
                $"Package {new { Id = package.Id }} {new { Version = package.NormalizedVersionString }} metadata already exists in database");

            return PackageIndexingResult.PackageAlreadyExists;
        }

        if (result != PackageAddResult.Success)
        {
            logger.InterpolatedError($"Unknown {nameof(PackageAddResult)} value: {new { PackageAddResult = result }}");

            throw new InvalidOperationException($"Unknown {nameof(PackageAddResult)} value: {result}");
        }

        logger.InterpolatedInformation(
            $"Successfully persisted package {new { Id = package.Id }} {new { Version = package.NormalizedVersionString }} metadata to database. Indexing in search...");

        await search.IndexAsync(package, cancellationToken);

        if (retentionOptions.Value.MaxMajorVersions.HasValue)
        {
            try
            {
                logger.InterpolatedInformation(
                    $"Deleting older packages for package {new { PackageId = package.Id }} {new { PackageVersion = package.NormalizedVersionString }}");

                var deleted = await packageDeletionService.DeleteOldVersionsAsync(
                    package,
                    retentionOptions.Value.MaxMajorVersions,
                    retentionOptions.Value.MaxMinorVersions,
                    retentionOptions.Value.MaxPatchVersions,
                    retentionOptions.Value.MaxPrereleaseVersions,
                    cancellationToken);
                if (deleted > 0)
                {
                    logger.InterpolatedInformation(
                        $"Deleted {new { Packages = deleted }} older packages for package {new { PackageId = package.Id }} {new { PackageVersion = package.NormalizedVersionString }}");
                }
            }
            catch (Exception e)
            {
                logger.InterpolatedError(
                    e,
                    $"Failed to cleanup older versions of package {new { PackageId = package.Id }} {new { PackageVersion = package.NormalizedVersionString }}");
            }
        }

        logger.InterpolatedInformation(
            $"Successfully indexed package {new { Id = package.Id }} {new { Version = package.NormalizedVersionString }} in search");

        return PackageIndexingResult.Success;
    }

    private sealed class ExtractedContent : IDisposable
    {
        public Stream Nuspec { get; set; }
        public Stream Readme { get; set; }
        public Stream Icon { get; set; }

        public void Dispose()
        {
            Nuspec?.Dispose();
            Readme?.Dispose();
            Icon?.Dispose();
        }
    }
}
