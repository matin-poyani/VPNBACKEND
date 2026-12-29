namespace VpnBackend.Models;

public sealed record ValidationArtifact(
    int Version,
    string PipelineRunId,
    string WorkerId,
    DateTimeOffset CompletedAtUtc,
    bool Completed,
    List<ValidationRecord> Records);
