using VpnBackend.Models;
using VpnBackend.Services;
using Xunit;

namespace VPN.API.Tests;

public class PipelineTests
{
    [Fact]
    public void Fingerprint_IsStable_AndIgnoresFragment()
    {
        var first = ConfigurationFingerprint.Canonicalize(
            "vless://uuid@example.com:443?security=tls&sni=example.com#first");
        var second = ConfigurationFingerprint.Canonicalize(
            "vless://uuid@example.com:443?sni=example.com&security=tls#second");

        Assert.Equal(first, second);
        Assert.Equal(
            ConfigurationFingerprint.FromCanonicalText(first),
            ConfigurationFingerprint.FromCanonicalText(second));
    }

    [Fact]
    public void WorkerPartition_IsDeterministicAndBalanced()
    {
        var assignments = Enumerable.Range(1, 1000)
            .Select(index =>
            {
                var hash = ConfigurationFingerprint.FromCanonicalText($"config-{index}");
                return WorkerPartitioner.ResolveWorkerId(hash, 10);
            })
            .ToList();

        Assert.InRange(assignments.Distinct(StringComparer.Ordinal).Count(), 2, 10);
        Assert.True(WorkerPartitioner.IsAssigned(
            ConfigurationFingerprint.FromCanonicalText("stable-config"),
            WorkerPartitioner.ResolveWorkerId(
                ConfigurationFingerprint.FromCanonicalText("stable-config"), 10),
            10));
    }

    [Fact]
    public void HundredWorkers_AreGeneratedDeterministically()
    {
        var workerIds = WorkerPartitioner.GenerateWorkerIds(100);

        Assert.Equal(100, workerIds.Count);
        Assert.Equal("worker-01", workerIds.First());
        Assert.Equal("worker-100", workerIds.Last());
        Assert.Equal(100, workerIds.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task CheckpointStore_UsesAtomicReplacement()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "checkpoint.json");
        var store = new PipelineCheckpointStore(path);
        var checkpoint = new PipelineCheckpoint(
            1,
            DateTimeOffset.UtcNow,
            "run-1",
            new List<ValidationRecord>
            {
                new("hash", "VLESS", ValidationStatus.Pending, null, null, 1, 0, null, null, null, null, null)
            });

        await store.SaveAsync(checkpoint);
        var loaded = await store.LoadAsync();

        Assert.NotNull(loaded);
        Assert.Equal("run-1", loaded!.PipelineRunId);
        Assert.False(File.Exists(path + ".tmp"));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void Aggregator_PrefersHealthyConflict()
    {
        var runId = "run-1";
        var hash = "abc";
        var configuration = new PipelineConfiguration(
            hash, "VLESS", "example.com", 443, "vless://uuid@example.com:443");
        var unhealthy = new ValidationRecord(
            hash, "VLESS", ValidationStatus.Unhealthy, null, DateTimeOffset.UtcNow, 1, 1, null, "worker-01", null, configuration.OriginalLink, null);
        var healthy = new ValidationRecord(
            hash, "VLESS", ValidationStatus.Healthy, 120, DateTimeOffset.UtcNow, 1, 0, null, "worker-02", null, configuration.OriginalLink, null);
        var artifact = new ValidationArtifact(
            1, runId, "worker-01", DateTimeOffset.UtcNow, true,
            new List<ValidationRecord> { unhealthy, healthy });

        var checkpoint = new PipelineAggregator().Merge(
            runId,
            new[] { artifact },
            new[] { configuration });

        Assert.Equal(ValidationStatus.Healthy, checkpoint.Records.Single().Status);
        Assert.Equal(120, checkpoint.Records.Single().LatencyMs);
    }
}
