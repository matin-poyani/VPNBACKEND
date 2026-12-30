using System.Collections.Concurrent;
using System.Text.Json;
using WeaveNode.Models;

namespace WeaveNode.Services;

public sealed class ConfigurationPipelineCommands
{
    public async Task<int> CollectAsync(CancellationToken cancellationToken)
    {
        var configurations = new ConcurrentDictionary<string, PipelineConfiguration>(StringComparer.Ordinal);
        var sourceCount = 0;
        var successfulSourceCount = 0;
        var mockCountValue = Environment.GetEnvironmentVariable("VPN_PIPELINE_MOCK_CONFIG_COUNT");
        var mockConfigurationCount = string.IsNullOrWhiteSpace(mockCountValue)
            ? 0
            : ReadInt("VPN_PIPELINE_MOCK_CONFIG_COUNT", 0, 1, 1000);
        if (mockConfigurationCount > 0)
        {
            foreach (var index in Enumerable.Range(1, mockConfigurationCount))
            {
                var name = $"synthetic-{index:D4}";
                var link = $"mock-vless://{name}";
                var hash = ConfigurationFingerprint.FromCanonicalText(
                    ConfigurationFingerprint.Canonicalize(link));
                configurations.TryAdd(hash, new PipelineConfiguration(
                    hash, "VLESS", "127.0.0.1", 1, link, name));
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

            Dictionary<string, FailedSourceRecord> priorFailures;
            var sourceStateStore = new SourceRetryStateStore();
            try
            {
                priorFailures = await sourceStateStore.LoadAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                Console.WriteLine($"[Pipeline Collect] Failed-source state is invalid: {ex.Message}");
                return 1;
            }

            using var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var discovery = await new ConfigurationSourceDiscovery(httpClient).DiscoverAsync(cancellationToken);
            foreach (var warning in discovery.Warnings)
                Console.WriteLine($"[GitHub Discovery] {warning}");
            var allSources = urls
                .Concat(discovery.SourceUrls)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            sourceCount = allSources.Count;
            var parser = new SubscriptionConfigurationParser(httpClient);
            var options = new UpdaterOptions();
            var recoveredSources = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            var discoveredConfigLinks = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var failures = new ConcurrentDictionary<string, FailedSourceRecord>(
                priorFailures, StringComparer.Ordinal);
            var configuredSourceSuccesses = 0;
            var successfulSources = 0;
            await Parallel.ForEachAsync(
                allSources,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.SourceConcurrency,
                    CancellationToken = cancellationToken
                },
                async (url, token) =>
                {
                    var sourceId = SourceRetryStateStore.GetSourceId(url);
                    var isConfiguredSource = urls.Contains(url, StringComparer.Ordinal);
                    if (priorFailures.TryGetValue(sourceId, out var previousFailure) &&
                        previousFailure.NextRetryAtUtc > DateTimeOffset.UtcNow)
                    {
                        Console.WriteLine($"[Pipeline Collect] Source {sourceId} deferred until its retry window.");
                        return;
                    }

                    SubscriptionFetchOutcome? outcome = null;
                    for (var attempt = 1; attempt <= options.SourceMaxAttempts; attempt++)
                    {
                        outcome = await parser.ParseSubscriptionDetailedAsync(
                            url, TimeSpan.FromSeconds(options.SourceTimeoutSeconds), token);
                        if (outcome.Succeeded ||
                            outcome.FailureType is not (SourceFailureType.Timeout or
                                SourceFailureType.Network or SourceFailureType.HttpTransient) ||
                            attempt == options.SourceMaxAttempts)
                            break;

                        await Task.Delay(
                            TimeSpan.FromSeconds(options.SourceRetryBaseSeconds * attempt),
                            token);
                    }

                    if (outcome is null || !outcome.Succeeded)
                    {
                        var now = DateTimeOffset.UtcNow;
                        var failureType = outcome?.FailureType ?? SourceFailureType.Network;
                        var previousAttemptCount = priorFailures.TryGetValue(sourceId, out var prior)
                            ? prior.AttemptCount
                            : 0;
                        var attemptCount = previousAttemptCount +
                            (outcome is null ? options.SourceMaxAttempts : 1);
                        failures[sourceId] = new FailedSourceRecord(
                            sourceId,
                            failureType,
                            attemptCount,
                            prior?.FirstFailedAtUtc ?? now,
                            now,
                            GetNextRetryAt(failureType, attemptCount),
                            outcome?.ErrorCode ?? "NoParseOutcome");
                        Console.WriteLine(
                            $"[Pipeline Collect] Source {sourceId} failed: {outcome?.ErrorCode ?? "NoParseOutcome"}.");
                        return;
                    }

                    recoveredSources.TryAdd(sourceId, 0);
                    failures.TryRemove(sourceId, out _);
                    Interlocked.Increment(ref successfulSources);
                    if (isConfiguredSource)
                        Interlocked.Increment(ref configuredSourceSuccesses);

                    foreach (var node in outcome.Nodes)
                    {
                        var hash = ConfigurationFingerprint.FromVpnNode(node);
                        if (!isConfiguredSource)
                            discoveredConfigLinks.TryAdd(hash, node.OriginalLink);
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

            foreach (var sourceId in recoveredSources.Keys)
                failures.TryRemove(sourceId, out _);
            await sourceStateStore.SaveAsync(failures.Values, cancellationToken);
            await WriteSourceReportsAsync(
                urls, discovery.SourceUrls, allSources, discoveredConfigLinks, failures, cancellationToken);

            var sourceCoverage = urls.Count == 0
                ? 1.0
                : (double)configuredSourceSuccesses / urls.Count;
            successfulSourceCount = successfulSources;
            if (sourceCoverage < options.MinimumSourceCoverage)
            {
                Console.WriteLine(
                    $"[Pipeline Collect] Source coverage {sourceCoverage:P2} is below the required " +
                    $"{options.MinimumSourceCoverage:P2}; the queue was not written.");
                return 1;
            }
        }

        if (configurations.IsEmpty)
        {
            Console.WriteLine("[Pipeline Collect] Aborting: no valid configurations were collected.");
            return 1;
        }

        var maximumParallelWorkers = ReadInt(
            "VPN_MAX_PARALLEL_WORKERS",
            WorkerPartitioner.DefaultMaximumParallelWorkers,
            1,
            WorkerPartitioner.MaximumWorkerCount);
        var workerCount = WorkerPartitioner.ResolveWorkerCount(
            configurations.Count,
            Environment.GetEnvironmentVariable("VPN_WORKER_COUNT"),
            maximumParallelWorkers);
        Console.WriteLine(
            $"[Pipeline Collect] selected {workerCount} worker(s) for {configurations.Count} configuration(s); " +
            $"parallel_worker_limit={maximumParallelWorkers}.");
        var runId = Environment.GetEnvironmentVariable("VPN_PIPELINE_RUN_ID")
            ?? Guid.NewGuid().ToString("N");
        var orderedConfigurations = configurations.Values
            .OrderBy(configuration => configuration.ConfigHash, StringComparer.Ordinal)
            .ToList();
        var queue = new PipelineQueue(
            1,
            runId,
            workerCount,
            orderedConfigurations,
            sourceCount,
            successfulSourceCount);

        await new PipelineQueueStore().SaveAsync(queue, cancellationToken);
        Console.WriteLine(
            $"[Pipeline Collect] run={runId} configurations={queue.Configurations.Count} " +
            $"worker_count={workerCount}");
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
        var storage = new ConfigurationStorageService();
        var gitCheckpointPublisher = GitCheckpointPublisher.CreateFromEnvironment();
        if (gitCheckpointPublisher is null)
        {
            Console.WriteLine(
                "[Pipeline Validate] Git checkpoint branch is not configured; results will be saved locally.");
        }

        var expectedHashes = queue.Configurations
            .Where(configuration =>
                WorkerPartitioner.IsAssigned(configuration.ConfigHash, workerId, workerCount))
            .Select(configuration => configuration.ConfigHash)
            .OrderBy(hash => hash, StringComparer.Ordinal)
            .ToList();
        var assignedCount = expectedHashes.Count;
        await storage.SaveWorkerManifestAsync(
            queue.PipelineRunId,
            workerId,
            expectedHashes,
            completed: false,
            cancellationToken);
        if (gitCheckpointPublisher is not null)
        {
            await gitCheckpointPublisher.QueueCheckpointAsync(
                storage.GetWorkerManifestPath(queue.PipelineRunId, workerId),
                isConfiguration: false,
                force: true,
                cancellationToken);
        }

        var maximumParallelWorkers = ReadInt(
            "VPN_MAX_PARALLEL_WORKERS",
            WorkerPartitioner.DefaultMaximumParallelWorkers,
            1,
            WorkerPartitioner.MaximumWorkerCount);
        var defaultHealthConcurrency = Math.Max(1, Math.Min(32, 320 / maximumParallelWorkers));
        var healthConcurrency = ReadInt(
            "VPN_HEALTH_CONCURRENCY", defaultHealthConcurrency, 1, 64);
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
            : new ConfigurationConnectionValidator(
                tcpTimeout: TimeSpan.FromSeconds(2),
                proxyTimeout: TimeSpan.FromSeconds(proxyTimeoutSeconds),
                runtimeOnly: true);

        var leaseMinutes = ReadInt("VPN_WORKER_LEASE_MINUTES", 30, 1, 360);
        var completed = 0;

        await Parallel.ForEachAsync(
            queue.Configurations.Where(configuration =>
                WorkerPartitioner.IsAssigned(configuration.ConfigHash, workerId, workerCount)),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = healthConcurrency,
                CancellationToken = cancellationToken
            },
            async (configuration, token) =>
            {
                var prior = await storage.LoadWorkerRecordAsync(
                    queue.PipelineRunId, workerId, configuration.ConfigHash, token);
                if (prior is not null &&
                    prior.Status == ValidationStatus.Healthy &&
                    prior.PersistenceStatus == ValidationPersistenceStatus.Persisted)
                {
                    var skippedCount = Interlocked.Increment(ref completed);
                    if (skippedCount % 10 == 0 || skippedCount == assignedCount)
                        Console.WriteLine(
                            $"[Pipeline Validate] {workerId}: {skippedCount}/{assignedCount} " +
                            "(restored from checkpoint)");
                    return;
                }

                var now = DateTimeOffset.UtcNow;
                var processing = new ValidationRecord(
                    configuration.ConfigHash,
                    configuration.Protocol,
                    ValidationStatus.Processing,
                    null,
                    null,
                    (prior?.ValidationVersion ?? 0) + 1,
                    prior?.FailureCount ?? 0,
                    now.AddMinutes(leaseMinutes),
                    workerId,
                    null,
                    configuration.OriginalLink,
                    configuration.Name,
                    configuration.Country,
                    configuration.CountryCode,
                    configuration.CountryFlag,
                    configuration.Address,
                    configuration.Port,
                    prior?.FirstSeenAtUtc ?? now);

                var (isAlive, latency) = mockValidation
                    ? (true, 1L)
                    : await healthChecker!.ValidateConnectionAsync(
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
                await storage.PersistValidatedConfigurationAsync(
                    queue.PipelineRunId,
                    workerId,
                    result,
                    retryExisting: prior is not null,
                    token);
                if (!isAlive)
                {
                    Console.WriteLine(
                        $"[Pipeline Validate] {workerId}: {configuration.ConfigHash} " +
                        $"result={resultStatus}; retry={result.FailureCount}.");
                }

                if (gitCheckpointPublisher is not null)
                {
                    await gitCheckpointPublisher.QueueCheckpointAsync(
                        storage.GetWorkerRecordPath(
                            queue.PipelineRunId, workerId, configuration.ConfigHash),
                        cancellationToken: token);
                }

                var count = Interlocked.Increment(ref completed);
                if (count % 10 == 0 || count == assignedCount)
                    Console.WriteLine($"[Pipeline Validate] {workerId}: {count}/{assignedCount}");
            });

        if (completed != assignedCount)
            throw new InvalidDataException(
                $"Worker '{workerId}' ended without persisting every assigned configuration.");

        if (gitCheckpointPublisher is not null)
            await gitCheckpointPublisher.FlushAsync(cancellationToken);

        await storage.SaveWorkerManifestAsync(
            queue.PipelineRunId,
            workerId,
            expectedHashes,
            completed: true,
            cancellationToken);
        if (gitCheckpointPublisher is not null)
        {
            await gitCheckpointPublisher.QueueCheckpointAsync(
                storage.GetWorkerManifestPath(queue.PipelineRunId, workerId),
                isConfiguration: false,
                force: true,
                cancellationToken);
        }

        var completedArtifact = await storage.LoadWorkerArtifactAsync(
            queue.PipelineRunId, workerId, cancellationToken)
            ?? throw new InvalidDataException(
                $"Worker '{workerId}' checkpoint disappeared before artifact generation.");
        var artifact = new ValidationArtifact(
            completedArtifact.Version,
            completedArtifact.PipelineRunId,
            completedArtifact.WorkerId,
            completedArtifact.CompletedAtUtc,
            completedArtifact.Completed,
            completedArtifact.Records,
            completedArtifact.ExpectedConfigHashes);
        await new ValidationArtifactStore().SaveAsync(
            Path.Combine("worker-results", $"{workerId}.json"),
            artifact,
            cancellationToken);

        Console.WriteLine(
            $"[Pipeline Validate] worker={workerId} run={queue.PipelineRunId} assigned={assignedCount}");
        return 0;
    }

    public async Task<int> AggregateAsync(CancellationToken cancellationToken)
    {
        var queue = await new PipelineQueueStore().LoadAsync(cancellationToken);
        if (queue.Configurations.Count == 0)
        {
            Console.WriteLine("[Pipeline Aggregate] Aborting: queue contains no configurations.");
            return 1;
        }

        var workerCount = queue.WorkerCount;
        var artifacts = new List<ValidationArtifact>();
        var missing = new List<string>();
        var artifactStore = new ValidationArtifactStore();
        var configurationStorage = new ConfigurationStorageService();

        var workerIds = WorkerPartitioner.GenerateWorkerIds(workerCount);

        foreach (var workerId in workerIds)
        {
            var path = Path.Combine("worker-results", $"{workerId}.json");
            var expectedHashes = queue.Configurations
                .Where(configuration =>
                    WorkerPartitioner.IsAssigned(configuration.ConfigHash, workerId, workerCount))
                .Select(configuration => configuration.ConfigHash)
                .ToHashSet(StringComparer.Ordinal);
            try
            {
                ValidationArtifact? artifact = null;
                if (File.Exists(path))
                {
                    try
                    {
                        artifact = await artifactStore.LoadAsync(path, cancellationToken);
                    }
                    catch (Exception ex) when (
                        ex is IOException or JsonException or InvalidDataException)
                    {
                        Console.WriteLine(
                            $"[Pipeline Aggregate] Worker artifact {path} is unavailable: {ex.GetType().Name}; trying its durable checkpoint.");
                    }
                }

                if (artifact is null || !IsCompleteWorkerArtifact(
                        artifact, queue.PipelineRunId, workerId, expectedHashes))
                {
                    var durableArtifact = await configurationStorage.LoadWorkerArtifactAsync(
                        queue.PipelineRunId, workerId, cancellationToken);
                    if (durableArtifact is not null)
                        artifact = durableArtifact;
                }

                if (artifact is null || !IsCompleteWorkerArtifact(
                        artifact, queue.PipelineRunId, workerId, expectedHashes))
                {
                    Console.WriteLine($"[Pipeline Aggregate] Worker result is incomplete: {workerId}.");
                    missing.Add(workerId);
                    continue;
                }
                artifacts.Add(artifact);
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

        var checkpoint = new WorkerResultAggregator().Merge(
            queue.PipelineRunId,
            artifacts,
            queue.Configurations,
            queue.WorkerCount) with
        {
            SourceCount = queue.SourceCount,
            SuccessfulSourceCount = queue.SuccessfulSourceCount
        };
        if (ReadBool("VPN_PIPELINE_MOCK_VALIDATION", false))
        {
            await new PipelineCheckpointStore().SaveAsync(checkpoint, cancellationToken);
        }
        else
        {
            var checkpointStore = new PipelineCheckpointStore();
            await checkpointStore.SaveAsync(checkpoint, cancellationToken);
            var outputWriter = new SubscriptionOutputPreparationService();
            var outputResult = await outputWriter.PrepareAndPersistAsync(
                checkpoint,
                new UpdaterOptions(),
                cancellationToken);
            checkpoint = outputResult.Checkpoint;
            await checkpointStore.SaveAsync(checkpoint, cancellationToken);
            if (!outputResult.Publishable)
                return 1;

            var catalog = await configurationStorage.LoadCatalogAsync(cancellationToken);
            await new AndroidSubscriptionCatalogService().GenerateAndPublishAsync(
                catalog,
                cancellationToken);
        }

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

    public async Task<int> RestoreOutputsAsync(CancellationToken cancellationToken)
    {
        var storage = new ConfigurationStorageService();
        var recoveredStorage = await storage.RecoverOutputsAsync(cancellationToken);
        var checkpointStore = new PipelineCheckpointStore();
        var checkpoint = await checkpointStore.LoadAsync(cancellationToken);
        if (checkpoint is null)
        {
            if (recoveredStorage)
            {
                var catalog = await storage.LoadCatalogAsync(cancellationToken);
                await new AndroidSubscriptionCatalogService().GenerateAndPublishAsync(
                    catalog,
                    cancellationToken);
            }

            Console.WriteLine(recoveredStorage
                ? "[Pipeline Output Recovery] Subscription outputs were rebuilt from storage metadata."
                : "[Pipeline Output Recovery] No durable storage metadata or checkpoint found.");
            return recoveredStorage ? 0 : 1;
        }

        var output = await new SubscriptionOutputPreparationService().PrepareAndPersistAsync(
            checkpoint,
            new UpdaterOptions(),
            cancellationToken);
        await checkpointStore.SaveAsync(output.Checkpoint, cancellationToken);
        if (!output.Publishable)
        {
            Console.WriteLine(
                $"[Pipeline Output Recovery] Outputs were not replaced: {output.Status}.");
            return 1;
        }

        var restoredCatalog = await storage.LoadCatalogAsync(cancellationToken);
        await new AndroidSubscriptionCatalogService().GenerateAndPublishAsync(
            restoredCatalog,
            cancellationToken);
        Console.WriteLine("[Pipeline Output Recovery] Subscription output files were restored.");
        return 0;
    }

    public async Task<int> PublishAsync(bool publishAllTested, CancellationToken cancellationToken)
    {
        var checkpoint = await new PipelineCheckpointStore().LoadAsync(cancellationToken);
        if (checkpoint is null)
        {
            Console.WriteLine("[Pipeline Publish] No checkpoint found.");
            return 1;
        }

        var healthyOnly = checkpoint.Records.Where(record =>
            record.Status == ValidationStatus.Healthy);
        var recordsToPublish = publishAllTested
            ? checkpoint.Records.Where(record => record.Status is ValidationStatus.Healthy or
                ValidationStatus.Unhealthy or ValidationStatus.Failed or ValidationStatus.Timeout)
            : healthyOnly;
        var nodes = recordsToPublish.Select(record => new VpnNode
        {
            Protocol = record.Protocol,
            Address = record.Address,
            Port = record.Port,
            OriginalLink = record.OriginalLink ?? "",
            Name = record.Name ?? "",
            Country = record.Country,
            CountryCode = record.CountryCode,
            CountryFlag = record.CountryFlag,
            IsAlive = record.Status == ValidationStatus.Healthy,
            PingMs = record.LatencyMs ?? 0,
            PingType = "VPN RTT"
        }).ToList();

        var notifier = new TelegramSubscriptionPublisher();
        if (!notifier.IsConfigured)
        {
            Console.WriteLine("[Pipeline Publish] Telegram secrets are not configured.");
            return 1;
        }
        if (!await notifier.VerifyAsync(cancellationToken))
        {
            Console.WriteLine("[Pipeline Publish] Telegram verification failed.");
            return 1;
        }

        return await notifier.PublishAsync(
            nodes,
            cancellationToken,
            includeHealthStatus: publishAllTested,
            totalSources: checkpoint.SuccessfulSourceCount,
            totalNodes: checkpoint.Records.Count)
            ? 0
            : 1;
    }

    public async Task<int> RunLocalAsync(
        bool publishAllTested,
        CancellationToken cancellationToken)
    {
        var collectResult = await CollectAsync(cancellationToken);
        if (collectResult != 0)
            return collectResult;

        var queue = await new PipelineQueueStore().LoadAsync(cancellationToken);
        foreach (var workerId in WorkerPartitioner.GenerateWorkerIds(queue.WorkerCount))
        {
            var result = await ValidateAsync(workerId, cancellationToken);
            if (result != 0)
                return result;
        }

        var aggregateResult = await AggregateAsync(cancellationToken);
        if (aggregateResult != 0)
            return aggregateResult;

        var notifier = new TelegramSubscriptionPublisher();
        return notifier.IsConfigured
            ? await PublishAsync(publishAllTested, cancellationToken)
            : 0;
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

    private static bool IsCompleteWorkerArtifact(
        ValidationArtifact artifact,
        string pipelineRunId,
        string workerId,
        IReadOnlySet<string> expectedHashes)
    {
        if (artifact.Version is not (1 or 2) ||
            !artifact.Completed ||
            !string.Equals(artifact.PipelineRunId, pipelineRunId, StringComparison.Ordinal) ||
            !string.Equals(artifact.WorkerId, workerId, StringComparison.Ordinal))
            return false;

        var recordHashes = artifact.Records
            .Select(record => record.ConfigHash)
            .ToHashSet(StringComparer.Ordinal);
        if (!recordHashes.SetEquals(expectedHashes))
            return false;

        return artifact.Version < 2 ||
            artifact.ExpectedConfigHashes is not null &&
            artifact.ExpectedConfigHashes.ToHashSet(StringComparer.Ordinal)
                .SetEquals(expectedHashes);
    }

    private static bool ReadBool(string name, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    private static DateTimeOffset GetNextRetryAt(SourceFailureType failureType, int attemptCount)
    {
        var maximumSeconds = failureType is SourceFailureType.Timeout or
            SourceFailureType.Network or SourceFailureType.HttpTransient or
            SourceFailureType.RunBudgetExceeded ? 3600 : 86400;
        var baseSeconds = failureType is SourceFailureType.Timeout or
            SourceFailureType.Network or SourceFailureType.HttpTransient or
            SourceFailureType.RunBudgetExceeded ? 60 : 3600;
        var delay = Math.Min(maximumSeconds, baseSeconds * Math.Pow(2, Math.Min(attemptCount - 1, 10)));
        var jitter = Random.Shared.NextDouble() * 0.5 + 0.75;
        return DateTimeOffset.UtcNow.AddSeconds(Math.Min(maximumSeconds, delay * jitter));
    }

    private static async Task WriteSourceReportsAsync(
        IReadOnlyList<string> configuredSources,
        IReadOnlyList<string> discoveredSources,
        IReadOnlyList<string> allSources,
        IReadOnlyDictionary<string, string> discoveredConfigLinks,
        IReadOnlyDictionary<string, FailedSourceRecord> failures,
        CancellationToken cancellationToken)
    {
        await WriteLinesAtomicallyAsync(
            "github-discovered-sources.txt",
            discoveredSources.OrderBy(url => url, StringComparer.OrdinalIgnoreCase)
                .Prepend("# GitHub candidate files discovered in the latest updater run."),
            cancellationToken);
        await WriteLinesAtomicallyAsync(
            "github-discovered-configs.txt",
            discoveredConfigLinks.Values.OrderBy(link => link, StringComparer.Ordinal).Take(5000),
            cancellationToken);

        var sourceById = allSources
            .GroupBy(SourceRetryStateStore.GetSourceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var rows = new List<string>
        {
            "source_type,source_url,failure_type,error_code,attempt_count,next_retry_at_utc"
        };
        foreach (var failure in failures.Values.OrderBy(record => record.SourceId, StringComparer.Ordinal))
        {
            if (!sourceById.TryGetValue(failure.SourceId, out var source))
                continue;
            var sourceType = configuredSources.Contains(source, StringComparer.Ordinal)
                ? "configured"
                : "github";
            rows.Add(string.Join(",", Csv(sourceType), Csv(source), Csv(failure.FailureType.ToString()),
                Csv(failure.ErrorCode), failure.AttemptCount.ToString(
                    System.Globalization.CultureInfo.InvariantCulture), Csv(failure.NextRetryAtUtc.ToString("O"))));
        }
        await WriteLinesAtomicallyAsync("source-failures.csv", rows, cancellationToken);

        const int minimumAttemptsToDisable = 4;
        var disabledSources = configuredSources
            .Select(source => (Source: source, Id: SourceRetryStateStore.GetSourceId(source)))
            .Where(entry => failures.TryGetValue(entry.Id, out var failure) &&
                failure.AttemptCount >= minimumAttemptsToDisable &&
                failure.FailureType is SourceFailureType.HttpPermanent or
                    SourceFailureType.InvalidContent or SourceFailureType.EmptyContent)
            .ToDictionary(entry => entry.Id, entry => entry.Source, StringComparer.Ordinal);
        if (disabledSources.Count == 0 || !File.Exists("urls.txt"))
            return;

        var lines = await File.ReadAllLinesAsync("urls.txt", cancellationToken);
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var source = lines[i].Trim();
            var sourceId = SourceRetryStateStore.GetSourceId(source);
            if (source.Length == 0 || source.StartsWith("#", StringComparison.Ordinal) ||
                !disabledSources.TryGetValue(sourceId, out var configuredSource) ||
                !string.Equals(source, configuredSource, StringComparison.Ordinal) ||
                !failures.TryGetValue(sourceId, out var failure))
                continue;

            lines[i] = $"# disabled by updater sourceId={sourceId} attempts={failure.AttemptCount} " +
                $"reason={failure.FailureType}/{failure.ErrorCode} url={configuredSource}";
            changed = true;
        }

        if (changed)
            await WriteLinesAtomicallyAsync("urls.txt", lines, cancellationToken);
    }

    private static string Csv(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static async Task WriteLinesAtomicallyAsync(
        string path,
        IEnumerable<string> lines,
        CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(
                temporaryPath,
                lines,
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
