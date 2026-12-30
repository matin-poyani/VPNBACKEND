using WeaveNode.Models;

namespace WeaveNode.Services;

public sealed record ProtocolCapacitySelection(
    List<StoredConfiguration> Records,
    List<StoredConfiguration> MasterRecords,
    Dictionary<string, List<StoredConfiguration>> ProtocolRecords,
    Dictionary<string, ProtocolStorageStatistic> Statistics);

public sealed class ProtocolCapacityManager
{
    public ProtocolCapacitySelection Select(
        IReadOnlyCollection<StoredConfiguration> records,
        ConfigurationStorageOptions options)
    {
        var current = records
            .Where(record => record.IsCurrent)
            .Select(record =>
            {
                if (!VpnProtocolCatalog.TryResolveOutputProtocol(
                        record.Protocol, record.OriginalLink, out var protocol))
                    return record with { RejectionReason = "unsupported-or-mismatched-protocol" };

                return record with
                {
                    Protocol = protocol,
                    RejectionReason = IsStructuralRejection(record.RejectionReason)
                        ? record.RejectionReason
                        : null
                };
            })
            .ToList();

        var eligible = current
            .Where(record => record.RejectionReason is null && IsEligible(record, options))
            .ToList();
        var protocolOutputs = new Dictionary<string, List<StoredConfiguration>>(
            StringComparer.Ordinal);
        var selectedFingerprints = new HashSet<string>(StringComparer.Ordinal);
        var eligibleFingerprints = eligible
            .Select(record => record.Fingerprint)
            .ToHashSet(StringComparer.Ordinal);
        var statistics = new Dictionary<string, ProtocolStorageStatistic>(
            StringComparer.Ordinal);

        foreach (var protocol in VpnProtocolCatalog.ProtocolKeys)
        {
            var candidates = eligible
                .Where(record => record.Protocol == protocol)
                .OrderByDescending(record => StatusPriority(record.Status))
                .ThenBy(record => record.LatencyMs ?? long.MaxValue)
                .ThenByDescending(record => record.LastValidatedAtUtc ?? DateTimeOffset.MinValue)
                .ThenBy(record => record.Fingerprint, StringComparer.Ordinal)
                .ToList();
            var limit = options.MaximumConfigurationsPerProtocol[protocol];
            var selected = candidates.Take(limit).ToList();
            protocolOutputs.Add(protocol, selected);
            foreach (var record in selected)
                selectedFingerprints.Add(record.Fingerprint);

            var healthyCount = current.Count(record =>
                record.Protocol == protocol && record.Status == ValidationStatus.Healthy);
            var invalidCount = current.Count(record =>
                record.Protocol == protocol && record.RejectionReason is not null);
            statistics.Add(protocol, new ProtocolStorageStatistic(
                healthyCount,
                candidates.Count,
                selected.Count,
                limit,
                Math.Max(0, candidates.Count - selected.Count),
                invalidCount));
        }

        var normalizedRecords = records.Select(record =>
        {
            if (!record.IsCurrent)
                return record;
            if (!VpnProtocolCatalog.TryResolveOutputProtocol(
                    record.Protocol, record.OriginalLink, out var protocol))
                return record with { RejectionReason = "unsupported-or-mismatched-protocol" };

            var rejectionReason = IsStructuralRejection(record.RejectionReason)
                ? record.RejectionReason
                : !IsEligible(record, options)
                    ? "validation-policy"
                    : !eligibleFingerprints.Contains(record.Fingerprint)
                        ? "invalid-configuration"
                        : selectedFingerprints.Contains(record.Fingerprint)
                            ? null
                            : "protocol-capacity-limit";
            return record with { Protocol = protocol, RejectionReason = rejectionReason };
        }).ToList();

        return new ProtocolCapacitySelection(
            normalizedRecords,
            eligible.OrderBy(record => record.Fingerprint, StringComparer.Ordinal).ToList(),
            protocolOutputs,
            statistics);
    }

    private static bool IsEligible(
        StoredConfiguration record,
        ConfigurationStorageOptions options)
    {
        if (record.Status is ValidationStatus.Pending or ValidationStatus.Processing or
            ValidationStatus.RetryPending)
            return false;

        return !options.OnlyStoreHealthyConfigurations ||
            record.Status == ValidationStatus.Healthy;
    }

    private static bool IsStructuralRejection(string? reason) =>
        reason is "unsupported-or-mismatched-protocol" or "invalid-configuration";

    private static int StatusPriority(ValidationStatus status) => status switch
    {
        ValidationStatus.Healthy => 5,
        ValidationStatus.Tested => 4,
        ValidationStatus.Timeout => 3,
        ValidationStatus.Unhealthy => 2,
        ValidationStatus.Failed => 1,
        _ => 0
    };
}
