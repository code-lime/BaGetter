using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Serilog;

namespace BaGetter.Core;

public class PackageStorageService(IStorageService storage, ILogger logger) : IPackageStorageService, IAtomicPackageStorageService
{
    private const string PackagesPathPrefix = "packages";

    // See: https://github.com/NuGet/NuGetGallery/blob/73a5c54629056b25b3a59960373e8fef88abff36/src/NuGetGallery.Core/CoreConstants.cs#L19
    private const string PackageContentType = "binary/octet-stream";
    private const string NuspecContentType = "text/plain";
    private const string ReadmeContentType = "text/markdown";
    private const string IconContentType = "image/xyz";

    bool IAtomicPackageStorageService.Enabled => storage is IAtomicStorageService { Enabled: true };

    Task<T> IAtomicPackageStorageService.ReadSnapshotAsync<T>(
        Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        ((IAtomicStorageService)storage).ReadSnapshotAsync(read, cancellationToken);

    Task<StoragePutResult> IAtomicPackageStorageService.PublishAsync(
        Package package, Stream archive, Stream nuspec, Stream readme, Stream icon, CancellationToken cancellationToken)
    {
        var id = package.Id.ToLowerInvariant();
        var version = package.NormalizedVersionString.ToLowerInvariant();
        var files = new List<StorageFile>
        {
            new(PackagePath(id, version), archive, PackageContentType),
            new(NuspecPath(id, version), nuspec, NuspecContentType),
        };
        if (readme != null) files.Add(new(ReadmePath(id, version), readme, ReadmeContentType));
        if (icon != null) files.Add(new(IconPath(id, version), icon, IconContentType));
        return ((IAtomicStorageService)storage).PutBatchAsync(files, cancellationToken);
    }

    public async Task SavePackageContentAsync(
        Package package,
        Stream packageStream,
        Stream nuspecStream,
        Stream readmeStream,
        Stream iconStream,
        CancellationToken cancellationToken = default)
    {
        package = package ?? throw new ArgumentNullException(nameof(package));
        packageStream = packageStream ?? throw new ArgumentNullException(nameof(packageStream));
        nuspecStream = nuspecStream ?? throw new ArgumentNullException(nameof(nuspecStream));

        if (this is IAtomicPackageStorageService { Enabled: true } atomic)
        {
            var published = await atomic.PublishAsync(package, packageStream, nuspecStream, readmeStream, iconStream, cancellationToken);
            if (published != StoragePutResult.Success)
                throw new InvalidOperationException($"Failed to store package {package.Id} {package.NormalizedVersionString}: {published}");
            return;
        }

        var lowercasedId = package.Id.ToLowerInvariant();
        var lowercasedNormalizedVersion = package.NormalizedVersionString.ToLowerInvariant();

        var packagePath = PackagePath(lowercasedId, lowercasedNormalizedVersion);
        var nuspecPath = NuspecPath(lowercasedId, lowercasedNormalizedVersion);
        var readmePath = ReadmePath(lowercasedId, lowercasedNormalizedVersion);
        var iconPath = IconPath(lowercasedId, lowercasedNormalizedVersion);

        logger.InterpolatedInformation(
            $"Storing package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} at {new { Path = packagePath }}...");

        // Store the package.
        var result = await storage.PutAsync(packagePath, packageStream, PackageContentType, cancellationToken);
        if (result == StoragePutResult.Conflict)
        {
            // TODO: This should be returned gracefully with an enum.
            logger.InterpolatedInformation(
                $"Could not store package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} at {new { Path = packagePath }} due to conflict");

            throw new InvalidOperationException($"Failed to store package {lowercasedId} {lowercasedNormalizedVersion} due to conflict");
        }

        // Store the package's nuspec.
        logger.InterpolatedInformation(
            $"Storing package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} nuspec at {new { Path = nuspecPath }}...");

        result = await storage.PutAsync(nuspecPath, nuspecStream, NuspecContentType, cancellationToken);
        if (result == StoragePutResult.Conflict)
        {
            // TODO: This should be returned gracefully with an enum.
            logger.InterpolatedInformation(
                $"Could not store package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} nuspec at {new { Path = nuspecPath }} due to conflict");

            throw new InvalidOperationException($"Failed to store package {lowercasedId} {lowercasedNormalizedVersion} nuspec due to conflict");
        }

        // Store the package's readme, if one exists.
        if (readmeStream != null)
        {
            logger.InterpolatedInformation(
                $"Storing package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} readme at {new { Path = readmePath }}...");

            result = await storage.PutAsync(readmePath, readmeStream, ReadmeContentType, cancellationToken);
            if (result == StoragePutResult.Conflict)
            {
                // TODO: This should be returned gracefully with an enum.
                logger.InterpolatedInformation(
                    $"Could not store package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} readme at {new { Path = readmePath }} due to conflict");

                throw new InvalidOperationException($"Failed to store package {lowercasedId} {lowercasedNormalizedVersion} readme due to conflict");
            }
        }

        // Store the package's icon, if one exists.
        if (iconStream != null)
        {
            logger.InterpolatedInformation(
                $"Storing package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} icon at {new { Path = iconPath }}...");

            result = await storage.PutAsync(iconPath, iconStream, IconContentType, cancellationToken);
            if (result == StoragePutResult.Conflict)
            {
                // TODO: This should be returned gracefully with an enum.
                logger.InterpolatedInformation(
                    $"Could not store package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }} icon at {new { Path = iconPath }} due to conflict");

                throw new InvalidOperationException($"Failed to store package {lowercasedId} {lowercasedNormalizedVersion} icon");
            }
        }

        logger.InterpolatedInformation(
            $"Finished storing package {new { PackageId = lowercasedId }} {new { PackageVersion = lowercasedNormalizedVersion }}");
    }

    public async Task<Stream> GetPackageStreamAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        return await GetStreamAsync(id, version, PackagePath, cancellationToken);
    }

