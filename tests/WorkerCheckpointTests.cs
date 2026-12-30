using System.Text;
using System.Text.Json;
using WeaveNode.Models;
using WeaveNode.Services;
using Xunit;

namespace WeaveNode.Tests;

[CollectionDefinition("CurrentDirectory", DisableParallelization = true)]
public sealed class CurrentDirectoryCollection
{
}

[Collection("CurrentDirectory")]
public class WorkerCheckpointTests
{
    [Fact]
    public async Task PersistRecord_WritesCompleteResultBeforeReturning()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var store = new WorkerCheckpointStore(directory);
            var record = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Healthy);

            var written = await store.PersistRecordAsync("run-1", "worker-01", record);
            var loaded = await new WorkerCheckpointStore(directory)
                .LoadRecordsAsync("run-1", "worker-01");

            Assert.True(written);
            Assert.True(File.Exists(store.GetRecordPath(
                "run-1", "worker-01", record.ConfigHash)));
            Assert.Equal(ValidationPersistenceStatus.Persisted,
                loaded[record.ConfigHash].PersistenceStatus);
            Assert.NotNull(loaded[record.ConfigHash].FirstSeenAtUtc);
            Assert.Equal("worker-01", loaded[record.ConfigHash].WorkerId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PersistRecord_DoesNotWriteDuplicateFingerprintTwice()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var store = new WorkerCheckpointStore(directory);
            var record = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Healthy);

            Assert.True(await store.PersistRecordAsync("run-1", "worker-01", record));
            Assert.False(await store.PersistRecordAsync("run-1", "worker-01", record));

            var recordFiles = Directory.GetFiles(
                Path.Combine(directory, "run-1", "worker-01", "records"), "*.json");
            Assert.Single(recordFiles);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PersistRecord_DoesNotScanUnrelatedCheckpointFiles()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var store = new WorkerCheckpointStore(directory);
            var recordsDirectory = Path.Combine(
                directory, "run-1", "worker-01", "records");
            Directory.CreateDirectory(recordsDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(recordsDirectory, $"{new string('a', 64)}.json"),
                "{ invalid json");

            var record = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Healthy);

            Assert.True(await store.PersistRecordAsync("run-1", "worker-01", record));
            Assert.True(File.Exists(store.GetRecordPath(
                "run-1", "worker-01", record.ConfigHash)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PersistRecord_SerializesConcurrentWritesAndDeduplicatesFingerprints()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var store = new WorkerCheckpointStore(directory);
            var records = Enumerable.Range(1, 20)
                .Select(index => CreateRecord(
                    $"vless://id{index}@example.com:443?encryption=none#node",
                    ValidationStatus.Healthy))
                .ToList();
            var work = records
                .SelectMany(record => Enumerable.Range(0, 4)
                    .Select(_ => store.PersistRecordAsync("run-1", "worker-01", record)))
                .ToArray();

            await Task.WhenAll(work);

            var loaded = await store.LoadRecordsAsync("run-1", "worker-01");
            Assert.Equal(20, loaded.Count);
            Assert.Equal(20, Directory.GetFiles(
                Path.Combine(directory, "run-1", "worker-01", "records"), "*.json").Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LoadRecords_RecoversCompleteInterruptedTemporaryWrite()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var store = new WorkerCheckpointStore(directory);
            var record = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Healthy) with
            {
                WorkerId = "worker-01",
                PersistenceStatus = ValidationPersistenceStatus.Persisted,
                FirstSeenAtUtc = DateTimeOffset.UtcNow
            };
            var temporaryPath = store.GetRecordPath(
                "run-1", "worker-01", record.ConfigHash) + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(temporaryPath)!);
            var envelope = new WorkerCheckpointRecord(1, "run-1", "worker-01", record);
            await File.WriteAllTextAsync(
                temporaryPath,
                JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var loaded = await store.LoadRecordsAsync("run-1", "worker-01");

            Assert.Contains(record.ConfigHash, loaded.Keys);
            Assert.True(File.Exists(store.GetRecordPath(
                "run-1", "worker-01", record.ConfigHash)));
            Assert.False(File.Exists(temporaryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task IncompleteWorkerCanResumeAndRetryFailedConfiguration()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var store = new WorkerCheckpointStore(directory);
            var link = "vless://id@example.com:443?encryption=none#node";
            var failed = CreateRecord(link, ValidationStatus.Unhealthy) with
            {
                FailureCount = 1
            };

            await store.PersistRecordAsync("run-1", "worker-01", failed);
            await store.SaveManifestAsync(
                "run-1", "worker-01", [failed.ConfigHash], completed: false);
            var interruptedArtifact = await store.LoadArtifactAsync("run-1", "worker-01");

            Assert.NotNull(interruptedArtifact);
            Assert.False(interruptedArtifact!.Completed);
            Assert.Equal(ValidationStatus.Unhealthy, interruptedArtifact.Records.Single().Status);
            Assert.Equal(ValidationRetryStatus.RetryPending,
                interruptedArtifact.Records.Single().RetryStatus);

            var restartedStore = new WorkerCheckpointStore(directory);
            var recovered = CreateRecord(link, ValidationStatus.Healthy) with
            {
                FailureCount = 0
            };
            await restartedStore.PersistRecordAsync(
                "run-1", "worker-01", recovered, retryExisting: true);
            await restartedStore.SaveManifestAsync(
                "run-1", "worker-01", [recovered.ConfigHash], completed: true);
            var completedArtifact = await restartedStore.LoadArtifactAsync("run-1", "worker-01");

            Assert.NotNull(completedArtifact);
            Assert.True(completedArtifact!.Completed);
            Assert.Equal(ValidationStatus.Healthy, completedArtifact.Records.Single().Status);
            Assert.Equal(ValidationPersistenceStatus.Persisted,
                completedArtifact.Records.Single().PersistenceStatus);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PersistRecord_RejectsProtocolThatDoesNotMatchConfiguration()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var record = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Healthy) with
            {
                Protocol = "VMESS"
            };

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new WorkerCheckpointStore(directory).PersistRecordAsync(
                    "run-1", "worker-01", record));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Aggregate_RecoversIncompleteArtifactFromDurableWorkerCheckpoint()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var previousMockSetting = Environment.GetEnvironmentVariable("VPN_PIPELINE_MOCK_VALIDATION");
        var previousIncompleteSetting = Environment.GetEnvironmentVariable("PIPELINE_ALLOW_INCOMPLETE");
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            Environment.SetEnvironmentVariable("VPN_PIPELINE_MOCK_VALIDATION", "true");
            Environment.SetEnvironmentVariable("PIPELINE_ALLOW_INCOMPLETE", "false");

            const string link = "mock-vless://synthetic-1";
            var configHash = ConfigurationFingerprint.FromCanonicalText(
                ConfigurationFingerprint.Canonicalize(link));
            var configuration = new PipelineConfiguration(
                configHash, "VLESS", "127.0.0.1", 1, link);
            await new PipelineQueueStore().SaveAsync(
                new PipelineQueue(1, "run-1", 1, [configuration]));
            var record = CreateRecord(link, ValidationStatus.Healthy) with
            {
                Address = configuration.Address,
                Port = configuration.Port
            };
            var checkpointStore = new WorkerCheckpointStore();
            await checkpointStore.PersistRecordAsync("run-1", "worker-01", record);
            await checkpointStore.SaveManifestAsync(
                "run-1", "worker-01", [configHash], completed: true);

            var artifactStore = new ValidationArtifactStore();
            await artifactStore.SaveAsync(
                Path.Combine("worker-results", "worker-01.json"),
                new ValidationArtifact(
                    2, "run-1", "worker-01", DateTimeOffset.UtcNow, false, [], [configHash]));

            var result = await new ConfigurationPipelineCommands().AggregateAsync(CancellationToken.None);

            Assert.Equal(0, result);
            var checkpoint = await new PipelineCheckpointStore().LoadAsync();
            Assert.NotNull(checkpoint);
            Assert.Equal(ValidationStatus.Healthy, checkpoint!.Records.Single().Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VPN_PIPELINE_MOCK_VALIDATION", previousMockSetting);
            Environment.SetEnvironmentVariable("PIPELINE_ALLOW_INCOMPLETE", previousIncompleteSetting);
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveManifest_RejectsPartialWorkerOutput()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var store = new WorkerCheckpointStore(directory);
            var first = CreateRecord(
                "vless://first@example.com:443?encryption=none#first",
                ValidationStatus.Healthy);
            var second = CreateRecord(
                "vless://second@example.com:443?encryption=none#second",
                ValidationStatus.Healthy);
            await store.PersistRecordAsync("run-1", "worker-01", first);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveManifestAsync(
                "run-1",
                "worker-01",
                [first.ConfigHash, second.ConfigHash],
                completed: true));

            var artifact = await store.LoadArtifactAsync("run-1", "worker-01");
            Assert.Null(artifact);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task HealthyCheckpointProjectsToAllBase64SubscriptionAliases()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var record = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Healthy) with
            {
                Country = "United States",
                CountryCode = "US",
                CountryFlag = "US"
            };
            var checkpoint = new PipelineCheckpoint(
                1, DateTimeOffset.UtcNow, "run-1", [record]);

            var result = await new SubscriptionOutputPreparationService().PrepareAndPersistAsync(
                checkpoint, new UpdaterOptions(), CancellationToken.None);

            Assert.True(result.Publishable);
            var outputs = new[] { "my-sub.txt", "valid-servers.txt", "serversvalid.txt" };
            var contents = outputs.Select(File.ReadAllText).ToArray();
            Assert.All(contents, content =>
                Assert.NotEmpty(Encoding.UTF8.GetString(Convert.FromBase64String(content))));
            Assert.All(contents.Skip(1), content => Assert.Equal(contents[0], content));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LaterOutputFailureDoesNotLoseAlreadyPersistedHealthyRecord()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var healthy = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Healthy);
            var store = new WorkerCheckpointStore(Path.Combine(directory, "checkpoints"));
            await store.PersistRecordAsync("run-1", "worker-01", healthy);

            var failedPublication = await new SubscriptionOutputPreparationService().PrepareAndPersistAsync(
                new PipelineCheckpoint(
                    1,
                    DateTimeOffset.UtcNow,
                    "run-1",
                    [healthy with { Status = ValidationStatus.Unhealthy }]),
                new UpdaterOptions(),
                CancellationToken.None);
            var recovered = await new WorkerCheckpointStore(Path.Combine(directory, "checkpoints"))
                .LoadRecordsAsync("run-1", "worker-01");

            Assert.False(failedPublication.Publishable);
            Assert.Equal(ValidationStatus.Healthy, recovered[healthy.ConfigHash].Status);
            Assert.False(File.Exists("my-sub.txt"));
            Assert.False(File.Exists("valid-servers.txt"));
            Assert.False(File.Exists("serversvalid.txt"));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task OutputWriterRestoresPriorFilesAfterInterruptedReplacement()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var outputs = new[] { "my-sub.txt", "valid-servers.txt", "serversvalid.txt" };
            foreach (var path in outputs)
            {
                await File.WriteAllTextAsync(path, "new-partial-value");
                await File.WriteAllTextAsync(path + ".bak", "prior-valid-value");
            }
            await File.WriteAllTextAsync(
                ".subscription-output-transaction.json",
                JsonSerializer.Serialize(new
                {
                    Version = 1,
                    Files = outputs.Select(path => new { Path = path, Existed = true })
                }));
            var unhealthy = CreateRecord(
                "vless://id@example.com:443?encryption=none#node",
                ValidationStatus.Unhealthy);

            var result = await new SubscriptionOutputPreparationService().PrepareAndPersistAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "run-1", [unhealthy]),
                new UpdaterOptions(),
                CancellationToken.None);

            Assert.False(result.Publishable);
            Assert.All(outputs, path =>
                Assert.Equal("prior-valid-value", File.ReadAllText(path)));
            Assert.False(File.Exists(".subscription-output-transaction.json"));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static ValidationRecord CreateRecord(string link, ValidationStatus status)
    {
        var hash = ConfigurationFingerprint.FromCanonicalText(
            ConfigurationFingerprint.Canonicalize(link));
        return new ValidationRecord(
            hash,
            "VLESS",
            status,
            status == ValidationStatus.Healthy ? 25 : null,
            DateTimeOffset.UtcNow,
            1,
            status == ValidationStatus.Healthy ? 0 : 1,
            null,
            "worker-01",
            status == ValidationStatus.Healthy ? null : "health-check-failed",
            link,
            "node",
            "United States",
            "US",
            "US",
            "example.com",
            443);
    }
}
