using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using LibGit2Sharp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BaGetter.Tests;

[CollectionDefinition("Action HTTP host", DisableParallelization = true)]
public sealed class ActionHttpHostCollection;

[Collection("Action HTTP host")]
public sealed class ActionHttpIntegrationTests
{
    [Fact]
    public async Task PublishesAndRestoresPackageAcrossActionHostRestarts()
    {
        var root = Directory.CreateTempSubdirectory("bagetter-http-").FullName;
        var remote = Path.Combine(root, "remote.git");
        var cache = Path.Combine(root, "cache");
        var database = Path.Combine(cache, "slot-0", "bagetter.db");
        try
        {
            Repository.Init(remote, isBare: true);
            using (var repository = new Repository(remote))
            {
                var author = new Signature("Test", "test@example.invalid", DateTimeOffset.UtcNow);
                var tree = repository.ObjectDatabase.CreateTree(new TreeDefinition());
                var commit = repository.ObjectDatabase.CreateCommit(author, author, "seed", tree, [], false);
                var branch = repository.Refs.Add("refs/heads/master", commit.Id);
                repository.Refs.UpdateTarget(repository.Refs["HEAD"], branch);
            }

            using var packageStream = TestResources.GetResourceStream(TestResources.Package);
            using var buffer = new MemoryStream();
            await packageStream.CopyToAsync(buffer);
            var package = buffer.ToArray();
            await RunHost(root, remote, cache, 1, false, async client =>
            {
                Assert.Equal(HttpStatusCode.Created, await Push(client, package));
                Assert.Equal(HttpStatusCode.Conflict, await Push(client, package));
                Assert.Equal(package, await client.GetByteArrayAsync("v3/package/testdata/1.2.3/testdata.1.2.3.nupkg"));
            });
            Assert.True(File.Exists(database));
            Assert.True(Directory.Exists(Path.Combine(cache, "slot-0", "repository")));
            await RunHost(root, remote, cache, 2, true, async client =>
            {
                Assert.Equal(package, await client.GetByteArrayAsync("v3/package/testdata/1.2.3/testdata.1.2.3.nupkg"));
                Assert.Equal(HttpStatusCode.Unauthorized, await Push(client, package));
            });
            Assert.False(Directory.Exists(Path.Combine(cache, "slot-1", "repository")));
        }
        finally
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
                SqliteConnection.ClearPool(connection);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunHost(string root, string remote, string cache, int run, bool readOnly, Func<HttpClient, Task> check)
    {
        var job = Path.Combine(root, $"job-{run}");
        var endpoint = Path.Combine(job, "endpoint.json");
        var settings = new Dictionary<string, string>
        {
            ["BaGetter:JobDirectory"] = job, ["BaGetter:FeedCacheDirectory"] = cache,
            ["BaGetter:EndpointFile"] = endpoint, ["Storage:Type"] = "GitHub",
            ["Storage:Owner"] = "smoke", ["Storage:Repository"] = "local", ["Storage:Token"] = "dummy",
            ["Storage:Branch"] = "master", ["Storage:RootPath"] = "", ["Storage:RepositoryUrl"] = remote,
            ["Database:Type"] = "Sqlite", ["Search:Type"] = "Database", ["Mirror:Enabled"] = "false",
            ["ApiKey"] = "test-key", ["IsReadOnlyMode"] = readOnly.ToString(),
        };
        using var action = ActionHost.Create(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        foreach (var entry in action.Settings) settings[entry.Key] = entry.Value;
        using var host = Program.CreateHostBuilder([])
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings))
            .ConfigureServices(services => services.AddSingleton(action))
            .ConfigureWebHost(web => web.UseUrls("http://127.0.0.1:0"))
            .Build();
        var running = Program.RunAsync(host, []);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (!File.Exists(endpoint))
            {
                if (running.IsCompleted) { await running; throw new InvalidOperationException("Host exited before publishing its endpoint."); }
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("Host did not publish its endpoint within 90 seconds.");
                await Task.Delay(50);
            }
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(endpoint));
            Assert.Equal(Environment.ProcessId, json.RootElement.GetProperty("pid").GetInt32());
            var address = new Uri(json.RootElement.GetProperty("url").GetString());
            Assert.Equal("http", address.Scheme);
            Assert.Equal("127.0.0.1", address.Host);
            Assert.True(address.Port > 0);
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("health")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("v3/index.json")).StatusCode);
            await check(client);
        }
        finally
        {
            await host.StopAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static async Task<HttpStatusCode> Push(HttpClient client, byte[] package)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "api/v2/package");
        request.Headers.Add("X-NuGet-ApiKey", "test-key");
        request.Content = new ByteArrayContent(package);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
