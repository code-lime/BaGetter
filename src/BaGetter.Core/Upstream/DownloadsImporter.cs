using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace BaGetter.Core;

public class DownloadsImporter(
    IContext context,
    IPackageDownloadsSource downloadsSource,
    ILogger logger)
{
    private const int BatchSize = 200;

    public async Task ImportAsync(CancellationToken cancellationToken)
    {
        var packageDownloads = await downloadsSource.GetPackageDownloadsAsync();
        var packages = await context.Packages.CountAsync(cancellationToken);
        var batches = (packages / BatchSize) + 1;

        for (var batch = 0; batch < batches; batch++)
        {
            logger.InterpolatedInformation($"Importing batch {new { Batch = batch }}...");

            foreach (var package in await GetBatchAsync(batch, cancellationToken))
            {
                var packageId = package.Id.ToLowerInvariant();
                var packageVersion = package.NormalizedVersionString.ToLowerInvariant();

                if (!packageDownloads.TryGetValue(packageId, out var value) ||
                    !value.ContainsKey(packageVersion))
                {
                    continue;
                }

                package.Downloads = packageDownloads[packageId][packageVersion];
            }

            await context.SaveChangesAsync(cancellationToken);

            logger.InterpolatedInformation($"Imported batch {new { Batch = batch }}");
        }
    }

    private Task<List<Package>> GetBatchAsync(int batch, CancellationToken cancellationToken)
        => context.Packages
            .OrderBy(p => p.Key)
            .Skip(batch * BatchSize)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
}
