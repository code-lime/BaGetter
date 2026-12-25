using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace BaGetter.Core;

/// <summary>
/// Automatically binds configs to options.
/// </summary>
/// <typeparam name="TOptions">The options to bind to.</typeparam>
/// <param name="config">The configs to automatically bind to options.</param>
public class BindOptions<TOptions>(IConfiguration config)
    : IConfigureOptions<TOptions> where TOptions : class
{
    public void Configure(TOptions options) => config.Bind(options);
}