    public async Task<Stream> GetNuspecStreamAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        return await GetStreamAsync(id, version, NuspecPath, cancellationToken);
    }

    public async Task<Stream> GetReadmeStreamAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        return await GetStreamAsync(id, version, ReadmePath, cancellationToken);
    }

    public async Task<Stream> GetIconStreamAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        return await GetStreamAsync(id, version, IconPath, cancellationToken);
    }

    public async Task DeleteAsync(string id, NuGetVersion version, CancellationToken cancellationToken)
    {
        var lowercasedId = id.ToLowerInvariant();
        var lowercasedNormalizedVersion = version.ToNormalizedString().ToLowerInvariant();

        var packagePath = PackagePath(lowercasedId, lowercasedNormalizedVersion);
        var nuspecPath = NuspecPath(lowercasedId, lowercasedNormalizedVersion);
        var readmePath = ReadmePath(lowercasedId, lowercasedNormalizedVersion);
        var iconPath = IconPath(lowercasedId, lowercasedNormalizedVersion);

        await storage.DeleteAsync(packagePath, cancellationToken);
        await storage.DeleteAsync(nuspecPath, cancellationToken);
        await storage.DeleteAsync(readmePath, cancellationToken);
        await storage.DeleteAsync(iconPath, cancellationToken);
    }

    private async Task<Stream> GetStreamAsync(
        string id,
        NuGetVersion version,
        Func<string, string, string> pathFunc,
        CancellationToken cancellationToken)
    {
        var lowercasedId = id.ToLowerInvariant();
        var lowercasedNormalizedVersion = version.ToNormalizedString().ToLowerInvariant();
        var path = pathFunc(lowercasedId, lowercasedNormalizedVersion);

        try
        {
            return await storage.GetAsync(path, cancellationToken);
        }
        catch (DirectoryNotFoundException)
        {
            // The "packages" prefix was lowercased, which was a breaking change
            // on filesystems that are case sensitive. Handle this case to help
            // users migrate to the latest version of BaGetter.
            // See https://github.com/loic-sharma/BaGet/issues/298
            logger.Error(
                $"Unable to find the '{PackagesPathPrefix}' folder. " +
                "If you've recently upgraded BaGet, please make sure this folder starts with a lowercased letter. " +
                "For more information, please see https://github.com/loic-sharma/BaGet/issues/298");
            throw;
        }
    }

    internal static string PackagePath(string lowercasedId, string lowercasedNormalizedVersion)
    {
        return Path.Combine(
            PackagesPathPrefix,
            lowercasedId,
            lowercasedNormalizedVersion,
            $"{lowercasedId}.{lowercasedNormalizedVersion}.nupkg");
    }

    private string NuspecPath(string lowercasedId, string lowercasedNormalizedVersion)
    {
        return Path.Combine(
            PackagesPathPrefix,
            lowercasedId,
            lowercasedNormalizedVersion,
            $"{lowercasedId}.nuspec");
    }

    private string ReadmePath(string lowercasedId, string lowercasedNormalizedVersion)
    {
        return Path.Combine(
            PackagesPathPrefix,
            lowercasedId,
            lowercasedNormalizedVersion,
            "readme");
    }

    private string IconPath(string lowercasedId, string lowercasedNormalizedVersion)
    {
        return Path.Combine(
            PackagesPathPrefix,
            lowercasedId,
            lowercasedNormalizedVersion,
            "icon");
    }
}
