using System.Text.Json.Serialization;

namespace WeaveNode.Models;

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

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ValidationRetryStatus
{
    NotTracked,
    NotRequired,
    RetryPending,
    Exhausted
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ValidationPersistenceStatus
{
    NotTracked,
    Persisted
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
    string? Name,
    string Country = "Unknown",
    string CountryCode = "",
    string CountryFlag = "🌍",
    string Address = "",
    int Port = 0,
    DateTimeOffset? FirstSeenAtUtc = null,
    ValidationRetryStatus RetryStatus = ValidationRetryStatus.NotTracked,
    DateTimeOffset? NextRetryAtUtc = null,
    ValidationPersistenceStatus PersistenceStatus = ValidationPersistenceStatus.NotTracked);

public sealed record PipelineCheckpoint(
    int Version,
    DateTimeOffset UpdatedAtUtc,
    string PipelineRunId,
    List<ValidationRecord> Records,
    int SourceCount = 0,
    int SuccessfulSourceCount = 0);

public sealed record PipelineQueue(
    int Version,
    string PipelineRunId,
    int WorkerCount,
    List<PipelineConfiguration> Configurations,
    int SourceCount = 0,
    int SuccessfulSourceCount = 0);

public sealed record WorkerCheckpointRecord(
    int Version,
    string PipelineRunId,
    string WorkerId,
    ValidationRecord Record);

public sealed record WorkerCheckpointManifest(
    int Version,
    string PipelineRunId,
    string WorkerId,
    List<string> ExpectedConfigHashes,
    bool Completed,
    DateTimeOffset UpdatedAtUtc);
