using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core;
using BaGetter.Database.Sqlite;
using BaGetter.Git;
using LibGit2Sharp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BaGetter.Tests;

public sealed class GitBatchTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("bagetter-batch-");
    private readonly string _remote;
    private readonly Signature _author = new("Test", "test@example.com", DateTimeOffset.UtcNow);
    private readonly List<IDisposable> _resources = [];
    private readonly string _initial;

    public GitBatchTests()
    {
        _remote = Path.Combine(_directory.FullName, "remote");
        Repository.Init(_remote, isBare: true);
        using var remote = new Repository(_remote);
        var tree = remote.ObjectDatabase.CreateTree(new TreeDefinition());
        var initial = remote.ObjectDatabase.CreateCommit(_author, _author, "initial", tree, [], false);
        var branch = remote.Refs.Add("refs/heads/feed", initial.Id);
        remote.Refs.UpdateTarget(remote.Refs["HEAD"], branch);
        _initial = initial.Sha;
    }

    [Fact]
    public async Task PublishesOneCompletePackageAndRejectsDuplicateWithoutWriting()
    {
        var host = CreateHost("one");
        Assert.Equal(PackageIndexingResult.Success, await Publish(host, "first"));
        using var cache = new Repository(Path.Combine(_directory.FullName, "one"));
        Assert.True(cache.Info.IsBare);
        using var remote = new Repository(_remote);
        var commit = remote.Head.Tip;
        Assert.Equal(_initial, commit.Parents.Single().Sha);
        foreach (var name in new[] { "first.1.0.0.nupkg", "first.nuspec", "readme", "icon" })
            Assert.NotNull(commit.Tree["feed/packages/first/1.0.0/" + name]);
        Assert.Equal(commit.Sha, host.GetRequiredService<GitIndexCoordinator>().AppliedSha);
        Assert.Equal(PackageIndexingResult.PackageAlreadyExists, await Publish(host, "first"));
        Assert.Equal(commit.Sha, remote.Head.Tip.Sha);
        Assert.Equal(new[] { "first" }, await Ids(host));
    }

    [Theory]
    [InlineData("second", PackageIndexingResult.Success)]
    [InlineData("first", PackageIndexingResult.PackageAlreadyExists)]
    public async Task ConcurrentWriterIsReconciledBeforeReturning(string id, PackageIndexingResult expected)
    {
        var other = CreateHost("other");
        var first = CreateHost("first", () =>
        {
            Assert.Equal(PackageIndexingResult.Success, Publish(other, "first").GetAwaiter().GetResult());
        });
        Assert.Equal(expected, await Publish(first, id));
        using var remote = new Repository(_remote);
        var commit = remote.Head.Tip;
        Assert.Equal(commit.Sha, first.GetRequiredService<GitIndexCoordinator>().AppliedSha);
        Assert.Equal(id == "first" ? new[] { "first" } : new[] { "first", "second" }, await Ids(first));
        Assert.Equal(id == "first" ? 2 : 3, remote.Commits.Count());
        Assert.NotNull(commit.Tree["feed/packages/first/1.0.0/first.1.0.0.nupkg"]);
        Assert.NotNull(commit.Tree[$"feed/packages/{id}/1.0.0/{id}.1.0.0.nupkg"]);
    }

    [Fact]
    public async Task RepeatedRaceDoesNotPublishOrExposeAnUnacknowledgedCommit()
    {
        var attempts = 0;
        var host = CreateHost("one", () =>
        {
            using var remote = new Repository(_remote);
            var parent = remote.Head.Tip;
            var next = remote.ObjectDatabase.CreateCommit(
                _author, _author, $"other writer {++attempts}", parent.Tree, [parent], false);
            remote.Refs.UpdateTarget(remote.Refs[remote.Head.CanonicalName], next.Id);
        }, repeat: true);
        var client = host.GetRequiredService<IGitRepositoryClient>();
        var coordinator = host.GetRequiredService<GitIndexCoordinator>();
        await coordinator.ApplyAsync(await client.UpdateAsync(default), default);
        await Assert.ThrowsAnyAsync<LibGit2SharpException>(() => Publish(host, "first"));
        Assert.Equal(3, attempts);
        Assert.Equal(_initial, coordinator.AppliedSha);
        Assert.Empty(await Ids(host));
        Assert.Null(await client.GetFileAsync("feed/packages/first/1.0.0/first.1.0.0.nupkg", default));
        using var remote = new Repository(_remote);
        Assert.Equal(remote.Head.Tip.Sha, await client.UpdateAsync(default));
        Assert.Null(remote.Head.Tip.Tree["feed/packages/first/1.0.0/first.1.0.0.nupkg"]);
        using var cache = new Repository(Path.Combine(_directory.FullName, "one"));
        Assert.DoesNotContain(cache.Refs, reference => reference.CanonicalName.StartsWith("refs/bagetter/"));
    }

    [Fact]
    public async Task PdbBatchIsAtomicAndRejectsAConflictingSibling()
    {
        var host = CreateHost("one");
        var client = host.GetRequiredService<IGitRepositoryClient>();
        var files = new Dictionary<string, byte[]> { ["symbols/a"] = [1], ["symbols/b"] = [2] };
        Assert.Equal(StoragePutResult.Success, await client.PutBatchAsync(files, "symbols", default));
        files["symbols/b"] = [3];
        files["symbols/c"] = [4];
        Assert.Equal(StoragePutResult.Conflict, await client.PutBatchAsync(files, "symbols", default));
        using var remote = new Repository(_remote);
        Assert.Equal(2, remote.Commits.Count());
        Assert.Null(remote.Head.Tip.Tree["symbols/c"]);
        Assert.Equal(new byte[] { 2 }, await client.GetFileAsync("symbols/b", default));
    }

    [Fact]
    public async Task SymbolUploadPublishesAllPdbsAndRechecksPackageOnRetry()
    {
        var remove = false;
        var host = CreateHost("one", () =>
        {
            if (!remove) return;
            using var remote = new Repository(_remote);
            remote.Refs.UpdateTarget(remote.Refs[remote.Head.CanonicalName], new ObjectId(_initial));
        }, repeat: true);
        Assert.Equal(PackageIndexingResult.Success, await Publish(host, "first"));
        Assert.Equal(SymbolIndexingResult.Success, await PublishSymbols(host));
        using var remote = new Repository(_remote);
        Assert.Equal(3, remote.Commits.Count());
        Assert.NotNull(remote.Head.Tip.Tree["feed/symbols/a.pdb"]);
        Assert.NotNull(remote.Head.Tip.Tree["feed/symbols/b.pdb"]);

        // A new PDB batch starts on the published version but loses a race to deletion.
        remove = true;
        Assert.Equal(SymbolIndexingResult.PackageNotFound, await PublishSymbols(host, "c"));
        Assert.Equal(_initial, remote.Head.Tip.Sha);
        Assert.Empty(await Ids(host));
    }

    [Fact]
    public async Task SidecarConflictIsNotReportedAsAnArchiveDuplicate()
    {
        var host = CreateHost("one");
        var client = host.GetRequiredService<IGitRepositoryClient>();
        await client.PutFileAsync("feed/packages/first/1.0.0/readme", [1], "sidecar", default);
        Assert.Equal(PackageIndexingResult.InvalidPackage, await Publish(host, "first"));
        Assert.Empty(await Ids(host));
        using var remote = new Repository(_remote);
        Assert.Equal(2, remote.Commits.Count());
        Assert.Null(remote.Head.Tip.Tree["feed/packages/first/1.0.0/first.1.0.0.nupkg"]);
    }

    [Fact]
    public async Task ContentReadsUseTheAppliedIndexWithoutCallingUpstream()
    {
        var host = CreateHost("one");
        Assert.Equal(PackageIndexingResult.Success, await Publish(host, "first"));
        using var scope = host.CreateScope();
        var services = scope.ServiceProvider;
        var content = new DefaultPackageContentService(
            Mock.Of<IPackageService>(MockBehavior.Strict), services.GetRequiredService<IPackageStorageService>(),
            new PackageDatabase(services.GetRequiredService<IContext>()));
        var version = NuGet.Versioning.NuGetVersion.Parse("1.0.0");
        using var archive = await content.GetPackageContentStreamOrNullAsync("first", version);
        using var readme = await content.GetPackageReadmeStreamOrNullAsync("first", version);
        using var icon = await content.GetPackageIconStreamOrNullAsync("first", version);
        using var manifest = await content.GetPackageManifestStreamOrNullAsync("first", version);
        Assert.NotNull(archive);
        Assert.NotNull(manifest);
        Assert.Equal(1, icon.ReadByte());
        using var reader = new StreamReader(readme);
        Assert.Equal("first", await reader.ReadToEndAsync());
        Assert.Null(await content.GetPackageContentStreamOrNullAsync("absent", version));
    }

    [Fact]
    public async Task MissingRemoteBranchIsNotSilentlyRecreated()
    {
        var host = CreateHost("one", () =>
        {
            using var remote = new Repository(_remote);
            remote.Refs.Remove("refs/heads/feed");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(host, "first"));
        using var remote = new Repository(_remote);
        Assert.Null(remote.Refs["refs/heads/feed"]);
        Assert.Null(host.GetRequiredService<GitIndexCoordinator>().AppliedSha);
        Assert.Empty(await Ids(host));
    }

    [Fact]
    public async Task DefaultBranchIsUsedWhenNoBranchIsConfigured()
    {
        var host = CreateHost("one", branch: null);
        Assert.Equal(PackageIndexingResult.Success, await Publish(host, "first"));
        using var remote = new Repository(_remote);
        Assert.Equal(remote.Head.Tip.Sha, host.GetRequiredService<GitIndexCoordinator>().AppliedSha);
    }

    [Fact]
    public async Task CacheWithDifferentOriginIsRejectedBeforeReadingAnyObjects()
    {
        var host = CreateHost("one");
        var client = host.GetRequiredService<IGitRepositoryClient>();
        var sha = await client.UpdateAsync(default);
        using (var cache = new Repository(Path.Combine(_directory.FullName, "one")))
        {
            cache.Network.Remotes.Update("origin", remote => remote.Url = Path.Combine(_directory.FullName, "other"));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetBlobChangesAsync(null, sha, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UpdateAsync(default));
    }

    private ServiceProvider CreateHost(string name, Action beforePush = null, bool repeat = false, string branch = "feed")
    {
        var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        _resources.Add(connection);
        connection.Open();
        var options = new GitRepositoryOptions
        {
            RepositoryUrl = _remote, Branch = branch, RootPath = "feed", UseIncrementalIndex = true,
            WorkPath = Path.Combine(_directory.FullName, name),
        };
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton<IOptions<GitRepositoryOptions>>(Options.Create(options));
        services.AddSingleton(Mock.Of<IOptionsSnapshot<GitRepositoryOptions>>(s => s.Value == options));
        services.AddSingleton<GitIndexCoordinator>();
        services.AddSingleton<IGitRepositoryClient, LibGit2SharpRepositoryClient>();
        services.AddSingleton<IProgress<GitRepositoryProgress>, GitRepositoryStatus>();
        services.AddSingleton<SystemTime>();
        var logger = new LoggerConfiguration().MinimumLevel.Debug()
            .WriteTo.Sink(new BeforePush(beforePush, repeat)).CreateLogger();
        _resources.Add(logger);
        services.AddSingleton<Serilog.ILogger>(logger);
        services.AddDbContext<SqliteContext>(builder => builder.UseSqlite(connection));
        services.AddScoped<IContext>(provider => provider.GetRequiredService<SqliteContext>());
        services.AddTransient<IStorageService, GitRepositoryService>();
        services.AddTransient<IPackageStorageService, PackageStorageService>();
        services.AddSingleton(Mock.Of<IPackageDatabase>(MockBehavior.Strict));
        services.AddSingleton(Mock.Of<IPackageDeletionService>(MockBehavior.Strict));
        services.AddSingleton(Mock.Of<ISearchIndexer>(MockBehavior.Strict));
        services.AddTransient<PackageIndexingService>();
        var host = services.BuildServiceProvider();
        _resources.Add(host);
        using var scope = host.CreateScope();
        scope.ServiceProvider.GetRequiredService<SqliteContext>().Database.EnsureCreated();
        return host;
    }

    private static async Task<string[]> Ids(ServiceProvider host)
    {
        using var scope = host.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SqliteContext>().Packages
            .OrderBy(p => p.Id).Select(p => p.Id).ToArrayAsync();
    }

    private static async Task<SymbolIndexingResult> PublishSymbols(ServiceProvider host, string prefix = "a")
    {
        using var stream = new MemoryStream();
        using var resource = TestResources.GetResourceStream(TestResources.SymbolPackage);
        using var source = new ZipArchive(resource, ZipArchiveMode.Read);
        var pdb = source.Entries.First(entry => entry.Name.EndsWith(".pdb", StringComparison.Ordinal));
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var nuspec = new StreamWriter(archive.CreateEntry("first.nuspec").Open()))
                nuspec.Write("""
                    <package><metadata>
                      <id>first</id><version>1.0.0</version><authors>Test</authors><description>Test</description>
                    </metadata></package>
                    """);
            foreach (var name in new[] { prefix, "b" })
            {
                using var input = pdb.Open();
                using var output = archive.CreateEntry($"lib/net10.0/{name}.pdb").Open();
                await input.CopyToAsync(output);
            }
        }
        stream.Position = 0;
        using var scope = host.CreateScope();
        var services = scope.ServiceProvider;
        var indexer = new SymbolIndexingService(services.GetRequiredService<IPackageDatabase>(),
            new SymbolStorageService(services.GetRequiredService<IStorageService>()),
            services.GetRequiredService<Serilog.ILogger>());
        return await indexer.IndexAsync(stream, CancellationToken.None);
    }

    private static async Task<PackageIndexingResult> Publish(ServiceProvider host, string id)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var nuspec = new StreamWriter(archive.CreateEntry(id + ".nuspec").Open()))
                nuspec.Write($"""
                    <package><metadata>
                      <id>{id}</id><version>1.0.0</version><authors>Test</authors>
                      <description>Test</description><readme>readme.md</readme><icon>icon.png</icon>
                    </metadata></package>
                    """);
            using (var readme = new StreamWriter(archive.CreateEntry("readme.md").Open())) readme.Write(id);
            using (var icon = archive.CreateEntry("icon.png").Open()) icon.WriteByte(1);
        }
        stream.Position = 0;
        using var scope = host.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PackageIndexingService>().IndexAsync(stream, CancellationToken.None);
    }

    // Interleave a second writer precisely between the first writer's refresh and push.
    private sealed class BeforePush(Action action, bool repeat) : ILogEventSink
    {
        private int _calls;

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text.StartsWith("Publishing Git commit", StringComparison.Ordinal) &&
                (repeat || Interlocked.Increment(ref _calls) == 1))
                action?.Invoke();
        }
    }

    public void Dispose()
    {
        foreach (var resource in Enumerable.Reverse(_resources)) resource.Dispose();
        foreach (var file in _directory.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
        _directory.Delete(recursive: true);
    }
}
