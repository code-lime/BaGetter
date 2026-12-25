using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using Serilog;

namespace BaGetter.Core;

/// <remarks>See: <see href="https://github.com/NuGet/NuGet.Services.Metadata/blob/master/src/NuGet.Indexing/Downloads.cs"/></remarks>
public class PackageDownloadsJsonSource(HttpClient httpClient, ILogger logger) : IPackageDownloadsSource
{
    public const string PackageDownloadsV1Url = "https://nugetprod0.blob.core.windows.net/ng-search-data/downloads.v1.json";

    public async Task<Dictionary<string, Dictionary<string, long>>> GetPackageDownloadsAsync()
    {
        logger.Information("Fetching package downloads...");

        var results = new Dictionary<string, Dictionary<string, long>>();

        using var downloadsStream = await GetDownloadsStreamAsync();
        using var downloadStreamReader = new StreamReader(downloadsStream);
        using var jsonReader = new JsonTextReader(downloadStreamReader);
        logger.Information("Parsing package downloads...");

        jsonReader.Read();

        while (jsonReader.Read())
        {
            try
            {
                if (jsonReader.TokenType == JsonToken.StartArray)
                {
                    // TODO: This line reads the entire document into memory...
                    var record = JToken.ReadFrom(jsonReader);
                    var id = string.Intern(record[0].ToString().ToLowerInvariant());

                    // The second entry in each record should be an array of versions, if not move on to next entry.
                    // This is a check to safe guard against invalid entries.
                    if (record.Count() == 2 && record[1].Type != JTokenType.Array)
                    {
                        continue;
                    }

                    if (!results.TryGetValue(id, out var value))
                    {
                        value = new Dictionary<string, long>();
                        results.Add(id, value);
                    }

                    foreach (var token in record)
                    {
                        if (token != null && token.Count() == 2)
                        {
                            var version = string.Intern(NuGetVersion.Parse(token[0].ToString()).ToNormalizedString().ToLowerInvariant());
                            var downloads = token[1].ToObject<int>();
                            value[version] = downloads;
                        }
                    }
                }
            }
            catch (JsonReaderException e)
            {
                logger.InterpolatedError(e, $"Invalid entry in downloads.v1.json");
            }
        }

        logger.Information("Parsed package downloads");

        return results;
    }

    private async Task<Stream> GetDownloadsStreamAsync()
    {
        logger.Information("Downloading downloads.v1.json...");

        var fileStream = File.Open(Path.GetTempFileName(), FileMode.Create);
        var response = await httpClient.GetAsync(PackageDownloadsV1Url, HttpCompletionOption.ResponseHeadersRead);

        response.EnsureSuccessStatusCode();

        using (var networkStream = await response.Content.ReadAsStreamAsync())
        {
            await networkStream.CopyToAsync(fileStream);
        }

        fileStream.Seek(0, SeekOrigin.Begin);

        logger.Information("Downloaded downloads.v1.json");

        return fileStream;
    }
}
