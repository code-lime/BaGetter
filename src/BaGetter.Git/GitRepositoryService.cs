using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core;
using Microsoft.Extensions.Options;

namespace BaGetter.Git;

public class GitRepositoryService(
    IOptionsSnapshot<GitRepositoryOptions> options,
    IGitRepositoryClient client,
    GitIndexCoordinator coordinator = null)
    : IStorageService, IAtomicStorageService
{
    private const int DefaultCopyBufferSize = 81920;
    private const long MaxGitFileSize = 100L * 1024L * 1024L;

    private readonly string _rootPath = NormalizeRootPath(options.Value.RootPath);

    public bool Enabled => options.Value.UseIncrementalIndex;

    public Task<T> ReadSnapshotAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        coordinator.ReadSnapshotAsync(read, cancellationToken);

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Enabled) throw new NotSupportedException("The incremental Git index does not support deletion.");

        var repositoryPath = GetRepositoryPath(path);

        await client.DeleteFileAsync(
            repositoryPath,
            $"{GetCommitMessagePrefix(options.Value.CommitMessagePrefix)}: delete {repositoryPath}",
            cancellationToken);
    }

    public async Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var repositoryPath = GetRepositoryPath(path);
        var content = await client.GetFileAsync(repositoryPath, cancellationToken);
        if (content == null)
        {
            return null;
        }

        return new MemoryStream(content, writable: false);
    }

    public async Task<Uri> GetDownloadUriAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await Task.CompletedTask;
        GetRepositoryPath(path);
        return null;
    }

    public async Task<StoragePutResult> PutAsync(
        string path,
        Stream content,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (string.IsNullOrEmpty(contentType)) throw new ArgumentException("Content type is required", nameof(contentType));

        cancellationToken.ThrowIfCancellationRequested();

        if (Enabled)
        {
            return await PutBatchAsync([new StorageFile(path, content, contentType)], cancellationToken);
        }

        if (content.CanSeek && content.Length > MaxGitFileSize)
        {
            return StoragePutResult.Conflict;
        }

        var repositoryPath = GetRepositoryPath(path);
        using var seekableContent = new MemoryStream();
        await content.CopyToAsync(seekableContent, DefaultCopyBufferSize, cancellationToken);

        if (seekableContent.Length > MaxGitFileSize)
        {
            return StoragePutResult.Conflict;
        }

        var uploadedBytes = seekableContent.ToArray();

        return await client.PutFileAsync(
            repositoryPath,
            uploadedBytes,
            $"{GetCommitMessagePrefix(options.Value.CommitMessagePrefix)}: add {repositoryPath}",
            cancellationToken);
    }

    public async Task<StoragePutResult> PutBatchAsync(
        IReadOnlyList<StorageFile> files, CancellationToken cancellationToken, string requiredPackagePath = null)
    {
        if (!Enabled) throw new NotSupportedException("Batch publication requires the incremental Git index.");
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) throw new ArgumentException("At least one file is required.", nameof(files));

        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(file.Content);
            if (string.IsNullOrEmpty(file.ContentType)) throw new ArgumentException("Content type is required", nameof(files));
            if (file.Content.CanSeek && file.Content.Length > MaxGitFileSize) return StoragePutResult.Conflict;

            var path = GetRepositoryPath(file.Path);
            using var buffer = new MemoryStream();
            await file.Content.CopyToAsync(buffer, DefaultCopyBufferSize, cancellationToken);
            if (buffer.Length > MaxGitFileSize) return StoragePutResult.Conflict;
            var bytes = buffer.ToArray();
            if (!contents.TryAdd(path, bytes) && !contents[path].AsSpan().SequenceEqual(bytes))
                return StoragePutResult.Conflict;
        }

        var message = $"{GetCommitMessagePrefix(options.Value.CommitMessagePrefix)}: add {contents.Keys.First()}";
        return await client.PutBatchAsync(contents, message, cancellationToken,
            requiredPackagePath == null ? null : GetRepositoryPath(requiredPackagePath));
    }

    private string GetRepositoryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path is required", nameof(path));
        }

        var normalizedPath = path.Replace('\\', '/').Trim('/');
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (Path.IsPathRooted(path) ||
            segments.Length == 0 ||
            segments.Any(segment => segment == "." || segment == ".."))
        {
            throw new ArgumentException("Path resolves outside store path", nameof(path));
        }

        return string.IsNullOrEmpty(_rootPath)
            ? normalizedPath
            : $"{_rootPath}/{normalizedPath}";
    }

    private static string NormalizeRootPath(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return string.Empty;
        }

        var normalizedPath = rootPath.Replace('\\', '/').Trim('/');
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (Path.IsPathRooted(rootPath) ||
            segments.Length == 0 ||
            segments.Any(segment => segment == "." || segment == ".."))
        {
            throw new ArgumentException("Root path resolves outside repository", nameof(rootPath));
        }

        return normalizedPath;
    }

    private static string GetCommitMessagePrefix(string configuredPrefix) =>
        string.IsNullOrWhiteSpace(configuredPrefix)
            ? "BaGetter storage"
            : configuredPrefix.Trim();

}
