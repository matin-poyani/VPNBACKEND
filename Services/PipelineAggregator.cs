using VpnBackend.Models;

namespace VpnBackend.Services;

public sealed class PipelineAggregator
{
    public PipelineCheckpoint Merge(
        string pipelineRunId,
        IEnumerable<ValidationArtifact> artifacts,
        IEnumerable<PipelineConfiguration> queueConfigurations)
    {
        var now = DateTimeOffset.UtcNow;
        var merged = new Dictionary<string, ValidationRecord>(StringComparer.Ordinal);
        var runArtifacts = artifacts.ToList();

        foreach (var artifact in runArtifacts)
        {
            if (!string.Equals(artifact.PipelineRunId, pipelineRunId, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Artifact worker '{artifact.WorkerId}' belongs to run '{artifact.PipelineRunId}', expected '{pipelineRunId}'.");

            foreach (var candidate in artifact.Records)
            {
                if (!string.Equals(candidate.Protocol, candidate.Protocol, StringComparison.Ordinal))
                    continue;

                if (!merged.TryGetValue(candidate.ConfigHash, out var existing))
                {
                    merged[candidate.ConfigHash] = candidate;
                    continue;
                }

                var candidateKey = CandidatePriority(candidate);
                var existingKey = CandidatePriority(existing);
                if (candidateKey > existingKey ||
                    (candidateKey == existingKey &&
                     (candidate.LastTestedAtUtc ?? DateTimeOffset.MinValue) >
                     (existing.LastTestedAtUtc ?? DateTimeOffset.MinValue)))
                {
                    merged[candidate.ConfigHash] = candidate;
                }
            }
        }

        foreach (var configuration in queueConfigurations)
        {
            if (!merged.ContainsKey(configuration.ConfigHash))
            {
                merged[configuration.ConfigHash] = new ValidationRecord(
                    configuration.ConfigHash,
                    configuration.Protocol,
                    ValidationStatus.Pending,
                    null,
                    null,
                    1,
                    0,
                    null,
                    null,
                    null,
                    configuration.OriginalLink,
                    configuration.Name);
            }
        }

        return new PipelineCheckpoint(
            1,
            now,
            pipelineRunId,
            merged.Values
                .Select(record => record.Status == ValidationStatus.Healthy
                    ? record
                    : record with { OriginalLink = null, Name = null })
                .OrderBy(record => record.ConfigHash, StringComparer.Ordinal)
                .ToList());
    }

    private static int CandidatePriority(ValidationRecord record) => record.Status switch
    {
        ValidationStatus.Healthy => 50,
        ValidationStatus.Tested => 40,
        ValidationStatus.Timeout => 30,
        ValidationStatus.Unhealthy => 20,
        ValidationStatus.Failed => 10,
        _ => 0
    };
}
