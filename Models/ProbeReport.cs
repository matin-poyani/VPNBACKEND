namespace VpnBackend.Models;

public sealed record ProbeReport(
    string ReportId,
    string ServerId,
    string NetworkType,
    bool Success,
    int? LatencyMs,
    long ObservedAtUnixMs = 0);

public sealed record ProbeReportBatch(IReadOnlyList<ProbeReport> Reports);

public sealed record ServerProbeRanking(
    string ServerId,
    string NetworkType,
    int SampleCount,
    double SuccessRate,
    int? MedianLatencyMs,
    DateTimeOffset UpdatedAtUtc);

internal sealed class DailyProbeAggregate
{
    public string ServerId { get; set; } = "";
    public string NetworkType { get; set; } = "";
    public DateOnly Day { get; set; }
    public int SuccessCount { get; set; }
    public int FailureCount { get; set; }
    public Dictionary<string, int> LatencyBuckets { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> ReportIds { get; set; } = new(StringComparer.Ordinal);
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
