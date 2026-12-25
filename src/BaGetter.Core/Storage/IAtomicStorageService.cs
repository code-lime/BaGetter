using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BaGetter.Core;

public sealed record StorageFile(string Path, Stream Content, string ContentType);

/// <summary>Storage that publishes all files together and owns the corresponding metadata update.</summary>
public interface IAtomicStorageService
{
    bool Enabled { get; }
    Task<T> ReadSnapshotAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken);
    Task<StoragePutResult> PutBatchAsync(
        IReadOnlyList<StorageFile> files, CancellationToken cancellationToken, string requiredPackagePath = null);
}

internal interface IAtomicPackageStorageService
{
    bool Enabled { get; }
    Task<T> ReadSnapshotAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken);
    Task<StoragePutResult> PublishAsync(
        Package package, Stream archive, Stream nuspec, Stream readme, Stream icon, CancellationToken cancellationToken);
}

internal interface IAtomicSymbolStorageService
{
    bool Enabled { get; }
    Task<StoragePutResult> PublishAsync(
        string packageId, NuGet.Versioning.NuGetVersion version,
        IReadOnlyList<(string Filename, string Key, Stream Content)> symbols, CancellationToken cancellationToken);
}
