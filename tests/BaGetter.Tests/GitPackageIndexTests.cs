using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core;
using BaGetter.Database.Sqlite;
using BaGetter.Git;
using LibGit2Sharp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace BaGetter.Tests;

public sealed class GitPackageIndexTests : IDisposable
{
    private const string First = "feed/packages/first/1.0.0/first.1.0.0.nupkg";
    private const string Second = "feed/packages/second/1.0.0/second.1.0.0.nupkg";
    private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly Mock<IGitRepositoryClient> _git = new(MockBehavior.Strict);
    private readonly GitRepositoryOptions _options = new()
    {
        Owner = "owner", Repository = "repo", Branch = "main", RootPath = "feed", UseIncrementalIndex = true,
    };

    public GitPackageIndexTests()
    {
        _connection.Open();
        _git.Setup(git => git.UpdateAsync(It.IsAny<CancellationToken>())).ReturnsAsync("one");
        Diff(null, "one", true, new(First, "a"), new(Second, "b"));
        Blob("one", First, PackageBytes("First", "original"));
        Blob("one", Second, PackageBytes("second", "unchanged"));
    }

    [Fact]
    public async Task WarmStartAuthenticatesButDoesNotOpenAnyArchives()
    {
        using (var cold = CreateHost())
        {
            await Initialize(cold);
        }

        using var warm = CreateHost();
        await Initialize(warm);
        Assert.Equal("one", warm.GetRequiredService<GitIndexCoordinator>().AppliedSha);
        _git.Verify(git => git.UpdateAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        _git.Verify(git => git.GetBlobChangesAsync(null, "one", It.IsAny<CancellationToken>()), Times.Once);
        _git.Verify(git => git.GetBlobAsync("one", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        _git.Setup(git => git.UpdateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("offline"));
        using var offline = CreateHost();
        await Assert.ThrowsAsync<IOException>(() => Initialize(offline));
        Assert.Null(offline.GetRequiredService<GitIndexCoordinator>().AppliedSha);
    }

    [Fact]
    public async Task ReadSnapshotBlocksRefreshUntilTheBlobHasBeenRead()
    {
        using var host = CreateHost();
        await Initialize(host);
        var index = host.GetRequiredService<GitIndexCoordinator>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = index.ReadSnapshotAsync(async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            Assert.True(index.IsReadingSnapshot);
            return index.AppliedSha;
        }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _git.Setup(git => git.UpdateAsync(It.IsAny<CancellationToken>())).ReturnsAsync("two");
        Diff("one", "two", false);
        var refresh = Refresh(host);
        Assert.False(refresh.IsCompleted);
        release.SetResult();
        Assert.Equal("one", await read);
        Assert.Equal(HealthStatus.Healthy, (await refresh).Status);
        Assert.Equal("two", index.AppliedSha);
        Assert.False(index.IsReadingSnapshot);
    }

    [Fact]
    public async Task UnmarkedDatabaseWithExistingPackagesIsNeverCleared()
    {
        using var host = CreateHost();
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SqliteContext>();
        db.Packages.Add(new Package { Id = "existing", NormalizedVersionString = "1.0.0" });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Initialize(host));
        Assert.Equal("existing", (await db.Packages.AsNoTracking().SingleAsync()).Id);
        Assert.Null(host.GetRequiredService<GitIndexCoordinator>().AppliedSha);
        _git.Verify(git => git.GetBlobChangesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UsesTheStoragePathForMixedCaseIdAndPrereleaseVersion()
    {
        const string path = "feed/packages/foo.bar/1.0.0-rc.1/foo.bar.1.0.0-rc.1.nupkg";
        Diff(null, "one", true, new GitBlobChange(path, "a"));
        Blob("one", path, PackageBytes("Foo.Bar", "prerelease", "1.0.0-RC.1"));
        using var host = CreateHost();
        Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SqliteContext>();
        var package = await db.Packages.SingleAsync();
        Assert.Equal("Foo.Bar", package.Id);
        Assert.Equal("1.0.0-rc.1", package.NormalizedVersionString);
        Assert.True(package.IsPrerelease);
    }

    [Fact]
    public async Task ReplacementAndDeletionOnlyOpenChangedArchivesAndRemoveOldDependencies()
    {
        using var host = CreateHost();
        Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
        _git.Setup(git => git.UpdateAsync(It.IsAny<CancellationToken>())).ReturnsAsync("two");
        Diff("one", "two", false, new(First, "c"), new(Second, null),
            new("feed/packages/first/1.0.0/first.nuspec", "d"),
            new("other/packages/third/1.0.0/third.1.0.0.nupkg", "e"));
        Blob("two", First, PackageBytes("first", "replacement"));
        Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
        _git.Verify(git => git.GetBlobAsync("two", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SqliteContext>();
        var package = await db.Packages.SingleAsync();
        Assert.Equal("first", package.Id);
        Assert.Equal("replacement", package.Description);
        Assert.Single(await db.PackageDependencies.ToListAsync());
        Assert.Single(await db.PackageTypes.ToListAsync());
        Assert.Single(await db.TargetFrameworks.ToListAsync());
    }

    [Fact]
    public async Task InvalidArchiveRollsBackBothPackagesAndShaAndIsRetried()
    {
        using var host = CreateHost();
        Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
        _git.Setup(git => git.UpdateAsync(It.IsAny<CancellationToken>())).ReturnsAsync("two");
        Diff("one", "two", false, new(First, "c"), new(Second, "d"));
        Blob("two", First, PackageBytes("first", "replacement"));
        Blob("two", Second, [0, 1, 2]);
        Assert.Equal(HealthStatus.Unhealthy, (await Refresh(host)).Status);
        Assert.Equal("one", host.GetRequiredService<GitIndexCoordinator>().AppliedSha);

        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SqliteContext>();
        Assert.Equal("original", (await db.Packages.AsNoTracking().SingleAsync(p => p.Id == "first")).Description);
        Assert.Equal("one", await db.Database.SqlQueryRaw<string>("SELECT AppliedSha AS Value FROM GitIndexState").SingleAsync());
        Blob("two", Second, PackageBytes("second", "fixed"));
        Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
        Assert.Equal("two", host.GetRequiredService<GitIndexCoordinator>().AppliedSha);
        _git.Verify(git => git.GetBlobChangesAsync("one", "two", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task MissingCommitAndChangedIdentityTriggerFullReconciliation()
    {
        using var host = CreateHost();
        Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
        _git.Setup(git => git.UpdateAsync(It.IsAny<CancellationToken>())).ReturnsAsync("rewritten");
        Diff("one", "rewritten", true, new GitBlobChange(Second, "b"));
        Blob("rewritten", Second, PackageBytes("second", "unchanged"));
        Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SqliteContext>();
        Assert.Equal("second", (await db.Packages.AsNoTracking().SingleAsync()).Id);

        _options.Branch = "other";
        Diff(null, "rewritten", true);
        using var other = CreateHost();
        Assert.Equal(HealthStatus.Healthy, (await Refresh(other)).Status);
        Assert.Empty(await db.Packages.AsNoTracking().ToListAsync());

        await db.Database.ExecuteSqlRawAsync("UPDATE GitIndexState SET Format = -1");
        Diff(null, "rewritten", true, new GitBlobChange(Second, "b"));
        using var upgraded = CreateHost();
        Assert.Equal(HealthStatus.Healthy, (await Refresh(upgraded)).Status);
        Assert.Equal("second", (await db.Packages.AsNoTracking().SingleAsync()).Id);
    }

    [Fact]
    public async Task LocalGitTracksRenamesAndNonFastForwardUpdates()
    {
        var directory = Directory.CreateTempSubdirectory("bagetter-index-");
        try
        {
            var remotePath = Path.Combine(directory.FullName, "remote");
            Repository.Init(remotePath);
            using var remote = new Repository(remotePath);
            var signature = new Signature("Test", "test@example.com", DateTimeOffset.UtcNow);
            var firstPath = Path.Combine(remotePath, First);
            Directory.CreateDirectory(Path.GetDirectoryName(firstPath));
            File.WriteAllBytes(firstPath, PackageBytes("first", "original"));
            Commands.Stage(remote, First);
            var initial = remote.Commit("initial", signature, signature);
            _options.RepositoryUrl = remotePath;
            _options.WorkPath = Path.Combine(directory.FullName, "work");
            _options.Branch = remote.Head.FriendlyName;
            using var host = CreateHost(localGit: true);
            Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);

            var otherPath = Path.Combine(remotePath, "outside.nupkg");
            File.Move(firstPath, otherPath);
            Commands.Stage(remote, [First, "outside.nupkg"]);
            remote.Commit("move outside feed", signature, signature);
            Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
            using var scope = host.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SqliteContext>();
            Assert.Empty(await db.Packages.AsNoTracking().ToListAsync());

            remote.Reset(ResetMode.Hard, initial);
            File.WriteAllBytes(firstPath, PackageBytes("first", "rewritten"));
            Commands.Stage(remote, First);
            var rewritten = remote.Commit("replace history", signature, signature);
            Assert.Equal(HealthStatus.Healthy, (await Refresh(host)).Status);
            Assert.Equal(rewritten.Sha, host.GetRequiredService<GitIndexCoordinator>().AppliedSha);
            Assert.Equal("rewritten", (await db.Packages.AsNoTracking().SingleAsync()).Description);
        }
        finally
        {
            // LibGit2Sharp writes read-only objects on Windows.
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                file.IsReadOnly = false;
            }
            directory.Delete(recursive: true);
        }
    }

    private ServiceProvider CreateHost(bool localGit = false)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton<IOptions<GitRepositoryOptions>>(Options.Create(_options));
        if (localGit)
            services.AddSingleton<IGitRepositoryClient, LibGit2SharpRepositoryClient>();
        else
            services.AddSingleton(_git.Object);
        services.AddSingleton<GitIndexCoordinator>();
        services.AddSingleton<GitRepositoryHealthCheck>();
        services.AddSingleton<SystemTime>();
        services.AddSingleton<IProgress<GitRepositoryProgress>, GitRepositoryStatus>();
        services.AddSingleton(Mock.Of<Serilog.ILogger>());
        services.AddDbContext<SqliteContext>(options => options.UseSqlite(_connection));
        services.AddScoped<IContext>(provider => provider.GetRequiredService<SqliteContext>());
        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<SqliteContext>().Database.EnsureCreated();
        return provider;
    }

    private static Task<HealthCheckResult> Refresh(IServiceProvider host) =>
        host.GetRequiredService<GitRepositoryHealthCheck>().CheckHealthAsync(new HealthCheckContext());

    private async Task Initialize(IServiceProvider host)
    {
        using var scope = host.CreateScope();
        var services = scope.ServiceProvider;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Storage:Type"] = "GitHub",
        }).Build();
        var options = Mock.Of<IOptionsSnapshot<GitRepositoryOptions>>(value => value.Value == _options);
        var synchronizer = new GitRepositoryPackageSynchronizer(
            services.GetRequiredService<IGitRepositoryClient>(),
            Mock.Of<IStorageService>(MockBehavior.Strict),
            new PackageDatabase(services.GetRequiredService<IContext>()),
            Mock.Of<ISearchIndexer>(),
            services.GetRequiredService<SystemTime>(),
            config,
            options,
            services.GetRequiredService<Serilog.ILogger>(),
            services.GetRequiredService<IProgress<GitRepositoryProgress>>(),
            services.GetRequiredService<GitIndexCoordinator>());
        await synchronizer.InitializeAsync(CancellationToken.None);
    }

    private void Diff(string from, string to, bool full, params GitBlobChange[] changes) =>
        _git.Setup(git => git.GetBlobChangesAsync(from, to, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitBlobDiff(full, changes));

    private void Blob(string sha, string path, byte[] bytes) =>
        _git.Setup(git => git.GetBlobAsync(sha, path, It.IsAny<CancellationToken>())).ReturnsAsync(bytes);

    private static byte[] PackageBytes(string id, string description, string version = "1.0.0")
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var nuspec = new StreamWriter(archive.CreateEntry(id + ".nuspec").Open());
            nuspec.Write($"""
                <package><metadata>
                  <id>{id}</id><version>{version}</version><authors>Test</authors>
                  <description>{description}</description>
                  <dependencies><dependency id="dependency" version="1.0.0" /></dependencies>
                </metadata></package>
                """);
        }
        return stream.ToArray();
    }

    public void Dispose() => _connection.Dispose();
}
