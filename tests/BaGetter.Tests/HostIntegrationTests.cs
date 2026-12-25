using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BaGetter.Core;
using BaGetter.Database.Sqlite;
using BaGetter.Git;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BaGetter.Tests;

public class HostIntegrationTests
{
    private readonly string DatabaseTypeKey = "Database:Type";
    private readonly string ConnectionStringKey = "Database:ConnectionString";
    private readonly string StorageTypeKey = "Storage:Type";

    [Fact]
    public void ThrowsIfDatabaseTypeInvalid()
    {
        var provider = BuildServiceProvider(new Dictionary<string, string>
        {
            { DatabaseTypeKey, "InvalidType" }
        });

        Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IContext>());
    }

    [Fact]
    public void ReturnsDatabaseContext()
    {
        var provider = BuildServiceProvider(new Dictionary<string, string>
        {
            { DatabaseTypeKey, "Sqlite" },
            { ConnectionStringKey, "..." }
        });

        Assert.NotNull(provider.GetRequiredService<IContext>());
    }

    [Fact]
    public void ReturnsSqliteContext()
    {
        var provider = BuildServiceProvider(new Dictionary<string, string>
        {
            { DatabaseTypeKey, "Sqlite" },
            { ConnectionStringKey, "..." }
        });

        Assert.NotNull(provider.GetRequiredService<SqliteContext>());
    }

    [Fact]
    public void DefaultsToSqlite()
    {
        var provider = BuildServiceProvider();

        var context = provider.GetRequiredService<IContext>();

        Assert.IsType<SqliteContext>(context);
    }

    [Fact]
    public void UsesProductionLogLevels()
    {
        using var host = Program.CreateHostBuilder(Array.Empty<string>()).Build();
        var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
        var framework = loggerFactory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
        var lifetime = loggerFactory.CreateLogger("Microsoft.Hosting.Lifetime");
        var git = loggerFactory.CreateLogger("BaGetter.Git.LibGit2SharpRepositoryClient");

        Assert.False(framework.IsEnabled(LogLevel.Information));
        Assert.True(framework.IsEnabled(LogLevel.Warning));
        Assert.True(lifetime.IsEnabled(LogLevel.Information));
        Assert.False(git.IsEnabled(LogLevel.Debug));
        Assert.True(git.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public void ValidatesDependencyGraphAndResolvesSerilogLogger()
    {
        using var host = Program
            .CreateHostBuilder(Array.Empty<string>())
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .Build();

        Assert.NotNull(host.Services.GetRequiredService<Serilog.ILogger>());
    }

    [Fact]
    public void CapturesDirectAndFrameworkEventsAndWritesFile()
    {
        var logEvents = new ConcurrentQueue<LogEvent>();
        var sink = new TestSink(logEvents);
        var logDirectory = Path.Combine(Path.GetTempPath(), "BaGetterTests", Guid.NewGuid().ToString("N"));
        var logPath = Path.Combine(logDirectory, "bagetter.log");
        Directory.CreateDirectory(logDirectory);

        try
        {
            using (var host = Program
                       .CreateHostBuilder(Array.Empty<string>())
                       .UseSerilog((_, _, configuration) => configuration
                           .MinimumLevel.Verbose()
                           .WriteTo.Sink(sink)
                           .WriteTo.File(logPath))
                       .Build())
            {
                var directLogger = host.Services.GetRequiredService<Serilog.ILogger>();
                directLogger.Information("Startup event {StartupStage}", "Logging");

                var frameworkLogger = host.Services
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Microsoft.BaGetter.Tests");
                frameworkLogger.LogWarning("Framework event {FrameworkValue}", 42);
            }

            var directEvent = logEvents.Single(logEvent => logEvent.MessageTemplate.Text == "Startup event {StartupStage}");
            var frameworkEvent = logEvents.Single(logEvent => logEvent.MessageTemplate.Text == "Framework event {FrameworkValue}");

            Assert.Equal(LogEventLevel.Information, directEvent.Level);
            Assert.Equal("\"Logging\"", directEvent.Properties["StartupStage"].ToString());
            Assert.Equal(LogEventLevel.Warning, frameworkEvent.Level);
            Assert.Equal("42", frameworkEvent.Properties["FrameworkValue"].ToString());
            Assert.Contains("Startup event", File.ReadAllText(logPath));
        }
        finally
        {
            Directory.Delete(logDirectory, recursive: true);
        }
    }

    [Fact]
    public void ReturnsGitRepositoryStorage()
    {
        var provider = BuildServiceProvider(new Dictionary<string, string>
        {
            { StorageTypeKey, "GitHub" },
            { "Storage:Owner", "owner" },
            { "Storage:Repository", "repository" },
        });

        var storage = provider.GetRequiredService<IStorageService>();

        Assert.IsType<GitRepositoryService>(storage);
    }

    [Fact]
    public void ReturnsGitRepositoryPackageSynchronizer()
    {
        using var host = Program
            .CreateHostBuilder(Array.Empty<string>())
            .ConfigureAppConfiguration((ctx, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string>
                {
                    { StorageTypeKey, "GitHub" },
                    { "Storage:Owner", "owner" },
                    { "Storage:Repository", "repository" },
                });
            })
            .Build();
        using var scope = host.Services.CreateScope();

        var synchronizer = scope.ServiceProvider.GetRequiredService<GitRepositoryPackageSynchronizer>();

        Assert.NotNull(synchronizer);
    }

    private IServiceProvider BuildServiceProvider(Dictionary<string, string> configs = null)
    {
        var host = Program
            .CreateHostBuilder(Array.Empty<string>())
            .ConfigureAppConfiguration((ctx, config) =>
            {
                config.AddInMemoryCollection(configs ?? new Dictionary<string, string>());
            })
            .Build();

        return host.Services;
    }

    private sealed class TestSink(ConcurrentQueue<LogEvent> logEvents) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => logEvents.Enqueue(logEvent);
    }
}
