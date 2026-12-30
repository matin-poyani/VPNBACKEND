using System.Text.Json.Serialization;

namespace WeaveNode.Models;

public sealed record StoredConfiguration(
    string Fingerprint,
    string Protocol,
    string Address,
    int Port,
    string OriginalLink,
    string Name,
    string Country,
    string CountryCode,
    string CountryFlag,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ValidationStatus Status,
    long? LatencyMs,
    DateTimeOffset FirstSeenAtUtc,
    DateTimeOffset? LastValidatedAtUtc,
    int ValidationVersion,
    int FailureCount,
    string? WorkerId,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ValidationRetryStatus RetryStatus,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ValidationPersistenceStatus PersistenceStatus,
    string? LastSeenPipelineRunId,
    bool IsCurrent,
    bool IsLegacyImport,
    string? RejectionReason)
{
    public List<ConfigurationValidationSample> ValidationHistory { get; init; } = [];
}

public sealed record ConfigurationValidationSample(
    DateTimeOffset ValidatedAtUtc,
    ValidationStatus Status,
    long? LatencyMs);

public sealed record ConfigurationCatalog(
    int Version,
    string RevisionId,
    DateTimeOffset UpdatedAtUtc,
    string? LastPipelineRunId,
    bool LegacyMigrationCompleted,
    int LegacyImportedCount,
    int LegacyRejectedCount,
    List<StoredConfiguration> Records);

public sealed record StorageFileDigest(string Path, string Sha256);

public sealed record StorageCheckpointDocument(
    int Version,
    string TransactionId,
    string? PipelineRunId,
    string State,
    string ConfigurationRevisionId,
    DateTimeOffset UpdatedAtUtc,
    int MasterConfigurationCount,
    int ProtocolConfigurationCount,
    List<StorageFileDigest> ExpectedFiles,
    string? Error);

public sealed record ProtocolStorageStatistics(
    int Version,
    string? PipelineRunId,
    DateTimeOffset UpdatedAtUtc,
    int UniqueConfigurationCount,
    int MasterConfigurationCount,
    int LegacyImportedCount,
    int LegacyRejectedCount,
    Dictionary<string, ProtocolStorageStatistic> Protocols);

public sealed record ProtocolStorageStatistic(
    int HealthyCount,
    int EligibleCount,
    int WrittenCount,
    int Limit,
    int CapacityRejectedCount,
    int InvalidCount);
