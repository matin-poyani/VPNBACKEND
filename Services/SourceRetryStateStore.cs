using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VpnBackend.Models;

namespace VpnBackend.Services;

public sealed class SourceRetryStateStore
{
    public const string FilePath = "failed-sources.json";
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public async Task<Dictionary<string, FailedSourceRecord>> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
            return new Dictionary<string, FailedSourceRecord>(StringComparer.Ordinal);

        await using var stream = File.OpenRead(FilePath);
        var state = await JsonSerializer.DeserializeAsync<SourceRetryState>(stream, JsonOptions, cancellationToken);
        if (state is null || state.Version != 1 || state.Failures is null)
            throw new InvalidDataException("Failed-source state is invalid or has an unsupported version.");

        return state.Failures
            .Where(record => !string.IsNullOrWhiteSpace(record.SourceId))
            .GroupBy(record => record.SourceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
    }

    public async Task SaveAsync(
        IEnumerable<FailedSourceRecord> failures,
        CancellationToken cancellationToken)
    {
        var temporaryPath = FilePath + ".tmp";
        var state = new SourceRetryState(
            1,
            DateTimeOffset.UtcNow,
            failures.OrderBy(record => record.SourceId, StringComparer.Ordinal).ToList());

        try
        {
            await using (var stream = new FileStream(
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
                // Preserve the original failure; a later run can remove this temporary file.
            }

            throw;
        }
    }

    public static string GetSourceId(string sourceUrl) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceUrl.Trim())));

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private sealed record SourceRetryState(
        int Version,
        DateTimeOffset UpdatedAtUtc,
        List<FailedSourceRecord> Failures);
}
