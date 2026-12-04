namespace VpnBackend.Models;

public enum SourceFailureType
{
    Timeout,
    Network,
    HttpTransient,
    HttpPermanent,
    InvalidContent,
    EmptyContent,
    RunBudgetExceeded
}

public sealed record FailedSourceRecord(
    string SourceId,
    SourceFailureType FailureType,
    int AttemptCount,
    DateTimeOffset FirstFailedAtUtc,
    DateTimeOffset LastFailedAtUtc,
    DateTimeOffset NextRetryAtUtc,
    string ErrorCode);
