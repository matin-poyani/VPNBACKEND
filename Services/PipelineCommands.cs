using System.Collections.Concurrent;
using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

public sealed class PipelineCommands
{
    public async Task<int> CollectAsync(CancellationToken cancellationToken)
    {
        var configurations = new ConcurrentDictionary<string, PipelineConfiguration>(StringComparer.Ordinal);
        var mockCountValue = Environment.GetEnvironmentVariable("VPN_PIPELINE_MOCK_CONFIG_COUNT");
        var mockConfigurationCount = string.IsNullOrWhiteSpace(mockCountValue)
            ? 0
            : ReadInt("VPN_PIPELINE_MOCK_CONFIG_COUNT", 0, 1, 1000);
        if (mockConfigurationCount > 0)
        {
            foreach (var index in Enumerable.Range(1, mockConfigurationCount))
            {
                var name = $"synthetic-{index:D4}";
                var hash = ConfigurationFingerprint.FromCanonicalText($"mock-vless://{name}");
                configurations.TryAdd(hash, new PipelineConfiguration(
                    hash, "VLESS", "127.0.0.1", 1, $"mock-vless://{name}", name));
            }
        }
        else
        {
            if (!File.Exists("urls.txt"))
            {
                Console.WriteLine("[Pipeline Collect] urls.txt was not found.");
                return 1;
            }

            var urls = (await File.ReadAllLinesAsync("urls.txt", cancellationToken))
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith("#", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            var parser = new SubscriptionParser(httpClient);
            await Parallel.ForEachAsync(
                urls,
                new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken },
                async (url, token) =>
                {
                    var outcome = await parser.ParseSubscriptionDetailedAsync(
                        url, TimeSpan.FromSeconds(15), token);
                    if (!outcome.Succeeded)
                        return;

                    foreach (var node in outcome.Nodes)
                    {
                        var hash = ConfigurationFingerprint.FromVpnNode(node);
                        var configuration = new PipelineConfiguration(
                            hash,
                            node.Protocol,
                            node.Address,
                            node.Port,
                            node.OriginalLink,
                            node.Name,
                            node.Country,
                            node.CountryCode,
                            node.CountryFlag);
                        configurations.TryAdd(hash, configuration);
                    }
                });
        }

        var workerCount = ReadInt("VPN_WORKER_COUNT", 100, 1, 256);
        var runId = Environment.GetEnvironmentVariable("VPN_PIPELINE_RUN_ID")
            ?? Guid.NewGuid().ToString("N");
        var queue = new PipelineQueue(
            1,
            runId,
            workerCount,
            configurations.Values
                .OrderBy(configuration => configuration.ConfigHash, StringComparer.Ordinal)
                .ToList());

        await new PipelineQueueStore().SaveAsync(queue, cancellationToken);
        Console.WriteLine(
            $"[Pipeline Collect] run={runId} configurations={queue.Configurations.Count} worker_count={workerCount}");
        return 0;
    }

