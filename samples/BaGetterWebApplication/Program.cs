using System;
using System.Diagnostics;
using BaGetter;
using BaGetter.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder();
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext());

    // This will add the BaGetter services and options to the container.
    builder.Services.AddBaGetterWebApplication(bagetter =>
    {
        bagetter.AddSqliteDatabase();
        bagetter.AddFileStorage();
    });
    var app = builder.Build();

    if (builder.Environment.IsDevelopment())
    {
        app.UseDeveloperExceptionPage();
    }

    app.UseStaticFiles();

    // Add BaGetter's endpoints.
    new BaGetterEndpointBuilder().MapEndpoints(app);

    var logger = app.Services.GetRequiredService<ILogger>();
    var elapsed = Stopwatch.StartNew();
    logger.Information("Applying database migrations");
    await app.RunMigrationsAsync();
    logger.InterpolatedInformation(
        $"Database migrations completed in {new { Elapsed = elapsed.Elapsed }}");
    logger.Information("Startup initialization completed; starting HTTP server");
    await app.RunAsync();
}
catch (Exception exception)
{
    Log.Fatal(exception, "BaGetter sample host terminated unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}
