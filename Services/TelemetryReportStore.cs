using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

/// <summary>
/// Deduplicates event retries and stores aggregate counts without retaining event payloads.
/// </summary>
public sealed class TelemetryReportStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly TimeSpan EventIdRetention = TimeSpan.FromDays(30);
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TelemetryReportStore(IWebHostEnvironment environment)
    {
        _filePath = Path.Combine(environment.ContentRootPath, "data", "anonymous-telemetry.json");
    }

    /// <summary>Counts unseen event IDs once, then atomically persists only aggregate values.</summary>
    public async Task<TelemetrySnapshot> AddAsync(
        IReadOnlyList<TelemetryEvent> events,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await ReadAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var minimumEventTime = now.Subtract(EventIdRetention).ToUnixTimeMilliseconds();
            foreach (var oldId in state.ProcessedEventIds
                         .Where(item => item.Value < minimumEventTime)
                         .Select(item => item.Key)
                         .ToArray())
            {
                state.ProcessedEventIds.Remove(oldId);
            }

            foreach (var report in events)
            {
                if (!state.ProcessedEventIds.TryAdd(report.EventId, report.ObservedAtUnixMs))
                    continue;

                if (report.Kind == "install")
                {
                    state.InstallCount++;
                    Increment(state.InstallCountsByVersion, report.AppVersion);
                }
                else
                {
                    state.ErrorCount++;
                    var key = $"{report.AppVersion} / Android {report.AndroidApi} / {report.ErrorType}";
                    Increment(state.ErrorCountsByType, key);
                }

                state.UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(report.ObservedAtUnixMs);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var temporaryPath = $"{_filePath}.tmp";
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, _filePath, overwrite: true);
            return ToSnapshot(state);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoredTelemetryState> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return new StoredTelemetryState();

        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<StoredTelemetryState>(
                   stream, JsonOptions, cancellationToken)
               ?? new StoredTelemetryState();
    }

    private static TelemetrySnapshot ToSnapshot(StoredTelemetryState state) =>
        new(
            state.InstallCount,
            state.ErrorCount,
            new Dictionary<string, long>(state.InstallCountsByVersion, StringComparer.Ordinal),
            new Dictionary<string, long>(state.ErrorCountsByType, StringComparer.Ordinal),
            state.UpdatedAtUtc);

    private static void Increment(Dictionary<string, long> counts, string key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;
}