    public async Task<int> ValidateAsync(string workerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workerId))
        {
            Console.WriteLine("[Pipeline Validate] --worker-id is required.");
            return 1;
        }

        var queue = await new PipelineQueueStore().LoadAsync(cancellationToken);
        var workerCount = queue.WorkerCount;
        var assigned = queue.Configurations
            .Where(configuration =>
                WorkerPartitioner.IsAssigned(configuration.ConfigHash, workerId, workerCount))
            .ToList();

        var healthConcurrency = ReadInt("VPN_HEALTH_CONCURRENCY", 32, 1, 64);
        var proxyTimeoutSeconds = ReadInt("VPN_PROXY_TIMEOUT_SECONDS", 15, 1, 120);
        var mockValidation = ReadBool("VPN_PIPELINE_MOCK_VALIDATION", false);
        if (mockValidation && queue.Configurations.Any(configuration =>
                !configuration.OriginalLink.StartsWith("mock-vless://", StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                "Mock validation only accepts synthetic mock-vless configurations.");
        }

        var healthChecker = mockValidation
            ? null
            : new HealthChecker(
                tcpTimeout: TimeSpan.FromSeconds(2),
                proxyTimeout: TimeSpan.FromSeconds(proxyTimeoutSeconds),
                runtimeOnly: true);

        var leaseMinutes = ReadInt("VPN_WORKER_LEASE_MINUTES", 30, 1, 360);
        var now = DateTimeOffset.UtcNow;
        var records = new ConcurrentBag<ValidationRecord>();
        var completed = 0;

        await Parallel.ForEachAsync(
            assigned,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = healthConcurrency,
                CancellationToken = cancellationToken
            },
            async (configuration, token) =>
            {
                var processing = new ValidationRecord(
                    configuration.ConfigHash,
                    configuration.Protocol,
                    ValidationStatus.Processing,
                    null,
                    null,
                    1,
                    0,
                    now.AddMinutes(leaseMinutes),
                    workerId,
                    null,
                    configuration.OriginalLink,
                    configuration.Name);
                records.Add(processing);

                var (isAlive, latency) = mockValidation
                    ? (true, 1L)
                    : await healthChecker!.CheckNodeAsync(
                        configuration.Address,
                        configuration.Port,
                        configuration.OriginalLink,
                        configuration.Protocol,
                        token);

                var resultStatus = isAlive
                    ? ValidationStatus.Healthy
                    : latency == -1
                        ? ValidationStatus.Unhealthy
                        : ValidationStatus.Failed;
                var result = processing with
                {
                    Status = resultStatus,
                    LatencyMs = isAlive ? latency : null,
                    LastTestedAtUtc = DateTimeOffset.UtcNow,
                    ProcessingLeaseUntilUtc = null,
                    FailureCount = isAlive ? 0 : processing.FailureCount + 1,
                    ErrorCategory = isAlive ? null : "health-check-failed"
                };
                records.Add(result);

                var count = Interlocked.Increment(ref completed);
                if (count % 500 == 0 || count == assigned.Count)
                    Console.WriteLine($"[Pipeline Validate] {workerId}: {count}/{assigned.Count}");
            });

        var latest = records
            .GroupBy(record => record.ConfigHash, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(record =>
                record.Status == ValidationStatus.Processing ? 0 : 1).First())
            .OrderBy(record => record.ConfigHash, StringComparer.Ordinal)
            .ToList();

        var outputDirectory = "worker-results";
        var artifact = new ValidationArtifact(
            1,
            queue.PipelineRunId,
            workerId,
            DateTimeOffset.UtcNow,
            true,
            latest);
        await new ValidationArtifactStore().SaveAsync(
            Path.Combine(outputDirectory, $"{workerId}.json"),
            artifact,
            cancellationToken);

        Console.WriteLine(
            $"[Pipeline Validate] worker={workerId} run={queue.PipelineRunId} assigned={assigned.Count}");
        return 0;
    }

    public async Task<int> AggregateAsync(CancellationToken cancellationToken)
    {
        var queue = await new PipelineQueueStore().LoadAsync(cancellationToken);
        var workerCount = queue.WorkerCount;
        var artifacts = new List<ValidationArtifact>();
        var missing = new List<string>();
        var artifactStore = new ValidationArtifactStore();

        var workerIds = WorkerPartitioner.DefaultWorkerIds;
        if (workerCount != 10)
            workerIds = Enumerable.Range(1, workerCount)
                .Select(index => $"worker-{index:D2}")
                .ToArray();

        foreach (var workerId in workerIds)
        {
            var path = Path.Combine("worker-results", $"{workerId}.json");
            if (!File.Exists(path))
            {
                missing.Add(workerId);
                continue;
            }

            try
            {
                artifacts.Add(await artifactStore.LoadAsync(path, cancellationToken));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                Console.WriteLine($"[Pipeline Aggregate] Invalid artifact {path}: {ex.Message}");
                missing.Add(workerId);
            }
        }

        if (missing.Count > 0 &&
            !ReadBool("PIPELINE_ALLOW_INCOMPLETE", false))
        {
            Console.WriteLine(
                $"[Pipeline Aggregate] Missing or failed worker artifacts: {string.Join(", ", missing)}");
            return 2;
        }

        var checkpoint = new PipelineAggregator().Merge(
            queue.PipelineRunId,
            artifacts,
            queue.Configurations);
        await new PipelineCheckpointStore().SaveAsync(checkpoint, cancellationToken);

        var healthyCount = checkpoint.Records.Count(record =>
            record.Status == ValidationStatus.Healthy);
        Console.WriteLine(
            $"[Pipeline Aggregate] run={queue.PipelineRunId} records={checkpoint.Records.Count} healthy={healthyCount}");
        return 0;
    }

    public async Task<int> MaintenanceAsync(CancellationToken cancellationToken)
    {
        var store = new PipelineCheckpointStore();
        var checkpoint = await store.LoadAsync(cancellationToken);
        if (checkpoint is null)
        {
            Console.WriteLine("[Pipeline Maintenance] No checkpoint found.");
            return 0;
        }

        await store.RecoverExpiredLeasesAsync(
            checkpoint,
            DateTimeOffset.UtcNow,
            cancellationToken);
        Console.WriteLine("[Pipeline Maintenance] Expired processing leases recovered.");
        return 0;
    }

    private static int ReadInt(string name, int defaultValue, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{name} must be between {minimum} and {maximum}.");
        return parsed;
    }

    private static bool ReadBool(string name, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
    }
}
