using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BaGetter.Core;

public class SymbolStorageService(IStorageService storage) : ISymbolStorageService, IAtomicSymbolStorageService
{
    private const string SymbolsPathPrefix = "symbols";
    private const string PdbContentType = "binary/octet-stream";

    bool IAtomicSymbolStorageService.Enabled => storage is IAtomicStorageService { Enabled: true };

    Task<StoragePutResult> IAtomicSymbolStorageService.PublishAsync(
        string packageId, NuGet.Versioning.NuGetVersion version,
        IReadOnlyList<(string Filename, string Key, Stream Content)> symbols, CancellationToken cancellationToken)
    {
        var files = symbols.Select(pdb => new StorageFile(
            GetPathForKey(pdb.Filename, pdb.Key), pdb.Content, PdbContentType)).ToArray();
        var archive = PackageStorageService.PackagePath(
            packageId.ToLowerInvariant(), version.ToNormalizedString().ToLowerInvariant());
        return ((IAtomicStorageService)storage).PutBatchAsync(files, cancellationToken, archive);
    }

    public async Task SavePortablePdbContentAsync(
        string filename,
        string key,
        Stream pdbStream,
        CancellationToken cancellationToken)
    {
        var path = GetPathForKey(filename, key);
        var result = await storage.PutAsync(path, pdbStream, PdbContentType, cancellationToken);

        if (result == StoragePutResult.Conflict)
        {
            throw new InvalidOperationException($"Could not save PDB {filename} {key} due to conflict");
        }
    }

    public async Task<Stream> GetPortablePdbContentStreamOrNullAsync(string filename, string key)
    {
        var path = GetPathForKey(filename, key);

        try
        {
            return await storage.GetAsync(path);
        }
        catch
        {
            return null;
        }
    }

    private static string GetPathForKey(string filename, string key)
    {
        // Ensure the filename doesn't try to escape out of the current directory.
        var tempPath = Path.GetDirectoryName(Path.GetTempPath());
        var expandedPath = Path.GetDirectoryName(Path.Combine(tempPath, filename));

        if (expandedPath != tempPath)
        {
            throw new ArgumentException($"Invalid file name: \"{filename}\" (can't escape the current directory)", nameof(filename));
        }

        if (!key.All(char.IsLetterOrDigit))
        {
            throw new ArgumentException($"Invalid key: \"{key}\" (must contain exclusively letters and digits)", nameof(key));
        }

        // The key's first 32 characters are the GUID, the remaining characters are the age.
        // See: https://github.com/dotnet/symstore/blob/98717c63ec8342acf8a07aa5c909b88bd0c664cc/docs/specs/SSQP_Key_Conventions.md#portable-pdb-signature
        // Debuggers should always use the age "ffffffff", however Visual Studio 2019
        // users have reported other age values. We will ignore the age.
        key = string.Concat(key.AsSpan(0, 32), "ffffffff");

        return Path.Combine(
            SymbolsPathPrefix,
            filename.ToLowerInvariant(),
            key.ToLowerInvariant());
    }
}
