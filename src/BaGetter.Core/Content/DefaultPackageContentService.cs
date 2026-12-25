using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Protocol.Models;
using NuGet.Versioning;

namespace BaGetter.Core;

/// <summary>
/// Implements the NuGet Package Content resource in NuGet's V3 protocol.
/// </summary>
public class DefaultPackageContentService(
    IPackageService packages,
    IPackageStorageService storage,
    IPackageDatabase database = null)
    : IPackageContentService
{
    public async Task<PackageVersionsResponse> GetPackageVersionsOrNullAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var versions = await packages.FindPackageVersionsAsync(id, cancellationToken);
        if (!versions.Any())
        {
            return null;
        }

        return new PackageVersionsResponse
        {
            Versions = versions
                .Select(v => v.ToNormalizedString())
                .Select(v => v.ToLowerInvariant())
                .ToList()
        };
    }

    public async Task<Stream> GetPackageContentStreamOrNullAsync(
        string id,
        NuGetVersion version,
        CancellationToken cancellationToken = default)
    {
        if (storage is IAtomicPackageStorageService { Enabled: true } atomic)
        {
            return await atomic.ReadSnapshotAsync(async ct =>
            {
                if (!await database.ExistsAsync(id, version, ct)) return null;
                await database.AddDownloadAsync(id, version, ct);
                return await storage.GetPackageStreamAsync(id, version, ct);
            }, cancellationToken);
        }

        if (!await packages.ExistsAsync(id, version, cancellationToken))
        {
            return null;
        }

        await packages.AddDownloadAsync(id, version, cancellationToken);
        return await storage.GetPackageStreamAsync(id, version, cancellationToken);
    }

    public async Task<Stream> GetPackageManifestStreamOrNullAsync(string id, NuGetVersion version, CancellationToken cancellationToken = default)
    {
        if (storage is IAtomicPackageStorageService { Enabled: true } atomic)
            return await atomic.ReadSnapshotAsync(async ct => await database.ExistsAsync(id, version, ct)
                ? await storage.GetNuspecStreamAsync(id, version, ct) : null, cancellationToken);

        if (!await packages.ExistsAsync(id, version, cancellationToken))
        {
            return null;
        }

        return await storage.GetNuspecStreamAsync(id, version, cancellationToken);
    }

    public async Task<Stream> GetPackageReadmeStreamOrNullAsync(string id, NuGetVersion version, CancellationToken cancellationToken = default)
    {
        if (storage is IAtomicPackageStorageService { Enabled: true } atomic)
            return await atomic.ReadSnapshotAsync(async ct =>
                (await database.FindOrNullAsync(id, version, includeUnlisted: true, ct))?.HasReadme == true
                    ? await storage.GetReadmeStreamAsync(id, version, ct) : null, cancellationToken);

        var package = await packages.FindPackageOrNullAsync(id, version, cancellationToken);
        if (package == null || !package.HasReadme)
        {
            return null;
        }

        return await storage.GetReadmeStreamAsync(id, version, cancellationToken);
    }

    public async Task<Stream> GetPackageIconStreamOrNullAsync(string id, NuGetVersion version, CancellationToken cancellationToken = default)
    {
        if (storage is IAtomicPackageStorageService { Enabled: true } atomic)
            return await atomic.ReadSnapshotAsync(async ct =>
                (await database.FindOrNullAsync(id, version, includeUnlisted: true, ct))?.HasEmbeddedIcon == true
                    ? await storage.GetIconStreamAsync(id, version, ct) : null, cancellationToken);

        var package = await packages.FindPackageOrNullAsync(id, version, cancellationToken);
        if (package == null || !package.HasEmbeddedIcon)
        {
            return null;
        }

        return await storage.GetIconStreamAsync(id, version, cancellationToken);
    }
}
