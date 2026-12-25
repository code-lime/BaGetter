using System;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog;

namespace BaGetter.Git;

/// <summary>Serializes remote refresh, publication and reads of the applied Git snapshot.</summary>
public sealed class GitIndexCoordinator(IServiceScopeFactory scopes) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncLocal<bool> _readingSnapshot = new();
    private DateTimeOffset _nextCheck;

    public string AppliedSha { get; private set; }

    public bool IsReadingSnapshot => _readingSnapshot.Value;

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        if (IsReadingSnapshot)
        {
            throw new InvalidOperationException("Cannot update the Git index inside a read snapshot.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await action(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Keep metadata lookup and the corresponding blob read on the same committed snapshot.</summary>
    public Task<T> ReadSnapshotAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        RunAsync(async ct =>
        {
            await RefreshAsync(force: false, ct);
            _readingSnapshot.Value = true;
            try
            {
                return await read(ct);
            }
            finally
            {
                _readingSnapshot.Value = false;
            }
        }, cancellationToken);

    internal Task<string> SynchronizeAsync(bool force, CancellationToken cancellationToken) =>
        RunAsync(ct => RefreshAsync(force, ct), cancellationToken);

    private async Task<string> RefreshAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && AppliedSha != null && DateTimeOffset.UtcNow < _nextCheck)
        {
            return AppliedSha;
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var options = services.GetRequiredService<IOptions<GitRepositoryOptions>>().Value;
        if (services.GetRequiredService<IOptions<BaGetterOptions>>().Value.AllowPackageOverwrites
                != PackageOverwriteAllowed.False ||
            services.GetRequiredService<IOptions<RetentionOptions>>().Value.MaxMajorVersions.HasValue)
        {
            throw new InvalidOperationException("The incremental Git index does not support overwrites or retention.");
        }

        // A cached SQLite row alone is never sufficient to start: authenticate against
        // the remote even when the working copy and the cached SHA already agree.
        var sha = await services.GetRequiredService<IGitRepositoryClient>().UpdateAsync(cancellationToken);
        await ApplyAsync(sha, cancellationToken);
        _nextCheck = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, options.UpdateIntervalSeconds));
        return AppliedSha;
    }

    /// <summary>Under the gate, reconcile the last committed SQLite state with this exact Git commit.</summary>
    public async Task ApplyAsync(string sha, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha);
        if (string.Equals(AppliedSha, sha, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A failed push reconciliation must be retried on the next request, even inside
        // the normal refresh interval. Never leak tracked entities into the request scope.
        _nextCheck = default;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetRequiredService<IContext>() is not DbContext context ||
            context.Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
        {
            throw new InvalidOperationException("The incremental Git index requires SQLite.");
        }

        var index = new GitPackageIndex(
            context,
            services.GetRequiredService<IGitRepositoryClient>(),
            services.GetRequiredService<IOptions<GitRepositoryOptions>>().Value,
            services.GetRequiredService<SystemTime>(),
            services.GetRequiredService<IProgress<GitRepositoryProgress>>(),
            services.GetRequiredService<ILogger>());
        await index.ApplyAsync(sha, cancellationToken);
        AppliedSha = sha;
    }

    public void Dispose() => _gate.Dispose();
}
