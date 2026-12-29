using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Telegram.Bot;
using VpnBackend.Models;
using VpnBackend.Services;

var channelHandle = TelegramConfig.ChannelHandle;
var arguments = args ?? Array.Empty<string>();
var publishAllTested = arguments.Contains("--publish-all-tested", StringComparer.OrdinalIgnoreCase) ||
    string.Equals(
        Environment.GetEnvironmentVariable("PUBLISH_ALL_TESTED_CONFIGS"),
        "true",
        StringComparison.OrdinalIgnoreCase);

ConfigureProxyEnvironment();

if (arguments.Contains("--serve-api", StringComparer.OrdinalIgnoreCase))
{
    // Keep the updater executable and the long-running report API as separate run modes.
    await VpnBackend.ProbeReportApi.RunAsync();
    return 0;
}

if (arguments.Contains("--test-telegram", StringComparer.OrdinalIgnoreCase) ||
    arguments.Contains("--telegram-check", StringComparer.OrdinalIgnoreCase))
{
    await RunTelegramSmokeTestAsync();
    return 0;
}

var pipelineMode = arguments.FirstOrDefault(argument =>
    argument.Equals("collect", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("validate", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("aggregate", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("publish", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("maintenance", StringComparison.OrdinalIgnoreCase));

if (!string.IsNullOrWhiteSpace(pipelineMode))
{
    var commands = new PipelineCommands();
    using var pipelineCancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        pipelineCancellation.Cancel();
    };

    if (pipelineMode.Equals("collect", StringComparison.OrdinalIgnoreCase))
        return await commands.CollectAsync(pipelineCancellation.Token);

    if (pipelineMode.Equals("validate", StringComparison.OrdinalIgnoreCase))
    {
        var workerIndex = Array.FindIndex(arguments,
            argument => argument.Equals("--worker-id", StringComparison.OrdinalIgnoreCase));
        var workerId = workerIndex >= 0 && workerIndex + 1 < arguments.Length
            ? arguments[workerIndex + 1]
            : Environment.GetEnvironmentVariable("VPN_WORKER_ID");
        return await commands.ValidateAsync(workerId ?? "", pipelineCancellation.Token);
    }

    if (pipelineMode.Equals("aggregate", StringComparison.OrdinalIgnoreCase))
        return await commands.AggregateAsync(pipelineCancellation.Token);

    if (pipelineMode.Equals("maintenance", StringComparison.OrdinalIgnoreCase))
        return await commands.MaintenanceAsync(pipelineCancellation.Token);

    if (pipelineMode.Equals("publish", StringComparison.OrdinalIgnoreCase))
    {
        var checkpoint = await new PipelineCheckpointStore().LoadAsync(pipelineCancellation.Token);
        if (checkpoint is null)
        {
            Console.WriteLine("[Pipeline Publish] No checkpoint found.");
            return 1;
        }

        var healthyNodes = checkpoint.Records
            .Where(record => record.Status == ValidationStatus.Healthy)
            .Select(record => new VpnNode
            {
                Protocol = record.Protocol,
                OriginalLink = record.OriginalLink ?? "",
                Name = record.Name ?? "",
                IsAlive = true,
                PingMs = record.LatencyMs ?? 0,
                PingType = "VPN RTT"
            })
            .ToList();

        var notifier = new TelegramNotifier();
        if (!notifier.IsConfigured)
        {
            Console.WriteLine("[Pipeline Publish] Telegram secrets are not configured.");
            return 1;
        }

        return await notifier.PublishAsync(
            healthyNodes,
            pipelineCancellation.Token,
            includeHealthStatus: true)
            ? 0
            : 1;
    }
}

Console.WriteLine("╔════════════════════════════════════════╗");
Console.WriteLine("║   VPN Subscription Updater Started     ║");
Console.WriteLine("╚════════════════════════════════════════╝\n");

var updaterOptions = new UpdaterOptions();
using var stopSource = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopSource.Cancel();
};
using var budgetSource = new CancellationTokenSource(
    TimeSpan.FromMinutes(updaterOptions.RunBudgetMinutes));
using var cycleSource = CancellationTokenSource.CreateLinkedTokenSource(
    stopSource.Token, budgetSource.Token);

return await RunCycleAsync(channelHandle, publishAllTested, updaterOptions, cycleSource.Token);

static async Task<int> RunCycleAsync(
    string channelHandle,
    bool publishAllTested,
    UpdaterOptions options,
    CancellationToken cancellationToken)
{
    var totalTimer = Stopwatch.StartNew();
    var metrics = new Dictionary<string, long>(StringComparer.Ordinal);
    var sourceStore = new SourceRetryStateStore();
    var failureRecords = new ConcurrentDictionary<string, FailedSourceRecord>(StringComparer.Ordinal);
    await WriteRunMarkerAsync(false, "running", metrics);

    if (!File.Exists("urls.txt"))
    {
        Console.WriteLine("✗ فایل urls.txt پیدا نشد.");
        await WriteRunMarkerAsync(false, "missing-sources-file", metrics);
        return 1;
    }

    var configuredSourceUrls = (await File.ReadAllLinesAsync("urls.txt", cancellationToken))
        .Select(line => line.Trim())
        .Where(line => line.Length > 0 && !line.StartsWith("#", StringComparison.Ordinal))
        .Distinct(StringComparer.Ordinal)
        .ToList();

    using var httpClient = CreateHttpClient(Timeout.InfiniteTimeSpan);
    var discovery = await new GitHubSourceDiscovery(httpClient).DiscoverAsync(cancellationToken);
    foreach (var warning in discovery.Warnings)
        Console.WriteLine($"[GitHub Discovery] {warning}");

    var sourceUrls = configuredSourceUrls
        .Concat(discovery.SourceUrls)
        .Distinct(StringComparer.Ordinal)
        .ToList();
    var discoveredSourceIds = discovery.SourceUrls
        .Select(SourceRetryStateStore.GetSourceId)
        .ToHashSet(StringComparer.Ordinal);
    Console.WriteLine(
        $"[GitHub Discovery] Found {discovery.SourceUrls.Count} candidate source files; " +
        $"{configuredSourceUrls.Count} configured sources remain the publication coverage baseline.");
    Console.WriteLine($"📡 خواندن {sourceUrls.Count} لینک منبع...\n");
    Dictionary<string, FailedSourceRecord> previousFailures;
    try
    {
        previousFailures = await sourceStore.LoadAsync(cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or JsonException)
    {
        Console.WriteLine($"[State Error] Failed-source state cannot be read ({ex.GetType().Name}); outputs are preserved.");
        await WriteRunMarkerAsync(false, "invalid-source-state", metrics);
        return 1;
    }

    foreach (var failure in previousFailures.Values)
        failureRecords.TryAdd(failure.SourceId, failure);

    var activeSourceIds = sourceUrls
        .Select(SourceRetryStateStore.GetSourceId)
        .ToHashSet(StringComparer.Ordinal);
    foreach (var oldFailure in failureRecords.Keys)
    {
        if (!activeSourceIds.Contains(oldFailure))
            failureRecords.TryRemove(oldFailure, out _);
    }

    var parser = new SubscriptionParser(httpClient);
    using var geoService = new GeoIPService();
    var healthChecker = new HealthChecker(
        tcpTimeout: TimeSpan.FromSeconds(2),
        proxyTimeout: TimeSpan.FromSeconds(15),
        runtimeOnly: options.RuntimeOnlyHealthCheck);
    var deduplicatedNodesByKey = new ConcurrentDictionary<string, VpnNode>(StringComparer.Ordinal);
    var completedSourceIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
    var successfulSourceIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
    var discoveredConfigLinks = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
    var unsupportedProtocolSourceCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var configuredSourceIds = configuredSourceUrls
        .Select(SourceRetryStateStore.GetSourceId)
        .ToHashSet(StringComparer.Ordinal);
    var sourceSuccessCount = 0;
    var configuredSourceSuccessCount = 0;
    var sourceSkippedCount = 0;
    var totalFetchedNodeCount = 0;
    long sourceDownloadMilliseconds = 0;
    long sourceParseMilliseconds = 0;
    long sourceDeduplicationMilliseconds = 0;
    var sourceTimer = Stopwatch.StartNew();

    try
    {
        await Parallel.ForEachAsync(
            sourceUrls,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.SourceConcurrency,
                CancellationToken = cancellationToken
            },
            async (url, token) =>
            {
                var sourceId = SourceRetryStateStore.GetSourceId(url);
                completedSourceIds.TryAdd(sourceId, 0);

                if (failureRecords.TryGetValue(sourceId, out var previousFailure) &&
                    previousFailure.NextRetryAtUtc > DateTimeOffset.UtcNow)
                {
                    Interlocked.Increment(ref sourceSkippedCount);
                    Console.WriteLine($"[Sources] {sourceId} deferred until {previousFailure.NextRetryAtUtc:O}.");
                    return;
                }

                SubscriptionFetchOutcome? outcome = null;
                var attempt = 0;
                while (attempt < options.SourceMaxAttempts)
                {
                    token.ThrowIfCancellationRequested();
                    attempt++;
                    outcome = await parser.ParseSubscriptionDetailedAsync(
                        url, TimeSpan.FromSeconds(options.SourceTimeoutSeconds), token);
                    Interlocked.Add(ref sourceDownloadMilliseconds, outcome.DownloadMilliseconds);
                    Interlocked.Add(ref sourceParseMilliseconds, outcome.ParseMilliseconds);
                    if (outcome.Succeeded)
                        break;

                    if (!IsTransientSourceFailure(outcome.FailureType!.Value) ||
                        attempt >= options.SourceMaxAttempts)
                        break;

                    var retryDelay = GetRetryDelay(attempt, options.SourceRetryBaseSeconds);
                    Console.WriteLine($"[Sources] {sourceId} transient {outcome.ErrorCode}; retrying after {retryDelay.TotalSeconds:F1}s.");
                    await Task.Delay(retryDelay, token);
                }

                if (outcome is null)
                    throw new InvalidOperationException("Source fetch completed without a result.");

                foreach (var unsupportedProtocol in outcome.UnsupportedProtocols ?? Array.Empty<string>())
                    unsupportedProtocolSourceCounts.AddOrUpdate(unsupportedProtocol, 1, static (_, count) => count + 1);

                if (outcome.Succeeded)
                {
                    failureRecords.TryRemove(sourceId, out _);
                    successfulSourceIds.TryAdd(sourceId, 0);
                    if (configuredSourceIds.Contains(sourceId))
                        Interlocked.Increment(ref configuredSourceSuccessCount);
                    var deduplicationTimer = Stopwatch.StartNew();
                    foreach (var node in outcome.Nodes)
                    {
                        deduplicatedNodesByKey.TryAdd(node.GetDeduplicationKey(), node);
                        if (discoveredSourceIds.Contains(sourceId) &&
                            discoveredConfigLinks.Count < 5000)
                            discoveredConfigLinks.TryAdd(node.GetDeduplicationKey(), node.OriginalLink);
                    }
                    deduplicationTimer.Stop();
                    Interlocked.Add(ref sourceDeduplicationMilliseconds, deduplicationTimer.ElapsedMilliseconds);
                    Interlocked.Add(ref totalFetchedNodeCount, outcome.Nodes.Count);
                    Interlocked.Increment(ref sourceSuccessCount);
                }
                else
                {
                    var now = DateTimeOffset.UtcNow;
                    var firstFailure = failureRecords.TryGetValue(sourceId, out var previous)
                        ? previous.FirstFailedAtUtc
                        : now;
                    var attemptTotal = (previous?.AttemptCount ?? 0) + attempt;
                    var nextRetry = now.Add(GetNextRetryDelay(outcome.FailureType!.Value, attemptTotal));
                    failureRecords[sourceId] = new FailedSourceRecord(
                        sourceId,
                        outcome.FailureType.Value,
                        attemptTotal,
                        firstFailure,
                        now,
                        nextRetry,
                        outcome.ErrorCode);
                    Console.WriteLine($"[Sources] {sourceId} failed ({outcome.FailureType}, {outcome.ErrorCode}); retry due {nextRetry:O}.");
                }
            });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        MarkUnprocessedSourcesForRetry(sourceUrls, successfulSourceIds.Keys, failureRecords);
        await sourceStore.SaveAsync(failureRecords.Values, CancellationToken.None);
        await WriteDiscoveryReportsAsync(
            configuredSourceUrls,
            discovery.SourceUrls,
            sourceUrls,
            failureRecords,
            discoveredConfigLinks,
            allowSourceDisabling: false);
        sourceTimer.Stop();
        metrics["source_ms"] = sourceTimer.ElapsedMilliseconds;
        metrics["sources_completed"] = completedSourceIds.Count;
        metrics["sources_total"] = sourceUrls.Count;
        Console.WriteLine("[Run] Time budget or cancellation reached during source collection; previous outputs remain unchanged.");
        await WriteRunMarkerAsync(false, "source-stage-incomplete", metrics);
        return 1;
    }

    sourceTimer.Stop();
    metrics["source_ms"] = sourceTimer.ElapsedMilliseconds;
    metrics["sources_completed"] = sourceSuccessCount + sourceSkippedCount;
    metrics["sources_total"] = sourceUrls.Count;
    metrics["sources_failed"] = failureRecords.Count;
    metrics["github_discovered_sources"] = discovery.SourceUrls.Count;
    metrics["nodes_fetched"] = totalFetchedNodeCount;
    metrics["source_download_ms"] = sourceDownloadMilliseconds;
    metrics["source_parse_ms"] = sourceParseMilliseconds;
    metrics["dedup_ms"] = sourceDeduplicationMilliseconds;
    await sourceStore.SaveAsync(failureRecords.Values, CancellationToken.None);
    var disabledSourceCount = await WriteDiscoveryReportsAsync(
        configuredSourceUrls,
        discovery.SourceUrls,
        sourceUrls,
        failureRecords,
        discoveredConfigLinks,
        allowSourceDisabling: true);
    Console.WriteLine(
        $"[Metrics] sources elapsed={sourceTimer.ElapsedMilliseconds}ms total={sourceUrls.Count} " +
        $"download={sourceDownloadMilliseconds}ms parse={sourceParseMilliseconds}ms " +
        $"success={sourceSuccessCount} skipped={sourceSkippedCount} failed={failureRecords.Count} " +
        $"nodes={totalFetchedNodeCount} github_configs_saved={discoveredConfigLinks.Count} " +
        $"manual_sources_disabled={disabledSourceCount}");
    foreach (var (protocol, count) in unsupportedProtocolSourceCounts.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
    {
        var metricName = protocol.Replace('+', '_').Replace('-', '_').Replace('.', '_');
        metrics[$"unsupported_protocol_{metricName}"] = count;
        Console.WriteLine(
            $"[Unsupported Protocol] scheme={protocol} sources={count}; not tested because no compatible adapter supports this scheme or config variant.");
    }

    var sourceSuccessRatio = configuredSourceUrls.Count == 0
        ? sourceUrls.Count == 0 ? 0 : (double)sourceSuccessCount / sourceUrls.Count
        : (double)configuredSourceSuccessCount / configuredSourceUrls.Count;
    if (sourceUrls.Count == 0 || sourceSuccessRatio < options.MinimumSourceCoverage)
    {
        Console.WriteLine(
            $"[Quality Gate] Source coverage {sourceSuccessRatio:P2} is below the required " +
            $"{options.MinimumSourceCoverage:P2}; configured sources are the baseline, and outputs and Telegram are unchanged.");
        totalTimer.Stop();
        metrics["total_ms"] = totalTimer.ElapsedMilliseconds;
        await WriteRunMarkerAsync(false, "source-coverage-incomplete", metrics);
        return 1;
    }

    if (sourceSkippedCount > 0 || failureRecords.Count > 0)
        Console.WriteLine("[Sources] Continuing with recorded unavailable sources; output quality gates remain active.");

    var dedupTimer = Stopwatch.StartNew();
    var deduplicatedNodeCount = deduplicatedNodesByKey.Count;
    var previouslyPublishedKeys = ReadPreviouslyPublishedNodeKeys("valid-servers.txt");
    var healthCandidates = new List<VpnNode>(Math.Min(options.HealthCheckMaxNodes, deduplicatedNodeCount));
    var selectedNodeKeys = new HashSet<string>(StringComparer.Ordinal);
    var discoveryCheckReservation = discoveredConfigLinks.Count == 0
        ? 0
        : Math.Min(options.HealthCheckMaxNodes, Math.Max(1, options.HealthCheckMaxNodes / 4));
    var previousNodeCheckLimit = options.HealthCheckMaxNodes - discoveryCheckReservation;

    if (options.DiagnosticSampleRun && discoveryCheckReservation > 0)
    {
        var protocolCandidates = discoveredConfigLinks
            .Where(pair => IsSingBoxProtocolLink(pair.Value))
            .GroupBy(pair => GetConfigScheme(pair.Value), StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => group
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select((pair, index) => new { Pair = pair, Index = index }))
            .OrderBy(candidate => candidate.Index)
            .ThenBy(candidate => candidate.Pair.Key, StringComparer.Ordinal)
            .Take(discoveryCheckReservation);
        foreach (var candidate in protocolCandidates)
        {
            var key = candidate.Pair.Key;
            if (selectedNodeKeys.Add(key) && deduplicatedNodesByKey.TryGetValue(key, out var discoveredNode))
                healthCandidates.Add(discoveredNode);
        }
    }

    foreach (var key in previouslyPublishedKeys)
    {
        if (healthCandidates.Count >= previousNodeCheckLimit)
            break;
        if (deduplicatedNodesByKey.TryGetValue(key, out var previouslyPublishedNode))
        {
            healthCandidates.Add(previouslyPublishedNode);
            selectedNodeKeys.Add(key);
        }
    }

    foreach (var key in discoveredConfigLinks.Keys.OrderBy(key => key, StringComparer.Ordinal))
    {
        if (healthCandidates.Count >= options.HealthCheckMaxNodes)
            break;
        if (selectedNodeKeys.Add(key) && deduplicatedNodesByKey.TryGetValue(key, out var discoveredNode))
            healthCandidates.Add(discoveredNode);
    }

    foreach (var (key, node) in deduplicatedNodesByKey
                 .OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        if (healthCandidates.Count >= options.HealthCheckMaxNodes)
            break;
        if (selectedNodeKeys.Add(key))
            healthCandidates.Add(node);
    }

    dedupTimer.Stop();
    metrics["dedup_ms"] += dedupTimer.ElapsedMilliseconds;
    metrics["nodes_deduplicated"] = deduplicatedNodeCount;
    metrics["health_candidates"] = healthCandidates.Count;
    var checksEveryUniqueNode = healthCandidates.Count == deduplicatedNodeCount;

    Console.WriteLine(
        $"\n✓ کانفیگ یکتا: {deduplicatedNodeCount}; " +
        $"بررسی سلامت: {healthCandidates.Count} " +
        $"({(checksEveryUniqueNode ? "همهٔ کانفیگ‌ها" : $"محدود به سقف {options.HealthCheckMaxNodes}")})\n");

    if (healthCandidates.Count == 0)
    {
        Console.WriteLine("✗ کانفیگی استخراج نشد.");
        await WriteRunMarkerAsync(false, "no-configurations", metrics);
        return 1;
    }

    Console.WriteLine(
        $"🔍 بررسی سلامت {healthCandidates.Count} کانفیگ " +
        $"(runtime-only={options.RuntimeOnlyHealthCheck})...\n");
    var healthyNodes = new ConcurrentBag<VpnNode>();
    var healthTimer = Stopwatch.StartNew();
    var completedHealthChecks = 0;
    try
    {
        await Parallel.ForEachAsync(
            healthCandidates,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.HealthConcurrency,
                CancellationToken = cancellationToken
            },
            async (node, token) =>
            {
                var (isAlive, ping) = await healthChecker.CheckNodeAsync(
                    node.Address, node.Port, node.OriginalLink, node.Protocol, token);
                node.IsAlive = isAlive;
                node.PingMs = ping;
                node.PingType = "VPN RTT";
                if (isAlive)
                    healthyNodes.Add(node);

                var completed = Interlocked.Increment(ref completedHealthChecks);
                if (completed % 500 == 0 || completed == healthCandidates.Count)
                    Console.WriteLine($"[Health] checked {completed}/{healthCandidates.Count}, healthy={healthyNodes.Count}.");
            });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        healthTimer.Stop();
        metrics["health_ms"] = healthTimer.ElapsedMilliseconds;
        metrics["health_completed"] = completedHealthChecks;
        metrics["health_total"] = healthCandidates.Count;
        Console.WriteLine("[Run] Time budget or cancellation reached during health checks; previous outputs remain unchanged.");
        totalTimer.Stop();
        metrics["total_ms"] = totalTimer.ElapsedMilliseconds;
        await WriteRunMarkerAsync(false, "health-stage-incomplete", metrics);
        return 1;
    }

    healthTimer.Stop();
    metrics["health_ms"] = healthTimer.ElapsedMilliseconds;
    metrics["health_completed"] = completedHealthChecks;
    metrics["health_total"] = healthCandidates.Count;
    metrics["healthy_nodes"] = healthyNodes.Count;
    var healthMetrics = healthChecker.GetMetrics();
    metrics["tcp_checks"] = healthMetrics.TcpChecks;
    metrics["tcp_failures"] = healthMetrics.TcpFailures;
    metrics["tcp_elapsed_ms"] = healthMetrics.TcpElapsedMilliseconds;
    metrics["xray_checks"] = healthMetrics.XrayChecks;
    metrics["xray_failures"] = healthMetrics.XrayFailures;
    metrics["xray_elapsed_ms"] = healthMetrics.XrayElapsedMilliseconds;
    metrics["xray_successes"] = healthMetrics.XraySuccesses;
    foreach (var (failure, count) in healthChecker.GetHealthFailureDiagnostics())
    {
        metrics[$"health_failure_{failure.Replace('/', '_')}"] = count;
        Console.WriteLine($"[Health Diagnostic Summary] failure={failure} count={count}");
    }
    Console.WriteLine(
        $"[Metrics] health elapsed={healthTimer.ElapsedMilliseconds}ms checked={completedHealthChecks} " +
        $"total={healthCandidates.Count} healthy={healthyNodes.Count} " +
        $"tcp={healthMetrics.TcpChecks} failed={healthMetrics.TcpFailures}/{healthMetrics.TcpElapsedMilliseconds}ms " +
        $"xray={healthMetrics.XrayChecks} failed={healthMetrics.XrayFailures}/{healthMetrics.XrayElapsedMilliseconds}ms " +
        $"xrayOk={healthMetrics.XraySuccesses} " +
        $"sing-box={healthMetrics.SingBoxChecks} failed={healthMetrics.SingBoxFailures}/{healthMetrics.SingBoxElapsedMilliseconds}ms " +
        $"sing-boxOk={healthMetrics.SingBoxSuccesses}");

    metrics["singbox_checks"] = healthMetrics.SingBoxChecks;
    metrics["singbox_failures"] = healthMetrics.SingBoxFailures;
    metrics["singbox_elapsed_ms"] = healthMetrics.SingBoxElapsedMilliseconds;
    metrics["singbox_successes"] = healthMetrics.SingBoxSuccesses;
    if (options.DiagnosticSampleRun)
    {
        Console.WriteLine(
            $"[Diagnostic] Runtime sample complete: healthy={healthyNodes.Count}/{healthCandidates.Count}; " +
            "existing subscription outputs were preserved.");
        totalTimer.Stop();
        metrics["total_ms"] = totalTimer.ElapsedMilliseconds;
        await WriteRunMarkerAsync(false, "runtime-diagnostic-complete", metrics);
        return 0;
    }

    var previousHealthyCount = ReadPreviousHealthyCount("valid-servers.txt");
    if (healthyNodes.IsEmpty ||
        (previousHealthyCount > 0 &&
         (double)healthyNodes.Count / previousHealthyCount < options.MinimumHealthyNodeRatio))
    {
        Console.WriteLine("[Quality Gate] Healthy-node count is zero or unexpectedly degraded; previous outputs are unchanged.");
        totalTimer.Stop();
        metrics["total_ms"] = totalTimer.ElapsedMilliseconds;
        await WriteRunMarkerAsync(false, "healthy-node-count-degraded", metrics);
        return 1;
    }

    var geoTimer = Stopwatch.StartNew();
    var addressGroups = healthyNodes
        .GroupBy(node => node.Address, StringComparer.OrdinalIgnoreCase)
        .ToList();
    try
    {
        await Parallel.ForEachAsync(
            addressGroups,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.GeoIpConcurrency,
                CancellationToken = cancellationToken
            },
            async (group, token) =>
            {
                var first = group.First();
                await geoService.EnrichAsync(first, token);
                foreach (var node in group)
                {
                    node.Country = first.Country;
                    node.CountryCode = first.CountryCode;
                    node.CountryFlag = first.CountryFlag;
                }
            });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        geoTimer.Stop();
        metrics["geoip_ms"] = geoTimer.ElapsedMilliseconds;
        Console.WriteLine("[Run] Time budget or cancellation reached during GeoIP enrichment; previous outputs remain unchanged.");
        totalTimer.Stop();
        metrics["total_ms"] = totalTimer.ElapsedMilliseconds;
        await WriteRunMarkerAsync(false, "geoip-stage-incomplete", metrics);
        return 1;
    }
    geoTimer.Stop();
    metrics["geoip_ms"] = geoTimer.ElapsedMilliseconds;

    foreach (var node in healthyNodes)
    {
        node.TelegramChannelHandle = channelHandle;
        node.PingType = "VPN RTT";
        node.DisplayName = node.BuildTelegramLabel(channelHandle);
        node.Name = node.DisplayName;
        node.OriginalLink = ApplyConfigDisplayName(node.OriginalLink, node.DisplayName);
    }

    var ordered = healthyNodes
        .OrderBy(n => n.PingMs)
        .ToList();
    var finalSubscription = string.Join("\n", ordered.Select(n => n.OriginalLink));
    var outputTimer = Stopwatch.StartNew();
    var encodedSubscription = Convert.ToBase64String(Encoding.UTF8.GetBytes(finalSubscription));
    await WriteOutputFilesAtomicallyAsync(
        encodedSubscription,
        encodedSubscription,
        cancellationToken);
    outputTimer.Stop();
    metrics["output_ms"] = outputTimer.ElapsedMilliseconds;
    metrics["output_nodes"] = ordered.Count;
    totalTimer.Stop();
    metrics["total_ms"] = totalTimer.ElapsedMilliseconds;
    await WriteRunMarkerAsync(true, "publishable", metrics);

    Console.WriteLine("✓ نوشته شد: my-sub.txt, valid-servers.txt");
    Console.WriteLine(
        $"[Metrics] dedup={deduplicatedNodeCount} health_checked={healthCandidates.Count} healthy={ordered.Count} " +
        $"sources={sourceSuccessCount}/{sourceUrls.Count} " +
        $"configured_sources={configuredSourceSuccessCount}/{configuredSourceUrls.Count} " +
        $"github_candidates={discovery.SourceUrls.Count} total={totalTimer.ElapsedMilliseconds}ms");

    var notifier = new TelegramNotifier(
        TelegramConfig.Token,
        TelegramConfig.ChatId,
        TelegramConfig.ChannelHandle,
        TelegramConfig.SubscriptionUrl);
    if (notifier.IsConfigured)
    {
        var telegramTimer = Stopwatch.StartNew();
        try
        {
            if (!await notifier.VerifyAsync(cancellationToken))
            {
                telegramTimer.Stop();
                metrics["telegram_ms"] = telegramTimer.ElapsedMilliseconds;
                await WriteRunMarkerAsync(true, "telegram-verification-failed", metrics);
                Console.WriteLine("[Telegram] Verification failed; valid output files are retained.");
                return 1;
            }

            Console.WriteLine("[Telegram] Publication started...");
            var nodesToPublish = publishAllTested ? healthCandidates : ordered;
            var published = await notifier.PublishAsync(
                nodesToPublish,
                cancellationToken,
                includeHealthStatus: publishAllTested,
                totalSources: sourceSuccessCount,
                totalNodes: healthCandidates.Count);
            telegramTimer.Stop();
            metrics["telegram_ms"] = telegramTimer.ElapsedMilliseconds;
            if (!published)
            {
                await WriteRunMarkerAsync(true, "telegram-publication-incomplete", metrics);
                Console.WriteLine("[Telegram] Publication was incomplete; output files remain valid and are commit-eligible.");
                return 1;
            }
            await WriteRunMarkerAsync(true, "complete", metrics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            telegramTimer.Stop();
            metrics["telegram_ms"] = telegramTimer.ElapsedMilliseconds;
            await WriteRunMarkerAsync(true, "telegram-publication-incomplete", metrics);
            Console.WriteLine("[Telegram] Publication was canceled before synchronization completed; valid output files remain commit-eligible.");
            return 1;
        }
    }
    else
    {
        Console.WriteLine("[Telegram] Not configured; valid output files are ready.");
    }

    Console.WriteLine(
        $"[Metrics] source={metrics["source_ms"]}ms dedup={metrics["dedup_ms"]}ms " +
        $"health={metrics["health_ms"]}ms geoip={metrics["geoip_ms"]}ms " +
        $"output={metrics["output_ms"]}ms total={metrics["total_ms"]}ms");
    return 0;
}

static bool IsTransientSourceFailure(SourceFailureType failureType) =>
    failureType is SourceFailureType.Timeout or
        SourceFailureType.Network or
        SourceFailureType.HttpTransient or
        SourceFailureType.RunBudgetExceeded;

static TimeSpan GetRetryDelay(int attempt, int baseDelaySeconds)
{
    var exponentialSeconds = Math.Min(30, baseDelaySeconds * Math.Pow(2, attempt - 1));
    var jitter = Random.Shared.NextDouble() * 0.5 + 0.75;
    return TimeSpan.FromSeconds(exponentialSeconds * jitter);
}

static TimeSpan GetNextRetryDelay(SourceFailureType failureType, int attempt)
{
    var maxSeconds = 3600;
    var baseSeconds = IsTransientSourceFailure(failureType) ? 60 : 3600;
    var exponentialSeconds = Math.Min(maxSeconds, baseSeconds * Math.Pow(2, Math.Min(attempt - 1, 10)));
    var jitter = Random.Shared.NextDouble() * 0.5 + 0.75;
    return TimeSpan.FromSeconds(Math.Min(maxSeconds, exponentialSeconds * jitter));
}

static void MarkUnprocessedSourcesForRetry(
    IEnumerable<string> sources,
    IEnumerable<string> successfulSourceIds,
    ConcurrentDictionary<string, FailedSourceRecord> failures)
{
    var successfulIds = successfulSourceIds.ToHashSet(StringComparer.Ordinal);
    var now = DateTimeOffset.UtcNow;

    foreach (var sourceUrl in sources)
    {
        var sourceId = SourceRetryStateStore.GetSourceId(sourceUrl);
        if (successfulIds.Contains(sourceId) || failures.ContainsKey(sourceId))
            continue;

        var previous = failures.TryGetValue(sourceId, out var existing) ? existing : null;
        failures[sourceId] = new FailedSourceRecord(
            sourceId,
            SourceFailureType.RunBudgetExceeded,
            previous?.AttemptCount ?? 0,
            previous?.FirstFailedAtUtc ?? now,
            now,
            now.AddMinutes(10),
            "RunBudgetExceeded");
    }
}

static async Task<int> WriteDiscoveryReportsAsync(
    IReadOnlyList<string> configuredSourceUrls,
    IReadOnlyList<string> discoveredSourceUrls,
    IReadOnlyList<string> allSourceUrls,
    IReadOnlyDictionary<string, FailedSourceRecord> failureRecords,
    IReadOnlyDictionary<string, string> discoveredConfigLinks,
    bool allowSourceDisabling)
{
    const int minimumAttemptsToDisable = 4;
    var sourceUrlsById = allSourceUrls
        .GroupBy(SourceRetryStateStore.GetSourceId, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    await WriteLinesAtomicallyAsync(
        "github-discovered-sources.txt",
        discoveredSourceUrls
            .OrderBy(url => url, StringComparer.OrdinalIgnoreCase)
            .Prepend("# GitHub candidate files discovered in the latest updater run."),
        CancellationToken.None);
    await WriteLinesAtomicallyAsync(
        "github-discovered-configs.txt",
        discoveredConfigLinks.Values
            .OrderBy(link => link, StringComparer.Ordinal)
            .Take(5000),
        CancellationToken.None);

    var failureReport = new List<string>
    {
        "source_type,source_url,failure_type,error_code,attempt_count,next_retry_at_utc"
    };
    foreach (var (sourceId, failure) in failureRecords.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        if (!sourceUrlsById.TryGetValue(sourceId, out var sourceUrl))
            continue;
        failureReport.Add(string.Join(",",
            CsvEscape(configuredSourceUrls.Contains(sourceUrl, StringComparer.Ordinal) ? "configured" : "github"),
            CsvEscape(sourceUrl),
            CsvEscape(failure.FailureType.ToString()),
            CsvEscape(failure.ErrorCode),
            failure.AttemptCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CsvEscape(failure.NextRetryAtUtc.ToString("O"))));
    }
    await WriteLinesAtomicallyAsync("source-failures.csv", failureReport, CancellationToken.None);

    if (!allowSourceDisabling)
        return 0;

    var sourcesToDisable = configuredSourceUrls
        .Select(url => new
        {
            Url = url,
            SourceId = SourceRetryStateStore.GetSourceId(url)
        })
        .Where(source =>
            failureRecords.TryGetValue(source.SourceId, out var failure) &&
            failure.AttemptCount >= minimumAttemptsToDisable &&
            failure.FailureType is SourceFailureType.HttpPermanent or
                SourceFailureType.InvalidContent or SourceFailureType.EmptyContent)
        .ToDictionary(source => source.SourceId, source => source.Url, StringComparer.Ordinal);
    if (sourcesToDisable.Count == 0)
        return 0;

    var updatedSourceLines = await File.ReadAllLinesAsync("urls.txt");
    var disabledCount = 0;
    for (var index = 0; index < updatedSourceLines.Length; index++)
    {
        var sourceUrl = updatedSourceLines[index].Trim();
        var sourceId = SourceRetryStateStore.GetSourceId(sourceUrl);
        if (sourceUrl.Length == 0 ||
            sourceUrl.StartsWith("#", StringComparison.Ordinal) ||
            !sourcesToDisable.TryGetValue(sourceId, out var configuredUrl) ||
            !string.Equals(sourceUrl, configuredUrl, StringComparison.Ordinal) ||
            !failureRecords.TryGetValue(sourceId, out var failure))
            continue;

        updatedSourceLines[index] =
            $"# disabled by updater sourceId={sourceId} attempts={failure.AttemptCount} " +
            $"reason={failure.FailureType}/{failure.ErrorCode} url={configuredUrl}";
        disabledCount++;
    }

    if (disabledCount > 0)
        await WriteLinesAtomicallyAsync("urls.txt", updatedSourceLines, CancellationToken.None);
    return disabledCount;
}

static string CsvEscape(string value) =>
    $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

static async Task WriteLinesAtomicallyAsync(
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
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken);
        File.Move(temporaryPath, path, overwrite: true);
    }
    finally
    {
        TryDelete(temporaryPath);
    }
}

static int ReadPreviousHealthyCount(string path)
{
    if (!File.Exists(path))
        return 0;

    var content = File.ReadAllText(path);
    var firstLine = content.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
    var separator = firstLine?.IndexOf(':') ?? -1;
    if (separator >= 0 &&
        int.TryParse(firstLine![(separator + 1)..].Trim(), out var count))
        return count;

    var directCount = content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Count(line => IsSupportedConfigLink(line.Trim()));
    if (directCount > 0)
        return directCount;

    var decoded = TryDecodeSubscription(content);
    return decoded is null
        ? 0
        : decoded.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => IsSupportedConfigLink(line.Trim()));
}

