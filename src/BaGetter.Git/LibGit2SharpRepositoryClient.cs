using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core;
using LibGit2Sharp;
using LibGit2Sharp.Handlers;
using Microsoft.Extensions.Options;
using Serilog;

namespace BaGetter.Git;

/// <summary>Maintains a working copy for the server or a bare object cache for the Action host.</summary>
public sealed class LibGit2SharpRepositoryClient(
    IOptions<GitRepositoryOptions> options,
    ILogger logger,
    IProgress<GitRepositoryProgress> progress,
    GitIndexCoordinator coordinator = null)
    : IGitRepositoryClient, IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _workPath = GetWorkPath(options.Value.WorkPath);
    private readonly string _repositoryUrl = GetRepositoryUrl(options.Value);
    private bool Incremental => options.Value.UseIncrementalIndex;
    private const int MaxPushAttempts = 3;

    public Task<string> UpdateAsync(CancellationToken cancellationToken) =>
        UseAsync(repository =>
        {
            if (Incremental) return RefreshSnapshot(repository).Commit.Sha;
            UpdateIfChanged(repository);
            return repository.Head.Tip.Sha;
        }, cancellationToken);

    public Task<IReadOnlyList<string>> GetRepositoryFilesAsync(CancellationToken cancellationToken) =>
        Incremental ? ReadAppliedAsync<IReadOnlyList<string>>(async ct =>
        {
            var diff = await GetBlobChangesAsync(null, coordinator.AppliedSha, ct);
            return diff.Changes.Select(change => change.Path).ToArray();
        }, cancellationToken) : UseWorkTreeAsync<IReadOnlyList<string>>(() => Directory
            .EnumerateFiles(_workPath, "*", SearchOption.AllDirectories)
            .Where(path => !IsGitMetadata(path))
            .Select(path => Path.GetRelativePath(_workPath, path).Replace('\\', '/'))
            .ToList(), cancellationToken);

    public Task<byte[]> GetFileAsync(string path, CancellationToken cancellationToken) =>
        Incremental ? ReadAppliedAsync(ct => GetBlobAsync(coordinator.AppliedSha, path, ct), cancellationToken)
        : UseWorkTreeAsync(() =>
        {
            var fullPath = GetFullPath(path);
            return File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;
        }, cancellationToken);

    private Task<T> ReadAppliedAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        coordinator.IsReadingSnapshot ? read(cancellationToken) : coordinator.ReadSnapshotAsync(read, cancellationToken);

    public Task<GitBlobDiff> GetBlobChangesAsync(
        string previousCommit, string currentCommit, CancellationToken cancellationToken) =>
        UseAsync(repository =>
        {
            var target = GetCommit(repository, currentCommit);
            var baseline = !string.IsNullOrEmpty(previousCommit) && ObjectId.TryParse(previousCommit, out var previousId)
                ? repository.Lookup<Commit>(previousId) : null;
            var result = new List<GitBlobChange>();
            using var changes = repository.Diff.Compare<TreeChanges>(
                baseline?.Tree, target.Tree, new CompareOptions { Similarity = SimilarityOptions.None });
            foreach (var change in changes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (change.Status == ChangeKind.Renamed)
                    result.Add(new GitBlobChange(change.OldPath, null));
                var sha = change.Exists && IsFile(change.Mode) ? change.Oid.Sha : null;
                if (sha != null || (change.OldExists && IsFile(change.OldMode)))
                    result.Add(new GitBlobChange(change.Path, sha));
            }
            return new GitBlobDiff(baseline == null, result);
        }, cancellationToken);

    public Task<byte[]> GetBlobAsync(string sha, string path, CancellationToken cancellationToken) =>
        UseAsync(repository =>
        {
            var entry = GetCommit(repository, sha).Tree[NormalizePath(path)];
            if (entry == null || !IsFile(entry.Mode)) return null;
            var blob = (Blob)entry.Target;
            using var stream = blob.GetContentStream();
            var buffer = new byte[checked((int)blob.Size)];
            stream.ReadExactly(buffer);
            return buffer;
        }, cancellationToken);

    private static bool IsFile(Mode mode) =>
        mode is Mode.NonExecutableFile or Mode.ExecutableFile or Mode.NonExecutableGroupWritableFile;

    private static Commit GetCommit(Repository repository, string sha)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha);
        return repository.Lookup<Commit>(sha)
            ?? throw new InvalidOperationException($"Git commit '{sha}' is not available in the local object cache.");
    }

    public Task<StoragePutResult> PutBatchAsync(
        IReadOnlyDictionary<string, byte[]> files, string message, CancellationToken cancellationToken,
        string requiredPackagePath = null)
    {
        if (!Incremental) throw new NotSupportedException("Batch publication requires the incremental Git index.");
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) throw new ArgumentException("At least one file is required.", nameof(files));
        var normalized = files.ToDictionary(file => NormalizePath(file.Key), file => file.Value, StringComparer.Ordinal);
        var required = requiredPackagePath == null ? null : NormalizePath(requiredPackagePath);
        return coordinator.RunAsync(async ct =>
        {
            var (result, sha) = await UseAsync(repository => Publish(repository, normalized, message, required, ct), ct);
            // Apply even on duplicates: the winning writer may have pushed other packages too.
            // Release the repository lock before the index reads its immutable Git objects.
            await coordinator.ApplyAsync(sha, ct);
            return result;
        }, cancellationToken);
    }

    public Task<StoragePutResult> PutFileAsync(string path, byte[] content, string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (Incremental)
            return PutBatchAsync(new Dictionary<string, byte[]> { [path] = content }, message, cancellationToken);
        return UseAsync(repository =>
        {
            UpdateIfChanged(repository);
            var fullPath = GetFullPath(path);
            if (File.Exists(fullPath))
            {
                return File.ReadAllBytes(fullPath).SequenceEqual(content)
                    ? StoragePutResult.AlreadyExists
                    : StoragePutResult.Conflict;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, content);
            CommitAndPush(repository, path, message);
            return StoragePutResult.Success;
        }, cancellationToken);
    }

    public Task DeleteFileAsync(string path, string message, CancellationToken cancellationToken) =>
        Incremental ? throw new NotSupportedException("The incremental Git index does not support deletion.")
        : ChangeAsync(path, message, _ =>
        {
            var fullPath = GetFullPath(path);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }, cancellationToken);

    public void Dispose() => _lock.Dispose();

    private (StoragePutResult Result, string Sha) Publish(
        Repository repository, IReadOnlyDictionary<string, byte[]> files, string message,
        string requiredPackagePath, CancellationToken cancellationToken)
    {
        var snapshot = RefreshSnapshot(repository);
        // Two writers can publish identical bytes with the same author and timestamp.
        // Distinct commits make the loser observe the winning archive as a duplicate.
        var commitMessage = $"{message}\n\nBaGetter-Publication: {Guid.NewGuid():N}";
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parent = snapshot.Commit;
            if (requiredPackagePath != null &&
                (parent.Tree[requiredPackagePath] is not { } archive || !IsFile(archive.Mode)))
                return (StoragePutResult.MissingPackage, parent.Sha);
            var tree = TreeDefinition.From(parent.Tree);
            var changed = false;
            foreach (var (path, content) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = parent.Tree[path];
                if (existing != null && !IsFile(existing.Mode))
                    return (StoragePutResult.Conflict, parent.Sha);
                // Never change a published package, even to add missing sidecars.
                if (existing != null && path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                    return (StoragePutResult.AlreadyExists, parent.Sha);

                using var stream = new MemoryStream(content, writable: false);
                var blob = repository.ObjectDatabase.CreateBlob(stream);
                if (existing != null)
                {
                    if (!existing.Target.Id.Equals(blob.Id))
                        return (StoragePutResult.Conflict, parent.Sha);
                    continue;
                }

                tree.Add(path, blob, Mode.NonExecutableFile);
                changed = true;
            }

            if (!changed) return (StoragePutResult.AlreadyExists, parent.Sha);
            var signature = CreateSignature();
            var commit = repository.ObjectDatabase.CreateCommit(
                signature, signature, commitMessage, repository.ObjectDatabase.CreateTree(tree), [parent], false);
            try
            {
                PushSnapshot(repository, snapshot, commit);
                return (StoragePutResult.Success, commit.Sha);
            }
            catch (LibGit2SharpException) when (attempt < MaxPushAttempts)
            {
                // A server can reject a concurrent update during negotiation or later as
                // a ref status error. Retry only when the remote actually moved.
                snapshot = RefreshSnapshot(repository);
                if (snapshot.Commit.Id.Equals(commit.Id)) return (StoragePutResult.Success, commit.Sha);
                if (snapshot.Commit.Id.Equals(parent.Id)) throw;
            }
        }
    }

    private void PushSnapshot(Repository repository, Snapshot snapshot, Commit commit)
    {
        // Never advance HEAD or the indexed SHA for an unacknowledged push.
        logger.InterpolatedDebug($"Publishing Git commit {new { CommitSha = commit.Sha }}");
        var local = repository.Refs.Add($"refs/bagetter/publish-{Guid.NewGuid():N}", commit.Id);
        try
        {
            var rejected = false;
            repository.Network.Push(snapshot.Remote, local.CanonicalName, snapshot.Branch, new PushOptions
            {
                CredentialsProvider = Credentials,
                // A rewind is also a race: a plain fast-forward could otherwise
                // silently restore packages that another writer just removed.
                OnNegotiationCompletedBeforePush = updates =>
                    updates.All(update => update.SourceObjectId.Equals(snapshot.Commit.Id)),
                OnPushStatusError = _ => rejected = true,
            });
            if (rejected) throw new LibGit2SharpException("The Git server rejected the update.");
        }
        finally
        {
            repository.Refs.Remove(local);
        }

        logger.InterpolatedInformation($"Pushed Git commit {new { CommitSha = commit.Sha }}");
    }

    private sealed record Snapshot(Remote Remote, string Branch, Commit Commit);

    private Snapshot RefreshSnapshot(Repository repository)
    {
        var remote = repository.Network.Remotes["origin"];
        var references = repository.Network.ListReferences(remote, Credentials).ToList();
        var branch = string.IsNullOrWhiteSpace(options.Value.Branch)
            ? references.FirstOrDefault(reference => reference.CanonicalName == "HEAD")?.TargetIdentifier
            : $"refs/heads/{options.Value.Branch.Trim()}";
        if (branch == null || !branch.StartsWith("refs/heads/", StringComparison.Ordinal))
            branch = repository.Head.CanonicalName;
        if (!Reference.IsValidName(branch) || !branch.StartsWith("refs/heads/", StringComparison.Ordinal))
            throw new InvalidOperationException("The remote does not have a valid default branch.");
        var reference = references.SingleOrDefault(reference => reference.CanonicalName == branch)
            ?? throw new InvalidOperationException($"Remote branch '{branch}' does not exist.");
        var commit = repository.Lookup<Commit>(reference.TargetIdentifier);
        if (commit == null)
        {
            // Force only the local tracking ref, to accommodate a rewritten upstream.
            const string tracking = "refs/remotes/origin/bagetter";
            progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Fetching));
            Commands.Fetch(repository, remote.Name, [$"+{branch}:{tracking}"], new FetchOptions
            {
                CredentialsProvider = Credentials,
                OnTransferProgress = CreateTransferProgressHandler("Git fetch", GitRepositoryProgressPhase.Fetching),
            }, null);
            commit = GetCommit(repository, repository.Refs[tracking].TargetIdentifier);
        }
        return new Snapshot(remote, branch, commit);
    }

    private void CommitAndPush(Repository repository, string path, string message)
    {
        Commands.Stage(repository, NormalizePath(path));
        var signature = CreateSignature();
        var commit = repository.Commit(message, signature, signature);
        repository.Network.Push(repository.Head, new PushOptions { CredentialsProvider = Credentials });
        logger.InterpolatedInformation(
            $"Pushed Git commit {new { CommitSha = commit.Sha }}: {new { CommitMessage = message }}");
    }

    private Signature CreateSignature() =>
        new Signature(
            string.IsNullOrWhiteSpace(options.Value.AuthorName) ? "BaGetter" : options.Value.AuthorName,
            string.IsNullOrWhiteSpace(options.Value.AuthorEmail) ? "bagetter@localhost" : options.Value.AuthorEmail,
            DateTimeOffset.Now);

    private Task<bool> ChangeAsync(
        string path,
        string message,
        Action<Repository> change,
        CancellationToken cancellationToken) =>
        UseAsync(repository =>
        {
            UpdateIfChanged(repository);
            change(repository);

            if (!repository.RetrieveStatus().IsDirty)
            {
                return true;
            }

            CommitAndPush(repository, path, message);
            return true;
        }, cancellationToken);

    private async Task<T> UseAsync<T>(Func<Repository, T> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureCloned();
                using var repository = new Repository(_workPath);
                if (Incremental) VerifyOrigin(repository);
                return action(repository);
            }, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<T> UseWorkTreeAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureCloned();
                return action();
            }, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    private void EnsureCloned()
    {
        if (Repository.IsValid(_workPath))
        {
            return;
        }

        if (Directory.Exists(_workPath) && Directory.EnumerateFileSystemEntries(_workPath).Any())
        {
            throw new InvalidOperationException($"Git work directory '{_workPath}' is not empty");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_workPath)!);
        var clone = new CloneOptions
        {
            BranchName = string.IsNullOrWhiteSpace(options.Value.Branch) ? null : options.Value.Branch.Trim(),
            IsBare = Incremental,
        };
        clone.FetchOptions.CredentialsProvider = Credentials;
        clone.FetchOptions.OnTransferProgress = CreateTransferProgressHandler(
            "Git clone",
            GitRepositoryProgressPhase.Cloning);

        logger.InterpolatedInformation(
            $"Cloning {new { RepositoryUrl = _repositoryUrl }} into {new { WorkPath = _workPath }}");
        progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Cloning));
        var stopwatch = Stopwatch.StartNew();
        Repository.Clone(_repositoryUrl, _workPath, clone);
        logger.InterpolatedInformation(
            $"Cloned {new { RepositoryUrl = _repositoryUrl }} into {new { WorkPath = _workPath }} in {new { Elapsed = stopwatch.Elapsed }}");
    }

    private void VerifyOrigin(Repository repository)
    {
        var remote = repository.Network.Remotes["origin"];
        if (remote == null ||
            !string.Equals(remote.Url, _repositoryUrl, StringComparison.Ordinal) ||
            (!string.IsNullOrEmpty(remote.PushUrl) && !string.Equals(remote.PushUrl, _repositoryUrl, StringComparison.Ordinal)) ||
            repository.Info.IsBare != Incremental)
        {
            throw new InvalidOperationException("The Git cache does not match the configured origin or repository mode.");
        }
    }

    private void UpdateIfChanged(Repository repository)
    {
        var remote = repository.Network.Remotes["origin"]
            ?? throw new InvalidOperationException("Git remote 'origin' is missing");
        var branchName = string.IsNullOrWhiteSpace(options.Value.Branch)
            ? repository.Head.FriendlyName
            : options.Value.Branch.Trim();
        var remoteReference = repository.Network
            .ListReferences(remote, Credentials)
            .SingleOrDefault(reference => string.Equals(
                reference.CanonicalName,
                $"refs/heads/{branchName}",
                StringComparison.Ordinal));

        if (remoteReference == null)
        {
            throw new InvalidOperationException($"Remote branch '{branchName}' does not exist");
        }

        if (string.Equals(repository.Head.Tip?.Sha, remoteReference.TargetIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            logger.InterpolatedVerbose(
                $"Git work directory is current at {new { CommitSha = repository.Head.Tip.Sha }}");
            return;
        }

        var fetchOptions = new FetchOptions
        {
            CredentialsProvider = Credentials,
            OnTransferProgress = CreateTransferProgressHandler(
                "Git fetch",
                GitRepositoryProgressPhase.Fetching),
        };
        progress.Report(new GitRepositoryProgress(GitRepositoryProgressPhase.Fetching));
        var stopwatch = Stopwatch.StartNew();
        Commands.Fetch(
            repository,
            remote.Name,
            remote.FetchRefSpecs.Select(spec => spec.Specification),
            fetchOptions,
            null);

        var remoteBranch = repository.Branches[$"origin/{branchName}"]
            ?? throw new InvalidOperationException($"Remote branch '{branchName}' does not exist");
        var branch = repository.Branches[branchName] ?? repository.CreateBranch(branchName, remoteBranch.Tip);

        repository.Branches.Update(branch, updater => updater.TrackedBranch = remoteBranch.CanonicalName);
        Commands.Checkout(repository, branch);
        repository.Reset(ResetMode.Hard, remoteBranch.Tip);
        logger.InterpolatedInformation(
            $"Updated Git work directory from remote to {new { CommitSha = remoteBranch.Tip.Sha }} in {new { Elapsed = stopwatch.Elapsed }}");
    }

    private TransferProgressHandler CreateTransferProgressHandler(
        string operation,
        GitRepositoryProgressPhase phase)
    {
        var lastReportedPercent = -5;
        return transferProgress =>
        {
            if (transferProgress.TotalObjects == 0)
            {
                return true;
            }

            var percent = (int)((long)transferProgress.ReceivedObjects * 100 / transferProgress.TotalObjects);
            progress.Report(new GitRepositoryProgress(
                phase,
                percent,
                transferProgress.ReceivedObjects,
                transferProgress.TotalObjects,
                transferProgress.ReceivedBytes));

            if (percent <= lastReportedPercent ||
                (percent < 100 && percent < lastReportedPercent + 5))
            {
                return true;
            }

            lastReportedPercent = percent;
            logger.InterpolatedInformation(
                $"{new { GitOperation = operation }} progress: {new { ReceivedObjects = transferProgress.ReceivedObjects }}/{new { TotalObjects = transferProgress.TotalObjects }} objects ({new { Percent = percent }}%), {new { ReceivedMiB = transferProgress.ReceivedBytes / 1024d / 1024d }:F1} MiB received");
            return true;
        };
    }

    private Credentials Credentials(
        string _,
        string usernameFromUrl,
        SupportedCredentialTypes supportedCredentialTypes)
    {
        if (!string.IsNullOrWhiteSpace(options.Value.Token) &&
            supportedCredentialTypes.HasFlag(SupportedCredentialTypes.UsernamePassword))
        {
            var username = usernameFromUrl;
            if (string.IsNullOrWhiteSpace(username))
            {
                username = string.IsNullOrWhiteSpace(options.Value.Username)
                    ? "x-access-token"
                    : options.Value.Username;
            }

            return new UsernamePasswordCredentials
            {
                Username = username,
                Password = options.Value.Token,
            };
        }

        if (supportedCredentialTypes.HasFlag(SupportedCredentialTypes.Default))
        {
            return new DefaultCredentials();
        }

        if (string.IsNullOrWhiteSpace(options.Value.Token) &&
            supportedCredentialTypes.HasFlag(SupportedCredentialTypes.UsernamePassword))
        {
            throw new InvalidOperationException(
                "The Git remote requires username/password credentials, but no token is configured");
        }

        throw new InvalidOperationException(
            $"The Git remote does not support a configured credential mechanism ({supportedCredentialTypes})");
    }

    private string GetFullPath(string path)
    {
        var normalized = NormalizePath(path);
        var fullPath = Path.GetFullPath(Path.Combine(_workPath, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var root = _workPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Path resolves outside the Git work directory", nameof(path));
        }

        return fullPath;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
        {
            throw new ArgumentException("A relative repository path is required", nameof(path));
        }

        var parts = path.Replace('\\', '/').Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or ".." ||
            string.Equals(part, ".git", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Path resolves outside the Git work directory", nameof(path));
        }

        return string.Join('/', parts);
    }

    private bool IsGitMetadata(string path)
    {
        var gitPath = Path.Combine(_workPath, ".git") + Path.DirectorySeparatorChar;
        return path.StartsWith(gitPath, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetWorkPath(string configuredPath)
    {
        var workPath = string.IsNullOrWhiteSpace(configuredPath) ? "work" : configuredPath;
        return Path.IsPathFullyQualified(workPath)
            ? Path.GetFullPath(workPath)
            : Path.GetFullPath(workPath, AppContext.BaseDirectory);
    }

    private static string GetRepositoryUrl(GitRepositoryOptions options)
    {
        var url = string.IsNullOrWhiteSpace(options.RepositoryUrl)
            ? $"https://github.com/{options.Owner}/{options.Repository}.git"
            : options.RepositoryUrl.Trim();
        if (options.UseIncrementalIndex &&
            (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)) ||
             !string.IsNullOrWhiteSpace(options.Token) && url.Contains(options.Token, StringComparison.Ordinal)))
        {
            throw new ArgumentException("Git credentials must be supplied separately from the repository URL.");
        }
        return url;
    }
}
