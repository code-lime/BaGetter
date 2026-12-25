using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace BaGetter.Protocol.Catalog;

/// <summary>
/// A cursor implementation which stores the cursor in local file.<br/>
/// The cursor value is written to the file as a JSON object.
/// </summary>
/// <remarks>Based off: <see href="https://github.com/NuGet/NuGet.Services.Metadata/blob/3a468fe534a03dcced897eb5992209fdd3c4b6c9/src/NuGet.Protocol.Catalog/FileCursor.cs"/></remarks>
public class FileCursor(string path, ILogger logger) : ICursor
{
    public async Task<DateTimeOffset?> GetAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var file = File.OpenRead(path);
            var data = await JsonSerializer.DeserializeAsync<Data>(file, options: null, cancellationToken);
            logger.InterpolatedDebug($"Read cursor value {new { Cursor = data.Value }:O} from {new { Path = path }}.");
            return data.Value;
        }
        catch (Exception e) when (e is FileNotFoundException || e is JsonException)
        {
            return null;
        }
    }

    public Task SetAsync(DateTimeOffset value, CancellationToken cancellationToken)
    {
        var data = new Data { Value = value };
        var jsonString = JsonSerializer.Serialize(data);
        File.WriteAllText(path, jsonString);
        logger.InterpolatedDebug($"Wrote cursor value {new { Cursor = data.Value }:O} to {new { Path = path }}.");
        return Task.CompletedTask;
    }

    private class Data
    {
        [JsonPropertyName("value")]
        public DateTimeOffset Value { get; set; }
    }
}
