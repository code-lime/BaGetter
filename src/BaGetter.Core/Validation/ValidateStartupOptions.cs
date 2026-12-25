using System;
using Microsoft.Extensions.Options;
using Serilog;

namespace BaGetter.Core;

/// <summary>
/// Validates BaGetter's options, used at startup.
/// </summary>
public class ValidateStartupOptions(
    IOptions<BaGetterOptions> root,
    IOptions<DatabaseOptions> database,
    IOptions<StorageOptions> storage,
    IOptions<MirrorOptions> mirror,
    IOptions<HealthCheckOptions> healthCheck,
    IOptions<StatisticsOptions> statistics,
    ILogger logger)
{
    public bool Validate()
    {
        try
        {
            // Access each option to force validations to run.
            // Invalid options will trigger an "OptionsValidationException" exception.
            _ = root.Value;
            _ = database.Value;
            _ = storage.Value;
            _ = mirror.Value;
            _ = healthCheck.Value;
            _ = statistics.Value;

#pragma warning disable CS0618 // Type or member is obsolete
            if (root.Value.MaxVersionsPerPackage > 0)
            {
                logger.Error("MaxVersionsPerPackage is deprecated and is not used. Please use MaxMajorVersions, MaxMinorVersions, MaxPatchVersions, and MaxPrereleaseVersions instead.");
            }
#pragma warning restore CS0618 // Type or member is obsolete

            return true;
        }
        catch (OptionsValidationException e)
        {
            foreach (var failure in e.Failures)
            {
                logger.InterpolatedError($"{new { OptionsFailure = failure }}");
            }

            logger.InterpolatedError(e, $"BaGet configuration is invalid.");
            return false;
        }
    }
}
