using WeaveNode.Models;

namespace WeaveNode.Services;

public sealed class WorkerResultAggregator
{
    public PipelineCheckpoint Merge(
        string pipelineRunId,
        IEnumerable<ValidationArtifact> artifacts,
        IEnumerable<PipelineConfiguration> queueConfigurations,
        int workerCount = 0)
    {
        var now = DateTimeOffset.UtcNow;
        var merged = new Dictionary<string, ValidationRecord>(StringComparer.Ordinal);
        var runArtifacts = artifacts.ToList();
        var validWorkerIds = workerCount > 0
            ? WorkerPartitioner.GenerateWorkerIds(workerCount).ToHashSet(StringComparer.Ordinal)
            : null;
        var configurations = queueConfigurations.ToDictionary(
            configuration => configuration.ConfigHash,
            StringComparer.Ordinal);
        if (validWorkerIds is not null)
        {
            var actualWorkerIds = runArtifacts
                .Select(artifact => artifact.WorkerId)
                .ToHashSet(StringComparer.Ordinal);
            if (!actualWorkerIds.SetEquals(validWorkerIds) ||
                runArtifacts.Count != validWorkerIds.Count)
                throw new InvalidDataException(
                    "Worker artifacts do not contain exactly one result for every logical worker.");
        }

        foreach (var artifact in runArtifacts)
        {
            if (artifact.Version is not (1 or 2) || !artifact.Completed)
                throw new InvalidDataException(
                    $"Artifact worker '{artifact.WorkerId}' is incomplete or has an unsupported version.");
            if (validWorkerIds is not null && !validWorkerIds.Contains(artifact.WorkerId))
                throw new InvalidDataException(
                    $"Artifact worker '{artifact.WorkerId}' is not part of this queue.");
            if (!string.Equals(artifact.PipelineRunId, pipelineRunId, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Artifact worker '{artifact.WorkerId}' belongs to run '{artifact.PipelineRunId}', expected '{pipelineRunId}'.");

            var assignedHashes = workerCount > 0
                ? configurations.Keys
                    .Where(hash => WorkerPartitioner.IsAssigned(hash, artifact.WorkerId, workerCount))
                    .ToHashSet(StringComparer.Ordinal)
                : null;
            var artifactHashes = artifact.Records
                .Select(record => record.ConfigHash)
                .ToHashSet(StringComparer.Ordinal);
            if (assignedHashes is not null && !artifactHashes.SetEquals(assignedHashes))
                throw new InvalidDataException(
                    $"Artifact worker '{artifact.WorkerId}' does not cover its complete assigned partition.");
            if (artifact.Version >= 2 &&
                (artifact.ExpectedConfigHashes is null ||
                 !artifact.ExpectedConfigHashes.ToHashSet(StringComparer.Ordinal)
                     .SetEquals(assignedHashes ?? artifactHashes)))
                throw new InvalidDataException(
                    $"Artifact worker '{artifact.WorkerId}' has an invalid expected-configuration manifest.");

            foreach (var candidate in artifact.Records)
            {
                if (!configurations.TryGetValue(candidate.ConfigHash, out var configuration))
                    throw new InvalidDataException(
                        $"Artifact worker '{artifact.WorkerId}' contains a configuration outside the immutable queue.");
                if (!string.Equals(
                        candidate.Protocol, configuration.Protocol, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"Artifact worker '{artifact.WorkerId}' has a protocol mismatch for '{candidate.ConfigHash}'.");
                if (workerCount > 0 &&
                    !WorkerPartitioner.IsAssigned(candidate.ConfigHash, artifact.WorkerId, workerCount))
                    throw new InvalidDataException(
                        $"Artifact worker '{artifact.WorkerId}' contains a configuration assigned to another worker.");
                if (artifact.Version >= 2 &&
                    (candidate.PersistenceStatus != ValidationPersistenceStatus.Persisted ||
                     candidate.Status is ValidationStatus.Pending or ValidationStatus.Processing or
                         ValidationStatus.RetryPending))
                    throw new InvalidDataException(
                        $"Artifact worker '{artifact.WorkerId}' contains an unpersisted or incomplete result.");
                if (workerCount > 0 &&
                    candidate.WorkerId is not null &&
                    !string.Equals(candidate.WorkerId, artifact.WorkerId, StringComparison.Ordinal))
                    throw new InvalidDataException(
                        $"Artifact worker '{artifact.WorkerId}' contains a record owned by another worker.");

                var normalizedCandidate = candidate with
                {
                    Protocol = configuration.Protocol,
                    Address = configuration.Address,
                    Port = configuration.Port,
                    OriginalLink = configuration.OriginalLink,
                    Name = configuration.Name,
                    Country = configuration.Country,
                    CountryCode = configuration.CountryCode,
                    CountryFlag = configuration.CountryFlag
                };

                if (!merged.TryGetValue(normalizedCandidate.ConfigHash, out var existing))
                {
                    merged[normalizedCandidate.ConfigHash] = normalizedCandidate;
                    continue;
                }

                var candidateKey = CandidatePriority(normalizedCandidate);
                var existingKey = CandidatePriority(existing);
                if (candidateKey > existingKey ||
                    (candidateKey == existingKey &&
                     (normalizedCandidate.LastTestedAtUtc ?? DateTimeOffset.MinValue) >
                     (existing.LastTestedAtUtc ?? DateTimeOffset.MinValue)))
                {
                    merged[normalizedCandidate.ConfigHash] = normalizedCandidate;
                }
            }
        }

        foreach (var configuration in configurations.Values)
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
                    configuration.Name,
                    configuration.Country,
                    configuration.CountryCode,
                    configuration.CountryFlag,
                    configuration.Address,
                    configuration.Port);
            }
        }

        return new PipelineCheckpoint(
            1,
            now,
            pipelineRunId,
            merged.Values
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
