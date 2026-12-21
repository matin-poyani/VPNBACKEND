namespace VpnBackend.Models;

/// <summary>A privacy-minimal app event; it intentionally contains no device identifier or raw log.</summary>
public sealed record TelemetryEvent(
    string EventId,
    string Kind,
    string AppVersion,
    int AndroidApi,
    string? ErrorType,
    long ObservedAtUnixMs = 0);

/// <summary>A bounded batch sent by an Android installation.</summary>
public sealed record TelemetryEventBatch(IReadOnlyList<TelemetryEvent> Events);

/// <summary>Aggregated values safe to publish to the project issue tracker.</summary>
public sealed record TelemetrySnapshot(
    long InstallCount,
    long ErrorCount,
    IReadOnlyDictionary<string, long> InstallCountsByVersion,
    IReadOnlyDictionary<string, long> ErrorCountsByType,
    DateTimeOffset? UpdatedAtUtc);

internal sealed class StoredTelemetryState
{
    public long InstallCount { get; set; }
    public long ErrorCount { get; set; }
    public Dictionary<string, long> InstallCountsByVersion { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> ErrorCountsByType { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> ProcessedEventIds { get; set; } = new(StringComparer.Ordinal);
    public DateTimeOffset? UpdatedAtUtc { get; set; }
}
