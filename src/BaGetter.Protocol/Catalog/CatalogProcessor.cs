using System;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Protocol.Models;
using Serilog;

namespace BaGetter.Protocol.Catalog;

/// <summary>
/// Processes catalog leafs in chronological order.
/// </summary>    
/// <remarks>
/// See: <see href="https://docs.microsoft.com/en-us/nuget/api/catalog-resource"/><br/>
/// Based off: <see href="https://github.com/NuGet/NuGet.Services.Metadata/blob/3a468fe534a03dcced897eb5992209fdd3c4b6c9/src/NuGet.Protocol.Catalog/CatalogProcessor.cs"/>
/// </remarks>
/// <param name="cursor">Cursor to track successfully processed leafs. Leafs before the cursor are skipped.</param>
/// <param name="client">The client to interact with the catalog resource.</param>
/// <param name="leafProcessor">The leaf processor.</param>
/// <param name="options">The options to configure catalog processing.</param>
/// <param name="logger">The logger used for telemetry.</param>
public class CatalogProcessor(
    ICursor cursor,
    ICatalogClient client,
    ICatalogLeafProcessor leafProcessor,
    CatalogProcessorOptions options,
    ILogger logger)
{
    /// <summary>
    /// Discovers and downloads all of the catalog leafs after the current cursor value and before the maximum
    /// commit timestamp found in the settings. Each catalog leaf is passed to the catalog leaf processor in
    /// chronological order. After a commit is completed, its commit timestamp is written to the cursor, i.e. when
    /// transitioning from commit timestamp A to B, A is written to the cursor so that it never is processed again.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the task.</param>
    /// <returns>True if all of the catalog leaves found were processed successfully.</returns>
    public async Task<bool> ProcessAsync(CancellationToken cancellationToken = default)
    {
        var minCommitTimestamp = await GetMinCommitTimestamp(cancellationToken);
        logger.InterpolatedInformation(
            $"Using time bounds {new { Min = minCommitTimestamp }:O} (exclusive) to {new { Max = options.MaxCommitTimestamp }:O} (inclusive).");

        return await ProcessIndexAsync(minCommitTimestamp, cancellationToken);
    }

    private async Task<bool> ProcessIndexAsync(DateTimeOffset minCommitTimestamp, CancellationToken cancellationToken)
    {
        var index = await client.GetIndexAsync(cancellationToken);

        var pageItems = index.GetPagesInBounds(
            minCommitTimestamp,
            options.MaxCommitTimestamp);
        logger.InterpolatedInformation(
            $"{new { Pages = pageItems.Count }} pages were in the time bounds, out of {new { TotalPages = index.Items.Count }}.");

        var success = true;
        for (var i = 0; i < pageItems.Count; i++)
        {
            success = await ProcessPageAsync(minCommitTimestamp, pageItems[i], cancellationToken);
            if (!success)
            {
                logger.InterpolatedWarning(
                    $"{new { UnprocessedPages = pageItems.Count - i }} out of {new { Pages = pageItems.Count }} pages were left incomplete due to a processing failure.");
                break;
            }
        }

        return success;
    }

    private async Task<bool> ProcessPageAsync(
        DateTimeOffset minCommitTimestamp,
        CatalogPageItem pageItem,
        CancellationToken cancellationToken)
    {
        var page = await client.GetPageAsync(pageItem.CatalogPageUrl, cancellationToken);

        var leafItems = page.GetLeavesInBounds(
            minCommitTimestamp,
            options.MaxCommitTimestamp,
            options.ExcludeRedundantLeaves);
        logger.InterpolatedInformation(
            $"On page {new { Page = pageItem.CatalogPageUrl }}, {new { Leaves = leafItems.Count }} out of {new { TotalLeaves = page.Items.Count }} were in the time bounds.");

        DateTimeOffset? newCursor = null;
        var success = true;
        for (var i = 0; i < leafItems.Count; i++)
        {
            var leafItem = leafItems[i];

            if (newCursor.HasValue && newCursor.Value != leafItem.CommitTimestamp)
            {
                await cursor.SetAsync(newCursor.Value, cancellationToken);
            }

            newCursor = leafItem.CommitTimestamp;

            success = await ProcessLeafAsync(leafItem, cancellationToken);
            if (!success)
            {
                logger.InterpolatedWarning(
                    $"{new { UnprocessedLeaves = leafItems.Count - i }} out of {new { Leaves = leafItems.Count }} leaves were left incomplete due to a processing failure.");
                break;
            }
        }

        if (newCursor.HasValue && success)
        {
            await cursor.SetAsync(newCursor.Value, cancellationToken);
        }

        return success;
    }

    private async Task<bool> ProcessLeafAsync(CatalogLeafItem leafItem, CancellationToken cancellationToken)
    {
        bool success;
        try
        {
            if (leafItem.IsPackageDelete())
            {
                var packageDelete = await client.GetPackageDeleteLeafAsync(leafItem.CatalogLeafUrl, cancellationToken);
                success = await leafProcessor.ProcessPackageDeleteAsync(packageDelete, cancellationToken);
            }
            else if (leafItem.IsPackageDetails())
            {
                var packageDetails = await client.GetPackageDetailsLeafAsync(leafItem.CatalogLeafUrl, cancellationToken);
                success = await leafProcessor.ProcessPackageDetailsAsync(packageDetails, cancellationToken);
            }
            else
            {
                throw new NotSupportedException($"The catalog leaf type '{leafItem.Type}' is not supported.");
            }
        }
        catch (Exception exception)
        {
            logger.InterpolatedError(
                exception,
                $"An exception was thrown while processing leaf {new { LeafUrl = leafItem.CatalogLeafUrl }}.");
            success = false;
        }

        if (!success)
        {
            logger.InterpolatedWarning(
                $"Failed to process leaf {new { LeafUrl = leafItem.CatalogLeafUrl }} ({new { PackageId = leafItem.PackageId }} {new { PackageVersion = leafItem.PackageVersion }}, {new { LeafType = leafItem.Type }}).");
        }

        return success;
    }

    private async Task<DateTimeOffset> GetMinCommitTimestamp(CancellationToken cancellationToken)
    {
        var minCommitTimestamp = await cursor.GetAsync(cancellationToken);

        minCommitTimestamp = minCommitTimestamp
            ?? options.DefaultMinCommitTimestamp
            ?? options.MinCommitTimestamp;

        if (minCommitTimestamp.Value < options.MinCommitTimestamp)
        {
            minCommitTimestamp = options.MinCommitTimestamp;
        }

        return minCommitTimestamp.Value;
    }
}
