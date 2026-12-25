using System;
using System.Diagnostics;
using System.Threading.Tasks;
using BaGetter.Core;
using BaGetter.Git;
using BaGetter.Web;
using McMaster.Extensions.CommandLineUtils;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Serilog;

namespace BaGetter;

public class Program
{
    public static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .WriteTo.Console()
            .CreateBootstrapLogger();

        try
        {
            using var host = CreateHostBuilder(args).Build();
            await RunAsync(host, args);
        }
        catch (Exception exception)
        {
            Log.Fatal(exception, "BaGetter terminated unexpectedly");
            throw;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    public static async Task RunAsync(IHost host, string[] args)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(args);

        // Resolve the lease before initialization; DI owns it until host disposal.
        var actionHost = host.Services.GetService<ActionHost>();
        var incremental = host.Services.GetService<IOptions<GitRepositoryOptions>>()?.Value.UseIncrementalIndex == true
            || host.Services.GetService<IConfiguration>()?.GetValue<bool>("Storage:UseIncrementalIndex") == true;
        if (incremental && actionHost == null)
            throw new InvalidOperationException("Storage:UseIncrementalIndex requires an active BaGetter Action host.");
        actionHost?.RegisterEndpoint(host);

        var logger = host.Services.GetRequiredService<ILogger>();
        logger.InterpolatedInformation(
            $"BaGetter host initializing from {new { BaseDirectory = AppContext.BaseDirectory }}");

        if (!host.ValidateStartupOptions())
        {
            return;
        }

        var app = new CommandLineApplication
        {
            Name = "baget",
            Description = "A light-weight NuGet service",
        };

        app.HelpOption(inherited: true);

        app.Command("import", import =>
        {
            import.Command("downloads", downloads =>
            {
                downloads.OnExecuteAsync(async cancellationToken =>
                {
                    using var scope = host.Services.CreateScope();
                    var importer = scope.ServiceProvider.GetRequiredService<DownloadsImporter>();

                    await importer.ImportAsync(cancellationToken);
                });
            });
        });

        app.Option("--urls", "The URLs that BaGetter should bind to.", CommandOptionType.SingleValue);

        app.OnExecuteAsync(async cancellationToken =>
        {
            var elapsed = Stopwatch.StartNew();
            logger.Information("Applying database migrations");
            await host.RunMigrationsAsync(cancellationToken);
            logger.InterpolatedInformation(
                $"Database migrations completed in {new { Elapsed = elapsed.Elapsed }}");

            using (var scope = host.Services.CreateScope())
            {
                elapsed.Restart();
                logger.Information("Synchronizing Git repository and package index");
                var synchronizer = scope.ServiceProvider.GetRequiredService<GitRepositoryPackageSynchronizer>();
                await synchronizer.InitializeAsync(cancellationToken);
                logger.InterpolatedInformation(
                    $"Git repository and package index synchronized in {new { Elapsed = elapsed.Elapsed }}");
            }

            logger.Information("Initial synchronization completed; starting HTTP server");
            await host.RunAsync(cancellationToken);
        });

        await app.ExecuteAsync(args);
    }

    public static IHostBuilder CreateHostBuilder(string[] args)
    {
        ActionHost actionHost = null;
        return Host
            .CreateDefaultBuilder(args)
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureAppConfiguration((ctx, config) =>
            {
                var root = Environment.GetEnvironmentVariable("BAGET_CONFIG_ROOT");

                if (!string.IsNullOrEmpty(root))
                {
                    config.SetBasePath(root);
                }

                // Optionally load secrets from files in the conventional path
                config.AddKeyPerFile("/run/secrets", optional: true);
                config.AddEnvironmentVariablePlaceholders();

                var settings = config.Build();
                if (!string.IsNullOrWhiteSpace(settings["BaGetter:JobDirectory"]))
                {
                    actionHost = ActionHost.Create(settings);
                    config.AddInMemoryCollection(actionHost.Settings);
                }
            })
            .ConfigureServices(services =>
            {
                if (actionHost != null)
                {
                    services.AddSingleton(_ => actionHost);
                }
            })
            .UseSerilog((context, services, configuration) => configuration
                .ReadFrom.Configuration(context.Configuration)
                .ReadFrom.Services(services)
                .Enrich.FromLogContext())
            .ConfigureWebHostDefaults(web =>
            {
                web.ConfigureKestrel(options =>
                {
                    // Remove the upload limit from Kestrel. If needed, an upload limit can
                    // be enforced by a reverse proxy server.
                    options.Limits.MaxRequestBodySize = null;
                });

                web.UseStartup<Startup>();
            });
    }
}
