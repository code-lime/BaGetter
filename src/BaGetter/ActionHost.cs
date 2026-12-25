using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BaGetter;

// Owns the exclusive cache slot for the lifetime of the host.
public sealed class ActionHost : IDisposable
{
    public const int SlotCount = 4;
    private readonly FileStream _lease;
    private readonly string _endpointFile;

    private ActionHost(string directory, string endpointFile, FileStream lease)
    {
        _lease = lease;
        _endpointFile = endpointFile;
        Settings = new Dictionary<string, string>
        {
            ["Storage:WorkPath"] = Path.Combine(directory, "repository"),
            ["Storage:UseIncrementalIndex"] = "true",
            ["Database:Type"] = "Sqlite",
            ["Database:ConnectionString"] = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "bagetter.db"),
                Pooling = false,
            }.ToString(),
        };
    }

    public IReadOnlyDictionary<string, string> Settings { get; }

    public static ActionHost Create(IConfiguration configuration)
    {
        var jobDirectory = configuration["BaGetter:JobDirectory"];
        if (string.IsNullOrWhiteSpace(jobDirectory) || !Path.IsPathFullyQualified(jobDirectory))
            throw new ArgumentException("BaGetter:JobDirectory must be an absolute path.");
        jobDirectory = Path.GetFullPath(jobDirectory);
        Directory.CreateDirectory(jobDirectory);
        var endpoint = configuration["BaGetter:EndpointFile"];
        if (!string.IsNullOrEmpty(endpoint) && !Path.IsPathFullyQualified(endpoint))
            throw new ArgumentException("BaGetter:EndpointFile must be an absolute path.");

        var cache = configuration["BaGetter:FeedCacheDirectory"];
        if (!string.IsNullOrWhiteSpace(cache) && Path.IsPathFullyQualified(cache))
        {
            for (var i = 0; i < SlotCount; i++)
            {
                FileStream lease = null;
                try
                {
                    var slot = Path.Combine(cache, $"slot-{i}");
                    Directory.CreateDirectory(slot);
                    if ((File.GetAttributes(slot) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Refusing a linked cache slot.");
                    lease = new FileStream(Path.Combine(slot, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var repository = Path.Combine(slot, "repository");
                    if (Directory.Exists(repository) && Directory.EnumerateFileSystemEntries(repository).Any()
                        && !LibGit2Sharp.Repository.IsValid(repository))
                        throw new IOException("Cache slot contains an incomplete repository.");
                    if (IsCorrupt(Path.Combine(slot, "bagetter.db")))
                        ClearCorruptDatabase(slot);
                    else if (!HasIndexMarker(Path.Combine(slot, "bagetter.db")))
                        throw new IOException("Cache slot contains a database without an index marker.");
                    return new ActionHost(slot, endpoint, lease);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
                {
                    lease?.Dispose();
                }
            }
        }
        return new ActionHost(jobDirectory, endpoint, null);
    }

    private static bool IsCorrupt(string database)
    {
        if (!File.Exists(database)) return false;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check";
            return !string.Equals(command.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            return true;
        }
    }

    private static void ClearCorruptDatabase(string slot)
    {
        // Only these fixed SQLite files in an exclusively held cache slot are removed.
        foreach (var name in new[] { "bagetter.db", "bagetter.db-wal", "bagetter.db-shm", "bagetter.db-journal" })
        {
            var path = Path.Combine(slot, name);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing to remove a linked cache database file.");
        }
        foreach (var name in new[] { "bagetter.db", "bagetter.db-wal", "bagetter.db-shm", "bagetter.db-journal" })
            File.Delete(Path.Combine(slot, name));
    }

    private static bool HasIndexMarker(string database)
    {
        if (!File.Exists(database)) return true;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'GitIndexState'";
        if (Convert.ToInt64(command.ExecuteScalar()) != 1) return false;
        command.CommandText = "SELECT COUNT(*) FROM GitIndexState WHERE Id = 1";
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }

    public void RegisterEndpoint(IHost host)
    {
        if (string.IsNullOrEmpty(_endpointFile)) return;
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Register(() =>
        {
            var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            var url = addresses?.Addresses.Single() ?? throw new InvalidOperationException("Server did not report an address.");
            WriteEndpoint(_endpointFile, url, Environment.ProcessId);
        });
    }

    public static void WriteEndpoint(string path, string url, int pid)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new { url, pid }));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Dispose() => _lease?.Dispose();
}
