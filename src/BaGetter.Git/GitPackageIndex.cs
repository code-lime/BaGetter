using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core;
using Microsoft.EntityFrameworkCore;
using NuGet.Packaging;
using Serilog;

namespace BaGetter.Git;

/// <summary>Reconciles the Action host's dedicated SQLite index with one immutable Git tree.</summary>
internal sealed class GitPackageIndex(
    DbContext context,
    IGitRepositoryClient client,
    GitRepositoryOptions options,
    SystemTime time,
    IProgress<GitRepositoryProgress> progress,
    ILogger logger)
{
    private const int Format = 1;
    private readonly string _root = GitRepositoryPackageSynchronizer.NormalizeRootPath(options.RootPath);

    public async Task ApplyAsync(string sha, CancellationToken cancellationToken)
    {
        var database = context.Database;
        var identity = RepositoryIdentity();
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS GitIndexState (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                RepositoryIdentity TEXT NOT NULL,
                Format INTEGER NOT NULL,
                AppliedSha TEXT NOT NULL
            )
            """, cancellationToken);
        var previous = await database.SqlQuery<string>($"""
            SELECT AppliedSha AS Value FROM GitIndexState
            WHERE Id = 1 AND RepositoryIdentity = {identity} AND Format = {Format}
            """).SingleOrDefaultAsync(cancellationToken);
        if (!string.Equals(previous, sha, StringComparison.OrdinalIgnoreCase))
        {
            if (previous == null)
            {
                await VerifyCacheOwnershipAsync(cancellationToken);
            }

            var diff = await client.GetBlobChangesAsync(previous, sha, cancellationToken);
            await ReconcileAsync(sha, diff, cancellationToken);
            await database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO GitIndexState (Id, RepositoryIdentity, Format, AppliedSha)
                VALUES (1, {identity}, {Format}, {sha})
                ON CONFLICT (Id) DO UPDATE SET
                    RepositoryIdentity = excluded.RepositoryIdentity,
                    Format = excluded.Format, AppliedSha = excluded.AppliedSha
                """, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task VerifyCacheOwnershipAsync(CancellationToken cancellationToken)
    {
        var marker = await context.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS Value FROM GitIndexState WHERE Id = 1").SingleAsync(cancellationToken);
        if (marker == 0 &&
            (await context.Set<Package>().AnyAsync(cancellationToken) ||
             await context.Set<PackageDependency>().AnyAsync(cancellationToken) ||
             await context.Set<PackageType>().AnyAsync(cancellationToken) ||
             await context.Set<TargetFramework>().AnyAsync(cancellationToken)))
        {
            throw new InvalidOperationException("The incremental Git index cannot replace a non-empty database without a Git cache marker.");
        }
    }

    private async Task ReconcileAsync(string sha, GitBlobDiff diff, CancellationToken cancellationToken)
    {
        var changes = diff.Changes.Where(change => IsPackagePath(change.Path)).ToList();
        var packages = context.Set<Package>();
        if (diff.IsFull)
        {
            // This database belongs exclusively to the Action cache slot. In particular,
            // a new identity must also remove rows inherited from a different repository.
            await context.Set<PackageDependency>().ExecuteDeleteAsync(cancellationToken);
            await context.Set<PackageType>().ExecuteDeleteAsync(cancellationToken);
            await context.Set<TargetFramework>().ExecuteDeleteAsync(cancellationToken);
            await packages.ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            // Remove both deleted and replaced packages before inserting any new versions.
            // PackageDependency's foreign key is optional and does not cascade on delete.
            foreach (var change in changes)
            {
                var segments = change.Path.Split('/');
                var id = segments[^3];
                var version = segments[^2];
                var affected = packages.Where(p => p.Id == id && p.NormalizedVersionString == version);
                await context.Set<PackageDependency>()
                    .Where(d => affected.Contains(d.Package)).ExecuteDeleteAsync(cancellationToken);
                await affected.ExecuteDeleteAsync(cancellationToken);
            }
        }

        var additions = changes.Where(change => change.BlobSha != null).ToList();
        var total = additions.Count;
        progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Indexing, total == 0 ? 100 : 0, Total: total));
        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = additions[i].Path;
            var content = await client.GetBlobAsync(sha, path, cancellationToken)
                ?? throw new InvalidDataException($"Missing Git blob '{path}' at {sha}.");
            using var stream = new MemoryStream(content, writable: false);
            using var reader = new PackageArchiveReader(stream);
            var package = reader.GetPackageMetadata();
            if (!string.Equals(path, PackagePath(package.Id.ToLowerInvariant(), package.NormalizedVersionString), StringComparison.Ordinal))
            {
                throw new InvalidDataException($"The package identity does not match Git path '{path}'.");
            }

            package.CachedFrom = GitRepositoryPackageSynchronizer.BuildSourceUrl(options);
            package.Published = time.UtcNow;
            packages.Add(package);
            await context.SaveChangesAsync(cancellationToken);
            context.ChangeTracker.Clear();
            progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Indexing, (i + 1) * 100 / total, i + 1, total));
        }

        logger.InterpolatedInformation(
            $"Reconciled Git index at {new { CommitSha = sha }}: {new { Full = diff.IsFull }}, {new { ChangedPackages = changes.Count }}, {new { IndexedPackages = total }}");
    }

    private bool IsPackagePath(string path)
    {
        var segments = path.Split('/');
        if (segments.Length < 4)
        {
            return false;
        }

        var id = segments[^3];
        var version = segments[^2];
        return string.Equals(path, PackagePath(id, version), StringComparison.Ordinal);
    }

    private string PackagePath(string id, string version)
    {
        var path = $"packages/{id}/{version}/{id}.{version}.nupkg";
        return _root.Length == 0 ? path : $"{_root}/{path}";
    }

    private string RepositoryIdentity()
    {
        var url = string.IsNullOrWhiteSpace(options.RepositoryUrl)
            ? $"https://github.com/{options.Owner}/{options.Repository}.git"
            : options.RepositoryUrl.Trim();
        // Do not store a remote URL that may contain credentials in the cache.
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { url, options.Branch?.Trim(), _root })));
    }
}
