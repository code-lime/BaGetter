using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BaGetter.Core.Configuration;
using Microsoft.Extensions.Options;

namespace BaGetter.Core;

public class ApiKeyAuthenticationService(IOptionsSnapshot<BaGetterOptions> options)
    : IAuthenticationService
{
    public Task<bool> AuthenticateAsync(string apiKey, CancellationToken cancellationToken)
        => Task.FromResult(Authenticate(apiKey));

    private bool Authenticate(string apiKey)
    {
        // No authentication is necessary if there is no required API key.
        var apiKeyOption = string.IsNullOrEmpty(options.Value.ApiKey) ? null : options.Value.ApiKey;
        var apiKeys = options.Value.Authentication?.ApiKeys ?? [];
        if (apiKeyOption == null && apiKeys.Length == 0) return true;

        return apiKeyOption == apiKey || apiKeys.Any(x => x.Key.Equals(apiKey));
    }
}
