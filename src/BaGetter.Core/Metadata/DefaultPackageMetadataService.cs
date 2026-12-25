using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Protocol.Models;
using NuGet.Versioning;

namespace BaGetter.Core;

/// <inheritdoc/>
public class DefaultPackageMetadataService(
    IPackageService packages,
    RegistrationBuilder builder)
    : IPackageMetadataService
{
    /// <inheritdoc/>
    public async Task<BaGetterRegistrationIndexResponse> GetRegistrationIndexOrNullAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var packageVersions = await packages.FindPackagesAsync(packageId, cancellationToken);
        if (!packageVersions.Any())
        {
            return null;
        }

        return builder.BuildIndex(
            new PackageRegistration(
                packageId,
                packageVersions));
    }

    /// <inheritdoc/>
    public async Task<RegistrationLeafResponse> GetRegistrationLeafOrNullAsync(string id, NuGetVersion version, CancellationToken cancellationToken = default)
    {
        var package = await packages.FindPackageOrNullAsync(id, version, cancellationToken);
        if (package == null)
        {
            return null;
        }

        return builder.BuildLeaf(package);
    }
}
