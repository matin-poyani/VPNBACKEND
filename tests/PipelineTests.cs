using WeaveNode.Models;
using WeaveNode.Services;
using Xunit;

namespace WeaveNode.Tests;

[Collection("CurrentDirectory")]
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
    public void TelegramTarget_PrefersGroupTargetOverLegacyChatId()
    {
        var previousGroupTarget = Environment.GetEnvironmentVariable("TELEGRAM_GROUP_CHAT_ID");
        var previousChatTarget = Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID");
        try
        {
            Environment.SetEnvironmentVariable(
                "TELEGRAM_GROUP_CHAT_ID", "https://t.me/vpnfreeiranin");
            Environment.SetEnvironmentVariable("TELEGRAM_CHAT_ID", "@channel");

            Assert.Equal(
                "https://t.me/vpnfreeiranin",
                TelegramBotConfiguration.ChatId);
            Assert.Equal(
                "@vpnfreeiranin",
                TelegramBotConfiguration.NormalizeChatTarget(
                    TelegramBotConfiguration.ChatId));
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "TELEGRAM_GROUP_CHAT_ID", previousGroupTarget);
            Environment.SetEnvironmentVariable(
                "TELEGRAM_CHAT_ID", previousChatTarget);
        }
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

    [Theory]
    [InlineData(8, "auto", 20, 8)]
    [InlineData(1000, "auto", 20, 20)]
    [InlineData(1000, "0", 20, 20)]
    [InlineData(1000, "auto", 100, 100)]
    [InlineData(8, "100", 20, 8)]
    [InlineData(1000, "5", 20, 5)]
    public void ResolveWorkerCount_UsesConfigurationCountAndParallelLimit(
        int configurationCount,
        string requestedWorkerCount,
        int maximumParallelWorkers,
        int expectedWorkerCount)
    {
        Assert.Equal(
            expectedWorkerCount,
            WorkerPartitioner.ResolveWorkerCount(
                configurationCount, requestedWorkerCount, maximumParallelWorkers));
    }

    [Fact]
    public void ResolveWorkerCount_RequiresManualCountToFitParallelLimit()
    {
        Assert.Throws<InvalidOperationException>(() =>
            WorkerPartitioner.ResolveWorkerCount(1000, "21", 20));
    }

    [Fact]
    public async Task CollectMockConfigurations_UsesCanonicalFingerprintsAndAutomaticWorkers()
    {
        var originalDirectory = Environment.CurrentDirectory;
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var previousMockCount = Environment.GetEnvironmentVariable("VPN_PIPELINE_MOCK_CONFIG_COUNT");
        var previousWorkerCount = Environment.GetEnvironmentVariable("VPN_WORKER_COUNT");
        var previousParallelLimit = Environment.GetEnvironmentVariable("VPN_MAX_PARALLEL_WORKERS");
        var previousRunId = Environment.GetEnvironmentVariable("VPN_PIPELINE_RUN_ID");
        Directory.CreateDirectory(directory);
        try
        {
            Environment.CurrentDirectory = directory;
            Environment.SetEnvironmentVariable("VPN_PIPELINE_MOCK_CONFIG_COUNT", "5");
            Environment.SetEnvironmentVariable("VPN_WORKER_COUNT", "auto");
            Environment.SetEnvironmentVariable("VPN_MAX_PARALLEL_WORKERS", "3");
            Environment.SetEnvironmentVariable("VPN_PIPELINE_RUN_ID", "test-run");

            Assert.Equal(0, await new ConfigurationPipelineCommands()
                .CollectAsync(CancellationToken.None));
            var queue = await new PipelineQueueStore().LoadAsync();

            Assert.Equal(5, queue.Configurations.Count);
            Assert.Equal(3, queue.WorkerCount);
            Assert.All(queue.Configurations, configuration =>
                Assert.Equal(
                    ConfigurationFingerprint.FromCanonicalText(
                        ConfigurationFingerprint.Canonicalize(configuration.OriginalLink)),
                    configuration.ConfigHash));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VPN_PIPELINE_MOCK_CONFIG_COUNT", previousMockCount);
            Environment.SetEnvironmentVariable("VPN_WORKER_COUNT", previousWorkerCount);
            Environment.SetEnvironmentVariable("VPN_MAX_PARALLEL_WORKERS", previousParallelLimit);
            Environment.SetEnvironmentVariable("VPN_PIPELINE_RUN_ID", previousRunId);
            Environment.CurrentDirectory = originalDirectory;
            Directory.Delete(directory, recursive: true);
        }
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

        var checkpoint = new WorkerResultAggregator().Merge(
            runId,
            new[] { artifact },
            new[] { configuration });

        Assert.Equal(ValidationStatus.Healthy, checkpoint.Records.Single().Status);
        Assert.Equal(120, checkpoint.Records.Single().LatencyMs);
        Assert.Equal("example.com", checkpoint.Records.Single().Address);
        Assert.Equal(443, checkpoint.Records.Single().Port);
    }

    [Fact]
    public void Aggregator_RejectsRecordsOutsideImmutableQueue()
    {
        var artifact = new ValidationArtifact(
            1,
            "run-1",
            "worker-01",
            DateTimeOffset.UtcNow,
            true,
            new List<ValidationRecord>
            {
                new("unexpected", "VLESS", ValidationStatus.Healthy, 10, DateTimeOffset.UtcNow,
                    1, 0, null, "worker-01", null, "vless://uuid@example.com:443", null)
            });

        Assert.Throws<InvalidDataException>(() => new WorkerResultAggregator().Merge(
            "run-1",
            new[] { artifact },
            new[]
            {
                new PipelineConfiguration(
                    "expected", "VLESS", "example.com", 443, "vless://uuid@example.com:443")
            }));
    }

    [Fact]
    public void Aggregator_RejectsWorkerArtifactMissingAssignedConfiguration()
    {
        var config = new PipelineConfiguration(
            ConfigurationFingerprint.FromCanonicalText("vless://id@example.com:443"),
            "VLESS",
            "example.com",
            443,
            "vless://id@example.com:443");
        var assignedWorker = WorkerPartitioner.ResolveWorkerId(config.ConfigHash, 10);
        var artifacts = WorkerPartitioner.GenerateWorkerIds(10)
            .Select(workerId =>
            {
                var expected = workerId == assignedWorker
                    ? new List<string> { config.ConfigHash }
                    : new List<string>();
                return new ValidationArtifact(
                    2,
                    "run-1",
                    workerId,
                    DateTimeOffset.UtcNow,
                    true,
                    new List<ValidationRecord>(),
                    expected);
            })
            .ToArray();

        Assert.Throws<InvalidDataException>(() => new WorkerResultAggregator().Merge(
            "run-1", artifacts, new[] { config }, workerCount: 10));
    }

    [Fact]
    public void Aggregator_RetainsUnhealthyLinksUntilOptionalPublication()
    {
        var config = new PipelineConfiguration(
            "hash", "VLESS", "example.com", 443, "vless://uuid@example.com:443", "original");
        var record = new ValidationRecord(
            config.ConfigHash, config.Protocol, ValidationStatus.Unhealthy, null,
            DateTimeOffset.UtcNow, 1, 1, null, "worker-01", null,
            config.OriginalLink, config.Name);
        var artifact = new ValidationArtifact(
            1, "run-1", "worker-01", DateTimeOffset.UtcNow, true, new List<ValidationRecord> { record });

        var checkpoint = new WorkerResultAggregator().Merge(
            "run-1",
            new[] { artifact },
            new[] { config });

        Assert.Equal(config.OriginalLink, checkpoint.Records.Single().OriginalLink);
        Assert.Equal(config.Name, checkpoint.Records.Single().Name);
    }

    [Fact]
    public async Task OutputWriter_PreservesExistingFilesWhenNoConfigurationsAreHealthy()
    {
        var originalDirectory = Environment.CurrentDirectory;
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Environment.CurrentDirectory = directory;
            const string priorSubscription = "prior-subscription";
            const string priorServers = "prior-servers";
            await File.WriteAllTextAsync("my-sub.txt", priorSubscription);
            await File.WriteAllTextAsync("valid-servers.txt", priorServers);
            await File.WriteAllTextAsync("serversvalid.txt", priorServers);
            var checkpoint = new PipelineCheckpoint(
                1,
                DateTimeOffset.UtcNow,
                "run-1",
                new List<ValidationRecord>
                {
                    new("hash", "VLESS", ValidationStatus.Unhealthy, null, DateTimeOffset.UtcNow,
                        1, 1, null, "worker-01", null, null, null)
                });

            var result = await new SubscriptionOutputPreparationService().PrepareAndPersistAsync(
                checkpoint,
                new UpdaterOptions(),
                CancellationToken.None);

            Assert.False(result.Publishable);
            Assert.Equal(priorSubscription, await File.ReadAllTextAsync("my-sub.txt"));
            Assert.Equal(priorServers, await File.ReadAllTextAsync("valid-servers.txt"));
            Assert.Equal(priorServers, await File.ReadAllTextAsync("serversvalid.txt"));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }
}