static HashSet<string> ReadPreviouslyPublishedNodeKeys(string path)
{
    var keys = new HashSet<string>(StringComparer.Ordinal);
    if (!File.Exists(path))
        return keys;

    var content = File.ReadAllText(path);
    AddPublishedNodeKeys(content, keys);
    if (keys.Count == 0 && TryDecodeSubscription(content) is { } decoded)
        AddPublishedNodeKeys(decoded, keys);

    return keys;
}

static void AddPublishedNodeKeys(string content, HashSet<string> keys)
{
    foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
        var link = line.Trim();
        if (!IsSupportedConfigLink(link))
            continue;

        keys.Add(new VpnNode { OriginalLink = link }.GetDeduplicationKey());
    }
}

static string? TryDecodeSubscription(string content)
{
    try
    {
        return Encoding.UTF8.GetString(Convert.FromBase64String(content.Trim()));
    }
    catch (FormatException)
    {
        return null;
    }
}

static bool IsSupportedConfigLink(string link) =>
    link.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("nm-vless://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("ss://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("anytls://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("hysteria://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks4://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks4a://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("naive+https://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("wireguard://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("warp://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("ssr://", StringComparison.OrdinalIgnoreCase);

static bool IsSingBoxProtocolLink(string link) =>
    link.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("anytls://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("hysteria://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks4://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks4a://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("naive+https://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("wireguard://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("warp://", StringComparison.OrdinalIgnoreCase) ||
    link.StartsWith("ssr://", StringComparison.OrdinalIgnoreCase);

static string GetConfigScheme(string link)
{
    var separator = link.IndexOf("://", StringComparison.Ordinal);
    return separator > 0 ? link[..separator] : "";
}

static async Task WriteOutputFilesAtomicallyAsync(
    string subscription,
    string serverList,
    CancellationToken cancellationToken)
{
    const string subscriptionPath = "my-sub.txt";
    const string serverListPath = "valid-servers.txt";
    var subscriptionTemp = subscriptionPath + ".tmp";
    var serverListTemp = serverListPath + ".tmp";
    var subscriptionBackup = subscriptionPath + ".bak";
    var serverListBackup = serverListPath + ".bak";
    var subscriptionExisted = File.Exists(subscriptionPath);
    var serverListExisted = File.Exists(serverListPath);
    var preserveBackups = false;

    try
    {
        await File.WriteAllTextAsync(subscriptionTemp, subscription, cancellationToken);
        await File.WriteAllTextAsync(serverListTemp, serverList, cancellationToken);
        if (subscriptionExisted)
            File.Copy(subscriptionPath, subscriptionBackup, overwrite: true);
        if (serverListExisted)
            File.Copy(serverListPath, serverListBackup, overwrite: true);

        cancellationToken.ThrowIfCancellationRequested();
        File.Move(subscriptionTemp, subscriptionPath, overwrite: true);
        File.Move(serverListTemp, serverListPath, overwrite: true);
    }
    catch (Exception publishException)
    {
        try
        {
            RestoreFile(subscriptionPath, subscriptionBackup, subscriptionExisted);
            RestoreFile(serverListPath, serverListBackup, serverListExisted);
        }
        catch (Exception restoreException)
        {
            preserveBackups = true;
            throw new AggregateException(
                "Output publication failed and rollback could not restore every previous file; backup files were retained.",
                publishException,
                restoreException);
        }

        throw;
    }
    finally
    {
        TryDelete(subscriptionTemp);
        TryDelete(serverListTemp);
        if (!preserveBackups)
        {
            TryDelete(subscriptionBackup);
            TryDelete(serverListBackup);
        }
    }
}

static void RestoreFile(string path, string backupPath, bool existed)
{
    if (existed && File.Exists(backupPath))
        File.Copy(backupPath, path, overwrite: true);
    else if (!existed)
        TryDelete(path);
}

static void TryDelete(string path)
{
    try
    {
        if (File.Exists(path))
            File.Delete(path);
    }
    catch (IOException ex)
    {
        Console.WriteLine($"[Cleanup Warning] Failed to remove temporary output ({ex.GetType().Name}).");
    }
    catch (UnauthorizedAccessException ex)
    {
        Console.WriteLine($"[Cleanup Warning] Failed to remove temporary output ({ex.GetType().Name}).");
    }
}

static async Task WriteRunMarkerAsync(
    bool publishable,
    string status,
    IReadOnlyDictionary<string, long> metrics)
{
    const string markerPath = ".updater-result.json";
    var temporaryPath = markerPath + ".tmp";
    var result = new
    {
        publishable,
        status,
        completedAtUtc = DateTimeOffset.UtcNow,
        metrics
    };

    await using (var stream = new FileStream(
        temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
    {
        await JsonSerializer.SerializeAsync(stream, result, new JsonSerializerOptions { WriteIndented = true });
        await stream.FlushAsync();
    }

    File.Move(temporaryPath, markerPath, overwrite: true);
}

static string ApplyConfigDisplayName(string originalLink, string displayName)
{
    if (string.IsNullOrWhiteSpace(displayName))
        return originalLink;

    if (originalLink.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
    {
        try
        {
            var encoded = originalLink["vmess://".Length..];
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(NormalizeBase64(encoded)));
            var node = JsonNode.Parse(decoded) as JsonObject;
            if (node is null)
                return originalLink;

            node["ps"] = displayName;
            var json = node.ToJsonString(new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            return "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        }
        catch
        {
            return originalLink;
        }
    }

    if (originalLink.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
    {
        var fragmentIndex = originalLink.IndexOf('#', StringComparison.Ordinal);
        var basePart = fragmentIndex >= 0 ? originalLink[..fragmentIndex] : originalLink;
        return $"{basePart}#{Uri.EscapeDataString(displayName)}";
    }

    if (originalLink.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("anytls://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("hysteria://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("socks4://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("socks4a://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("naive+https://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("wireguard://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("warp://", StringComparison.OrdinalIgnoreCase) ||
        originalLink.StartsWith("nm-vless://", StringComparison.OrdinalIgnoreCase))
    {
        try
        {
            var uri = new Uri(originalLink);
            var fragmentIndex = originalLink.IndexOf('#', StringComparison.Ordinal);
            var basePart = fragmentIndex >= 0 ? originalLink[..fragmentIndex] : originalLink;
            return $"{basePart}#{Uri.EscapeDataString(displayName)}";
        }
        catch
        {
            return originalLink;
        }
    }

    return originalLink;
}

static string NormalizeBase64(string base64)
{
    var normalized = base64.Trim().Replace('-', '+').Replace('_', '/');
    while (normalized.Length % 4 != 0)
        normalized += "=";

    return normalized;
}

static async Task RunTelegramSmokeTestAsync()
{
    ConfigureProxyEnvironment();
    var token = TelegramConfig.Token;
    var rawChatId = TelegramConfig.ChatId;
    var normalizedChatId = TelegramConfig.NormalizeChatTarget(rawChatId);

    Console.WriteLine("════════════════════════════════════════");
    Console.WriteLine("[Telegram] Smoke Test Started");
    Console.WriteLine($"[Telegram] Token configured: {!string.IsNullOrWhiteSpace(token)}");
    Console.WriteLine($"[Telegram] Chat configured: {!string.IsNullOrWhiteSpace(rawChatId)}");
    Console.WriteLine($"[Telegram] Chat target configured: {!string.IsNullOrWhiteSpace(normalizedChatId)}");
    Console.WriteLine($"[Telegram] Target classification: {(TelegramConfig.UsesNumericChatId ? "numeric" : (TelegramConfig.UsesUsernameChatId ? "username" : "unknown"))}");
    Console.WriteLine("════════════════════════════════════════");

    if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(rawChatId))
    {
        Console.WriteLine("[Telegram] Missing token or chat id. Set them in appsettings.json or environment variables.");
        Environment.ExitCode = 1;
        return;
    }

    try
    {
        var client = new TelegramBotClient(token, CreateHttpClient(TimeSpan.FromSeconds(60)));
        var me = await client.GetMe();
        Console.WriteLine($"[Telegram] Bot verified: @{me.Username}");

        var resolvedChat = await client.GetChat(normalizedChatId);
        Console.WriteLine($"[Telegram] Resolved chat: {resolvedChat.Title ?? resolvedChat.Username ?? "configured target"}");

        var message = await client.SendMessage(
            chatId: resolvedChat.Id.ToString(),
            text: "VPNBACKEND Telegram smoke test ✅"
        );

        Console.WriteLine($"[Telegram] Test message delivered. MessageId={message.MessageId}");
        Console.WriteLine("════════════════════════════════════════");
        Console.WriteLine("[Telegram] Smoke test passed");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[Telegram] Smoke test failed: {ex.GetType().Name}");
        Console.WriteLine($"[Telegram] Expected numeric chat ID or a resolvable @username/channel link. {TelegramConfig.ExplainChatIdRequirement()}");
        Environment.ExitCode = 1;
    }
}

static void ConfigureProxyEnvironment()
{
    var proxyUrl = Environment.GetEnvironmentVariable("HTTPS_PROXY")
        ?? Environment.GetEnvironmentVariable("https_proxy")
        ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
        ?? Environment.GetEnvironmentVariable("http_proxy");

    if (!string.IsNullOrWhiteSpace(proxyUrl))
    {
        Console.WriteLine("[Proxy] Proxy environment variable detected.");
    }
    else
    {
        Console.WriteLine("[Proxy] No proxy environment variable detected.");
    }
}

static HttpClient CreateHttpClient(TimeSpan timeout)
{
    var proxyUrl = Environment.GetEnvironmentVariable("HTTPS_PROXY")
        ?? Environment.GetEnvironmentVariable("https_proxy")
        ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
        ?? Environment.GetEnvironmentVariable("http_proxy");

    var handler = new HttpClientHandler();
    if (!string.IsNullOrWhiteSpace(proxyUrl))
    {
        handler.UseProxy = true;
        handler.Proxy = new System.Net.WebProxy(proxyUrl)
        {
            BypassProxyOnLocal = false
        };
    }

    return new HttpClient(handler) { Timeout = timeout };
}
