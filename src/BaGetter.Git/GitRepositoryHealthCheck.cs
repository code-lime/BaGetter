using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace BaGetter.Git;

public sealed class GitRepositoryHealthCheck(
    IGitRepositoryClient repository,
    IOptions<GitRepositoryOptions> options = null,
    GitIndexCoordinator coordinator = null)
    : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var commitSha = options?.Value.UseIncrementalIndex == true
                ? await coordinator.SynchronizeAsync(force: true, cancellationToken)
                : await repository.UpdateAsync(cancellationToken);
            return HealthCheckResult.Healthy($"Git repository is current at {commitSha}");
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Unhealthy("Git repository synchronization failed", exception);
        }
    }
}
