using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BaGetter.Tests;

public class ActionHostTests
{
    [Fact]
    public async Task IncrementalModeWithoutActionHostCannotTouchExistingDatabase()
    {
        using var temp = new TemporaryDirectory();
        var db = System.IO.Path.Combine(temp.Path, "old.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE sentinel (value TEXT); INSERT INTO sentinel VALUES ('keep');";
            command.ExecuteNonQuery();
        }
        using var host = new HostBuilder().ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Storage:UseIncrementalIndex"] = "true",
            ["Database:ConnectionString"] = $"Data Source={db}",
        })).Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Program.RunAsync(host, Array.Empty<string>()));
        using var verify = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        verify.Open();
        using var query = verify.CreateCommand();
        query.CommandText = "SELECT value FROM sentinel";
        Assert.Equal("keep", query.ExecuteScalar());
    }

    [Fact]
    public void IncompleteCloneIsSkippedWithoutDeletingIt()
    {
        using var temp = new TemporaryDirectory();
        var cache = System.IO.Path.Combine(temp.Path, "cache");
        var incomplete = System.IO.Path.Combine(cache, "slot-0", "repository");
        Directory.CreateDirectory(incomplete);
        File.WriteAllText(System.IO.Path.Combine(incomplete, "keep"), "keep");
        using var host = ActionHost.Create(Configuration(temp.Path, cache));
        Assert.Equal(System.IO.Path.Combine(cache, "slot-1", "repository"), host.Settings["Storage:WorkPath"]);
        Assert.True(File.Exists(System.IO.Path.Combine(incomplete, "keep")));
    }

    [Fact]
    public void DatabaseWithoutMarkerIsPreservedAndSlotSkipped()
    {
        using var temp = new TemporaryDirectory();
        var cache = System.IO.Path.Combine(temp.Path, "cache");
        var slot = System.IO.Path.Combine(cache, "slot-0");
        Directory.CreateDirectory(slot);
        var db = System.IO.Path.Combine(slot, "bagetter.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE sentinel (value TEXT); INSERT INTO sentinel VALUES ('keep');";
            command.ExecuteNonQuery();
        }
        using var host = ActionHost.Create(Configuration(temp.Path, cache));
        Assert.Equal(System.IO.Path.Combine(cache, "slot-1", "repository"), host.Settings["Storage:WorkPath"]);
        using var verify = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        verify.Open();
        using var query = verify.CreateCommand();
        query.CommandText = "SELECT value FROM sentinel";
        Assert.Equal("keep", query.ExecuteScalar());
    }

    [Fact]
    public void LeasesDistinctSlotsAndFallsBackWhenFull()
    {
        using var temp = new TemporaryDirectory();
        var config = Configuration(temp.Path, System.IO.Path.Combine(temp.Path, "cache"));
        var leases = new List<ActionHost>();
        try
        {
            for (var i = 0; i < ActionHost.SlotCount; i++) leases.Add(ActionHost.Create(config));
            var paths = new HashSet<string>();
            foreach (var lease in leases) Assert.True(paths.Add(lease.Settings["Storage:WorkPath"]));
            using var fallback = ActionHost.Create(config);
            Assert.Equal(System.IO.Path.Combine(temp.Path, "job", "repository"), fallback.Settings["Storage:WorkPath"]);
            Assert.Equal("true", fallback.Settings["Storage:UseIncrementalIndex"]);
            leases[0].Dispose();
            using var reused = ActionHost.Create(config);
            Assert.Equal(leases[0].Settings["Storage:WorkPath"], reused.Settings["Storage:WorkPath"]);
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    [Fact]
    public void DatabaseConnectionDoesNotKeepSlotDatabaseLockedAfterDispose()
    {
        using var temp = new TemporaryDirectory();
        var config = Configuration(temp.Path, System.IO.Path.Combine(temp.Path, "cache"));
        string db;
        using (var host = ActionHost.Create(config))
        {
            var builder = new SqliteConnectionStringBuilder(host.Settings["Database:ConnectionString"]);
            Assert.False(builder.Pooling);
            db = builder.DataSource;
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE GitIndexState (Id INTEGER PRIMARY KEY); INSERT INTO GitIndexState VALUES (1)";
            command.ExecuteNonQuery();
        }
        using (var host = ActionHost.Create(config))
            Assert.Equal(db, new SqliteConnectionStringBuilder(host.Settings["Database:ConnectionString"]).DataSource);
        File.Delete(db);
        Assert.False(File.Exists(db));
    }

    [Fact]
    public void InaccessibleCacheFallsBackAndCorruptCacheIsRebuilt()
    {
        using var temp = new TemporaryDirectory();
        var blocked = System.IO.Path.Combine(temp.Path, "file");
        File.WriteAllText(blocked, "not a directory");
        using (var fallback = ActionHost.Create(Configuration(temp.Path, blocked)))
            Assert.Equal(System.IO.Path.Combine(temp.Path, "job", "repository"), fallback.Settings["Storage:WorkPath"]);

        var cache = System.IO.Path.Combine(temp.Path, "cache");
        var slot = System.IO.Path.Combine(cache, "slot-0");
        Directory.CreateDirectory(slot);
        File.WriteAllText(System.IO.Path.Combine(slot, "bagetter.db"), "not sqlite");
        File.WriteAllText(System.IO.Path.Combine(slot, "keep"), "keep");
        using var host = ActionHost.Create(Configuration(temp.Path, cache));
        Assert.Equal(System.IO.Path.Combine(slot, "repository"), host.Settings["Storage:WorkPath"]);
        Assert.False(File.Exists(System.IO.Path.Combine(slot, "bagetter.db")));
        Assert.True(File.Exists(System.IO.Path.Combine(slot, "keep")));
        Assert.Equal(System.IO.Path.Combine(slot, "bagetter.db"), new SqliteConnectionStringBuilder(host.Settings["Database:ConnectionString"]).DataSource);
    }

    [Fact]
    public void PublishesEndpointJsonByAtomicReplacement()
    {
        using var temp = new TemporaryDirectory();
        var file = System.IO.Path.Combine(temp.Path, "endpoint.json");
        File.WriteAllText(file, "old");
        ActionHost.WriteEndpoint(file, "http://127.0.0.1:1234", 123);
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal("http://127.0.0.1:1234", json.RootElement.GetProperty("url").GetString());
        Assert.Equal(123, json.RootElement.GetProperty("pid").GetInt32());
        Assert.Single(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void RequiresAbsoluteJobDirectory()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["BaGetter:JobDirectory"] = "relative",
        }).Build();
        Assert.Throws<ArgumentException>(() => ActionHost.Create(config));
    }

    private static IConfiguration Configuration(string root, string cache) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string>
        {
            ["BaGetter:JobDirectory"] = System.IO.Path.Combine(root, "job"),
            ["BaGetter:FeedCacheDirectory"] = cache,
        }).Build();

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bagetter-action-test-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
