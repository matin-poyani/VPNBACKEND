using System.Text.Json.Serialization;

namespace VpnBackend.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ValidationStatus
{
    Pending,
    Processing,
    Tested,
    Healthy,
    Unhealthy,
    Timeout,
    Failed,
    RetryPending
}

public sealed record PipelineConfiguration(
    string ConfigHash,
    string Protocol,
    string Address,
    int Port,
    string OriginalLink,
    string Name = "",
    string Country = "Unknown",
    string CountryCode = "",
    string CountryFlag = "🌍");

public sealed record ValidationRecord(
    string ConfigHash,
    string Protocol,
    ValidationStatus Status,
    long? LatencyMs,
    DateTimeOffset? LastTestedAtUtc,
    int ValidationVersion,
    int FailureCount,
    DateTimeOffset? ProcessingLeaseUntilUtc,
    string? WorkerId,
    string? ErrorCategory,
    string? OriginalLink,
    string? Name);

public sealed record PipelineCheckpoint(
    int Version,
    DateTimeOffset UpdatedAtUtc,
    string PipelineRunId,
    List<ValidationRecord> Records);

public sealed record PipelineQueue(
    int Version,
    string PipelineRunId,
    int WorkerCount,
    List<PipelineConfiguration> Configurations);
