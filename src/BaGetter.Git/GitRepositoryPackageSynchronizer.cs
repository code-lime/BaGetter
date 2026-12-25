using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NuGet.Packaging;
using NuGet.Versioning;
using Serilog;

namespace BaGetter.Git;

public class GitRepositoryPackageSynchronizer(
    IGitRepositoryClient client,
    IStorageService storage,
    IPackageDatabase db,
    ISearchIndexer search,
    SystemTime time,
    IConfiguration configuration,
    IOptionsSnapshot<GitRepositoryOptions> options,
    ILogger logger,
    IProgress<GitRepositoryProgress> progress,
    GitIndexCoordinator coordinator = null)
    : IPackageStorageSynchronizer
{
    private const string PackagesPathPrefix = "packages";
    private static readonly ConcurrentDictionary<string, RepositorySyncState> SyncStates = new(StringComparer.OrdinalIgnoreCase);

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!IsGitHubStorage())
        {
            return;
        }

        progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Checking));
        try
        {
            if (options.Value.UseIncrementalIndex)
            {
                await coordinator.SynchronizeAsync(force: true, cancellationToken);
            }
            else
            {
                await EnsureRepositoryIsCurrentAsync(
                    indexAllPackages: true,
                    reportProgress: true,
                    cancellationToken);
            }
            progress.Report(new GitRepositoryProgress(
                GitRepositoryProgressPhase.Synchronized,
                Percent: 100));
        }
        catch
        {
            progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Failed));
            throw;
        }
    }

    public async Task<bool> TrySyncAsync(CancellationToken cancellationToken)
    {
        if (!IsGitHubStorage())
        {
            return false;
        }

        try
        {
            if (options.Value.UseIncrementalIndex)
            {
                await coordinator.SynchronizeAsync(force: false, cancellationToken);
            }
            else
            {
                await EnsureRepositoryIsCurrentAsync(
                    indexAllPackages: true,
                    reportProgress: false,
                    cancellationToken);
            }
            return true;
        }
        catch (Exception e)
        {
            progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Failed));
            logger.InterpolatedError(e, $"Failed to synchronize packages from GitHub repository");
            return false;
        }
    }

    public async Task<bool> TrySyncPackageListAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!IsGitHubStorage())
        {
            return false;
        }

        try
        {
            if (options.Value.UseIncrementalIndex)
            {
                await coordinator.SynchronizeAsync(force: false, cancellationToken);
                return true;
            }

            var state = await EnsureRepositoryIsCurrentAsync(
                indexAllPackages: false,
                reportProgress: false,
                cancellationToken);
            await RemoveMissingVersionsAsync(id, state, cancellationToken);

            await IndexPackageFilesAsync(
                state.PackageFiles.Values.Where(
                    package => string.Equals(package.Id, id, StringComparison.OrdinalIgnoreCase)),
                $"package {id}",
                reportProgress: false,
                cancellationToken);

            return true;
        }
        catch (Exception e)
        {
            logger.InterpolatedError(
                e,
                $"Failed to synchronize package list {new { PackageId = id }} from GitHub repository");
            return false;
        }
    }

    public async Task<bool> TrySyncPackageAsync(
        string id,
        NuGetVersion version,
        CancellationToken cancellationToken)
    {
        if (!IsGitHubStorage())
        {
            return false;
        }

        if (options.Value.UseIncrementalIndex)
        {
            await coordinator.SynchronizeAsync(force: false, cancellationToken);
            return await db.ExistsAsync(id, version, cancellationToken);
        }

        await EnsureRepositoryIsCurrentAsync(
            indexAllPackages: false,
            reportProgress: false,
            cancellationToken);

        var packagePath = PackagePath(id, version);

        try
        {
            return await IndexPackagePathAsync(packagePath, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception e)
        {
            logger.InterpolatedError(
                e,
                $"Failed to synchronize package {new { PackageId = id }} {new { PackageVersion = version }} from storage path {new { PackagePath = packagePath }}");

            return false;
        }
    }

    private async Task<RepositorySyncState> EnsureRepositoryIsCurrentAsync(
        bool indexAllPackages,
        bool reportProgress,
        CancellationToken cancellationToken)
    {
        var configuredOptions = options.Value;
        var state = SyncStates.GetOrAdd(BuildStateKey(configuredOptions), _ => new RepositorySyncState());
        await state.Lock.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (state.LastCommitSha == null || now >= state.NextRemoteCheckUtc)
            {
                var latestCommitSha = await client.UpdateAsync(cancellationToken);
                state.NextRemoteCheckUtc = now.AddSeconds(Math.Max(1, configuredOptions.UpdateIntervalSeconds));
                if (!string.Equals(state.LastCommitSha, latestCommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    logger.InterpolatedInformation(
                        $"GitHub repository commit changed from {new { PreviousCommitSha = state.LastCommitSha ?? "<none>" }} to {new { LatestCommitSha = latestCommitSha }}. Refreshing package file index...");

                    var packageFiles = await GetPackageFilesAsync(configuredOptions, cancellationToken);
                    foreach (var removedPackage in state.PackageFiles.Values.Where(
                                 package => !packageFiles.ContainsKey(package.StoragePath)))
                    {
                        await db.HardDeletePackageAsync(removedPackage.Id, removedPackage.Version, cancellationToken);
                    }

                    state.PackageFiles = packageFiles;
                    state.LastCommitSha = latestCommitSha;
                    state.FullyIndexedCommitSha = null;

                    logger.InterpolatedInformation(
                        $"Refreshed Git repository file index at commit {new { CommitSha = state.LastCommitSha }}. Found {new { PackageCount = state.PackageFiles.Count }} package files.");
                }
            }

            if (indexAllPackages &&
                !string.Equals(state.FullyIndexedCommitSha, state.LastCommitSha, StringComparison.OrdinalIgnoreCase))
            {
                await IndexPackageFilesAsync(
                    state.PackageFiles.Values,
                    "all packages",
                    reportProgress,
                    cancellationToken);

                state.FullyIndexedCommitSha = state.LastCommitSha;
                logger.InterpolatedInformation(
                    $"Finished rebuilding package metadata at commit {new { CommitSha = state.LastCommitSha }}. Indexed {new { PackageCount = state.PackageFiles.Count }} package files.");
            }

            return state;
        }
        finally
        {
            state.Lock.Release();
        }
    }

    private async Task<IReadOnlyDictionary<string, PackageFile>> GetPackageFilesAsync(
        GitRepositoryOptions options,
        CancellationToken cancellationToken)
    {
        var rootPath = NormalizeRootPath(options.RootPath);
        var repositoryFiles = await client.GetRepositoryFilesAsync(cancellationToken);
        var packageFiles = new Dictionary<string, PackageFile>(StringComparer.OrdinalIgnoreCase);

        foreach (var repositoryPath in repositoryFiles)
        {
            if (!TryGetStoragePath(repositoryPath, rootPath, out var storagePath))
            {
                continue;
            }

            if (!TryParsePackagePath(storagePath, out var packageFile))
            {
                continue;
            }

            packageFiles[packageFile.StoragePath] = packageFile;
        }

        return packageFiles;
    }

    private async Task RemoveMissingVersionsAsync(
        string id,
        RepositorySyncState state,
        CancellationToken cancellationToken)
    {
        var repositoryVersions = state
            .PackageFiles
            .Values
            .Where(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Version.ToNormalizedString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var localPackages = await db.FindAsync(id, includeUnlisted: true, cancellationToken);
        foreach (var localPackage in localPackages)
        {
            if (!repositoryVersions.Contains(localPackage.Version.ToNormalizedString()))
            {
                await db.HardDeletePackageAsync(localPackage.Id, localPackage.Version, cancellationToken);
            }
        }
    }

    private async Task<bool> IndexPackagePathAsync(
        string packagePath,
        CancellationToken cancellationToken)
    {
        await using var packageStream = await storage.GetAsync(packagePath, cancellationToken);
        if (packageStream == null)
        {
            return false;
        }

        using var packageReader = new PackageArchiveReader(packageStream, leaveStreamOpen: true);
        var package = packageReader.GetPackageMetadata();
        package.CachedFrom = BuildSourceUrl(options.Value);
        package.Published = time.UtcNow;

        if (await db.ExistsAsync(package.Id, package.Version, cancellationToken))
        {
            return true;
        }

        var result = await db.AddAsync(package, cancellationToken);
        if (result == PackageAddResult.PackageAlreadyExists)
        {
            return true;
        }

        if (result != PackageAddResult.Success)
        {
            throw new InvalidOperationException($"Unknown {nameof(PackageAddResult)} value: {result}");
        }

        await search.IndexAsync(package, cancellationToken);
        logger.InterpolatedDebug(
            $"Imported package {new { PackageId = package.Id }} {new { PackageVersion = package.NormalizedVersionString }} metadata from {new { PackagePath = packagePath }}");

        return true;
    }

    private async Task IndexPackageFilesAsync(
        IEnumerable<PackageFile> packageFiles,
        string scope,
        bool reportProgress,
        CancellationToken cancellationToken)
    {
        var files = packageFiles.ToList();
        if (reportProgress)
        {
            progress.Report(new GitRepositoryProgress(
                GitRepositoryProgressPhase.Indexing,
                files.Count == 0 ? 100 : 0,
                Total: files.Count));
        }

        if (files.Count == 0)
        {
            logger.InterpolatedDebug($"No package files to synchronize for {new { SyncScope = scope }}");
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var reportEvery = Math.Max(1, (int)Math.Ceiling(files.Count * 0.05));
        logger.InterpolatedInformation(
            $"Starting package metadata synchronization for {new { SyncScope = scope }}: {new { TotalPackages = files.Count }} files");

        for (var index = 0; index < files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await IndexPackagePathAsync(files[index].StoragePath, cancellationToken);

            var completed = index + 1;
            if (reportProgress)
            {
                progress.Report(new GitRepositoryProgress(
                    GitRepositoryProgressPhase.Indexing,
                    completed * 100 / files.Count,
                    completed,
                    files.Count));
            }

            if (completed == files.Count || completed % reportEvery == 0)
            {
                logger.InterpolatedInformation(
                    $"Package synchronization progress for {new { SyncScope = scope }}: {new { CompletedPackages = completed }}/{new { TotalPackages = files.Count }} ({new { Percent = completed * 100 / files.Count }}%), elapsed {new { Elapsed = stopwatch.Elapsed }}");
            }
        }
    }

    private bool IsGitHubStorage()
    {
        return configuration.HasStorageType("GitHub");
    }

    private static string PackagePath(string id, NuGetVersion version)
    {
        var lowercasedId = id.ToLowerInvariant();
        var lowercasedNormalizedVersion = version.ToNormalizedString().ToLowerInvariant();

        return Path.Combine(
            PackagesPathPrefix,
            lowercasedId,
            lowercasedNormalizedVersion,
            $"{lowercasedId}.{lowercasedNormalizedVersion}.nupkg");
    }

    internal static string BuildSourceUrl(GitRepositoryOptions options)
    {
        var branch = string.IsNullOrWhiteSpace(options.Branch) ? string.Empty : $"#{options.Branch}";
        return $"github://{options.Owner}/{options.Repository}{branch}";
    }

    private static string BuildStateKey(GitRepositoryOptions options)
    {
        return string.Join(
            "|",
            options.Owner?.Trim() ?? string.Empty,
            options.Repository?.Trim() ?? string.Empty,
            options.Branch?.Trim() ?? string.Empty,
            NormalizeRootPath(options.RootPath));
    }

    private static bool TryGetStoragePath(
        string repositoryPath,
        string rootPath,
        out string storagePath)
    {
        storagePath = null;

        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            return false;
        }

        var normalizedPath = repositoryPath.Replace('\\', '/').Trim('/');

        if (!string.IsNullOrEmpty(rootPath))
        {
            if (!normalizedPath.StartsWith(rootPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            normalizedPath = normalizedPath[(rootPath.Length + 1)..];
        }

        storagePath = normalizedPath;
        return true;
    }

    private static bool TryParsePackagePath(
        string storagePath,
        out PackageFile packageFile)
    {
        packageFile = null;

        if (string.IsNullOrWhiteSpace(storagePath) ||
            storagePath.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase) ||
            storagePath.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = storagePath.Replace('\\', '/').Trim('/').Split('/');
        if (segments.Length != 4 ||
            !string.Equals(segments[0], PackagesPathPrefix, StringComparison.OrdinalIgnoreCase) ||
            !segments[3].EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) ||
            !NuGetVersion.TryParse(segments[2], out var version))
        {
            return false;
        }

        packageFile = new PackageFile(storagePath, segments[1], version);
        return true;
    }

    internal static string NormalizeRootPath(string rootPath)
    {
        return string.IsNullOrWhiteSpace(rootPath)
            ? string.Empty
            : rootPath.Replace('\\', '/').Trim('/');
    }

    private sealed class RepositorySyncState
    {
        public readonly SemaphoreSlim Lock = new(1, 1);

        public string LastCommitSha { get; set; }

        public DateTimeOffset NextRemoteCheckUtc { get; set; }

        public string FullyIndexedCommitSha { get; set; }

        public IReadOnlyDictionary<string, PackageFile> PackageFiles { get; set; } =
            new Dictionary<string, PackageFile>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class PackageFile
    {
        public PackageFile(
            string storagePath,
            string id,
            NuGetVersion version)
        {
            StoragePath = storagePath;
            Id = id;
            Version = version;
        }

        public string StoragePath { get; }

        public string Id { get; }

        public NuGetVersion Version { get; }
    }
}
