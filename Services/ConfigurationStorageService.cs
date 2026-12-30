using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WeaveNode.Models;

namespace WeaveNode.Services;

public sealed class ConfigurationStorageService
{
    private const int StorageVersion = 1;
    private const int MaximumValidationHistorySamples = 5;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private static readonly string[] LegacySubscriptionFiles =
    [
        "my-sub.txt",
        "serversvalid.txt",
        "valid-servers.txt"
    ];

    private readonly ConfigurationStorageOptions _options;
    private readonly WorkerCheckpointStore _workerCheckpointStore;
    private readonly string _masterPath;
    private readonly string _protocolDirectory;
    private readonly string _metadataDirectory;
    private readonly string _catalogPath;
    private readonly string _checkpointPath;
    private readonly string _statisticsPath;
    private readonly SemaphoreSlim _gate;

    public ConfigurationStorageService(
        ConfigurationStorageOptions? options = null,
        WorkerCheckpointStore? workerCheckpointStore = null)
    {
        _options = options ?? ConfigurationStorageOptions.Load();
        _options.Validate();
        _masterPath = Path.GetFullPath(_options.MasterFile);
        _protocolDirectory = Path.GetFullPath(_options.ProtocolDirectory);
        _metadataDirectory = Path.GetFullPath(_options.MetadataDirectory);
        _catalogPath = Path.Combine(_metadataDirectory, "configurations.json");
        _checkpointPath = Path.Combine(_metadataDirectory, "checkpoints.json");
        _statisticsPath = Path.Combine(_metadataDirectory, "protocol-statistics.json");
        _workerCheckpointStore = workerCheckpointStore ?? new WorkerCheckpointStore();
        _gate = Gates.GetOrAdd(_metadataDirectory, static _ => new SemaphoreSlim(1, 1));
    }

    public Task<IReadOnlyDictionary<string, ValidationRecord>> LoadWorkerRecordsAsync(
        string pipelineRunId,
        string workerId,
        CancellationToken cancellationToken = default) =>
        _workerCheckpointStore.LoadRecordsAsync(pipelineRunId, workerId, cancellationToken);

    public Task<ValidationRecord?> LoadWorkerRecordAsync(
        string pipelineRunId,
        string workerId,
        string fingerprint,
        CancellationToken cancellationToken = default) =>
        _workerCheckpointStore.LoadRecordAsync(
            pipelineRunId, workerId, fingerprint, cancellationToken);

    public Task<bool> PersistValidatedConfigurationAsync(
        string pipelineRunId,
        string workerId,
        ValidationRecord record,
        bool retryExisting = false,
        CancellationToken cancellationToken = default) =>
        _workerCheckpointStore.PersistRecordAsync(
            pipelineRunId, workerId, record, retryExisting, cancellationToken);

    public Task<WorkerCheckpointManifest> SaveWorkerManifestAsync(
        string pipelineRunId,
        string workerId,
        IEnumerable<string> expectedConfigHashes,
        bool completed,
        CancellationToken cancellationToken = default) =>
        _workerCheckpointStore.SaveManifestAsync(
            pipelineRunId, workerId, expectedConfigHashes, completed, cancellationToken);

    public Task<ValidationArtifact?> LoadWorkerArtifactAsync(
        string pipelineRunId,
        string workerId,
        CancellationToken cancellationToken = default) =>
        _workerCheckpointStore.LoadArtifactAsync(
            pipelineRunId, workerId, cancellationToken);

    public string GetWorkerRecordPath(
        string pipelineRunId,
        string workerId,
        string fingerprint) =>
        _workerCheckpointStore.GetRecordPath(pipelineRunId, workerId, fingerprint);

    public string GetWorkerManifestPath(string pipelineRunId, string workerId) =>
        _workerCheckpointStore.GetManifestPath(pipelineRunId, workerId);

    public async Task SynchronizeOutputsAsync(
        PipelineCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await RecoverPendingTransactionCoreAsync(cancellationToken);
            var catalog = await LoadOrImportCatalogAsync(cancellationToken);
            catalog = MergeCheckpoint(catalog, checkpoint);
            await CommitCatalogAndOutputsAsync(
                catalog, checkpoint.PipelineRunId, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RecoverOutputsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await RecoverPendingTransactionCoreAsync(cancellationToken);
            if (!File.Exists(_catalogPath) && File.Exists(_catalogPath + ".tmp"))
            {
                var staged = await ReadCatalogAsync(_catalogPath + ".tmp", cancellationToken);
                File.Move(_catalogPath + ".tmp", _catalogPath, overwrite: true);
                Console.WriteLine(
                    "[Configuration Storage] Recovered the staged authoritative configuration catalog.");
                await WriteDerivedOutputsAsync(
                    staged, staged.LastPipelineRunId, cancellationToken);
                return true;
            }
            if (!File.Exists(_catalogPath))
                return false;

            var catalog = await ReadCatalogAsync(_catalogPath, cancellationToken);
            await WriteDerivedOutputsAsync(
                catalog, catalog.LastPipelineRunId, cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProtocolStorageStatistics?> LoadStatisticsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_statisticsPath))
            return null;
        await using var stream = File.OpenRead(_statisticsPath);
        return await JsonSerializer.DeserializeAsync<ProtocolStorageStatistics>(
            stream, JsonOptions, cancellationToken);
    }

    public async Task<ConfigurationCatalog> LoadCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await RecoverPendingTransactionCoreAsync(cancellationToken);
            return File.Exists(_catalogPath)
                ? await ReadCatalogAsync(_catalogPath, cancellationToken)
                : await LoadOrImportCatalogAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ConfigurationCatalog> LoadOrImportCatalogAsync(
        CancellationToken cancellationToken)
    {
        if (File.Exists(_catalogPath))
            return await ReadCatalogAsync(_catalogPath, cancellationToken);

        if (File.Exists(_catalogPath + ".tmp"))
        {
            var recovered = await ReadCatalogAsync(_catalogPath + ".tmp", cancellationToken);
            File.Move(_catalogPath + ".tmp", _catalogPath, overwrite: true);
            Console.WriteLine(
                "[Configuration Storage] Recovered the complete temporary configuration catalog.");
            return recovered;
        }

        var (legacyRecords, rejectedCount) = await ImportLegacySubscriptionsAsync(cancellationToken);
        return new ConfigurationCatalog(
            StorageVersion,
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            null,
            true,
            legacyRecords.Count,
            rejectedCount,
            legacyRecords);
    }

    private async Task<(List<StoredConfiguration> Records, int RejectedCount)>
        ImportLegacySubscriptionsAsync(CancellationToken cancellationToken)
    {
        var records = new Dictionary<string, StoredConfiguration>(StringComparer.Ordinal);
        var rejectedCount = 0;

        foreach (var path in LegacySubscriptionFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                continue;

            var file = new FileInfo(path);
            var contents = await File.ReadAllTextAsync(path, cancellationToken);
            var decoded = DecodeSubscription(contents);
            if (decoded is null)
            {
                rejectedCount++;
                Console.WriteLine(
                    $"[Configuration Storage] Legacy file '{path}' is not valid UTF-8/Base64 subscription data.");
                continue;
            }

            var timestamp = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            foreach (var line in decoded.Split(
                         ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var link = line.Trim();
                if (link.Length == 0)
                    continue;
                if (!SubscriptionConfigurationParser.TryParseConfigurationLink(link, out var node) ||
                    node is null ||
                    !VpnProtocolCatalog.TryResolveOutputProtocol(
                        node.Protocol, node.OriginalLink, out var protocol))
                {
                    rejectedCount++;
                    continue;
                }

                var fingerprint = ConfigurationFingerprint.FromVpnNode(node);
                records.TryAdd(fingerprint, new StoredConfiguration(
                    fingerprint,
                    protocol,
                    node.Address,
                    node.Port,
                    node.OriginalLink,
                    node.Name,
                    node.Country,
                    node.CountryCode,
                    node.CountryFlag,
                    ValidationStatus.Healthy,
                    null,
                    new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero),
                    timestamp,
                    1,
                    0,
                    null,
                    ValidationRetryStatus.NotRequired,
                    ValidationPersistenceStatus.Persisted,
                    null,
                    true,
                    true,
                    null));
            }
        }

        Console.WriteLine(
            $"[Configuration Storage] Legacy migration found {records.Count} unique configurations; " +
            $"rejected {rejectedCount} invalid lines.");
        return (records.Values.OrderBy(record => record.Fingerprint, StringComparer.Ordinal).ToList(),
            rejectedCount);
    }

    private static string? DecodeSubscription(string contents)
    {
        var trimmed = contents.Trim().TrimStart('\uFEFF');
        if (trimmed.Length == 0)
            return "";
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return trimmed;

        try
        {
            return new UTF8Encoding(false, true)
                .GetString(Convert.FromBase64String(trimmed))
                .TrimStart('\uFEFF');
        }
        catch (FormatException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static ConfigurationCatalog MergeCheckpoint(
        ConfigurationCatalog catalog,
        PipelineCheckpoint checkpoint)
    {
        var records = catalog.Records.ToDictionary(
            record => record.Fingerprint, StringComparer.Ordinal);
        var preserveLegacyOnFirstRun = catalog.LastPipelineRunId is null &&
            catalog.LegacyMigrationCompleted;

        foreach (var fingerprint in records.Keys.ToArray())
        {
            var existing = records[fingerprint];
            if (!(preserveLegacyOnFirstRun && existing.IsLegacyImport))
                records[fingerprint] = existing with { IsCurrent = false };
        }

        foreach (var record in checkpoint.Records)
        {
            if (string.IsNullOrWhiteSpace(record.OriginalLink) ||
                !SubscriptionConfigurationParser.TryParseConfigurationLink(record.OriginalLink, out var parsed) ||
                parsed is null ||
                !VpnProtocolCatalog.TryResolveOutputProtocol(
                    record.Protocol, record.OriginalLink, out var protocol) ||
                !string.Equals(
                    ConfigurationFingerprint.FromVpnNode(parsed),
                    record.ConfigHash,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(parsed.Address, record.Address, StringComparison.OrdinalIgnoreCase) ||
                parsed.Port != record.Port)
            {
                if (records.TryGetValue(record.ConfigHash, out var invalidExisting))
                {
                    records[record.ConfigHash] = FromValidationRecord(
                        record,
                        "unsupported",
                        checkpoint.PipelineRunId,
                        invalidExisting.FirstSeenAtUtc,
                        "invalid-configuration",
                        invalidExisting);
                }
                else
                {
                    var now = DateTimeOffset.UtcNow;
                    records[record.ConfigHash] = FromValidationRecord(
                        record,
                        protocol: "unsupported",
                        checkpoint.PipelineRunId,
                        now,
                        rejectionReason: "invalid-configuration");
                }
                continue;
            }

            records.TryGetValue(record.ConfigHash, out var prior);
            var firstSeen = prior is not null
                ? prior.FirstSeenAtUtc
                : record.FirstSeenAtUtc ?? record.LastTestedAtUtc ?? DateTimeOffset.UtcNow;
            records[record.ConfigHash] = FromValidationRecord(
                record with { FirstSeenAtUtc = firstSeen },
                protocol,
                checkpoint.PipelineRunId,
                firstSeen,
                rejectionReason: null,
                prior);
        }

        return catalog with
        {
            RevisionId = Guid.NewGuid().ToString("N"),
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            LastPipelineRunId = checkpoint.PipelineRunId,
            Records = records.Values
                .OrderBy(record => record.Fingerprint, StringComparer.Ordinal)
                .ToList()
        };
    }

    private static StoredConfiguration FromValidationRecord(
        ValidationRecord record,
        string protocol,
        string pipelineRunId,
        DateTimeOffset firstSeenAtUtc,
        string? rejectionReason,
        StoredConfiguration? prior = null)
    {
        var validationHistory = prior?.ValidationHistory ?? [];
        if (record.LastTestedAtUtc is { } validatedAt &&
            record.Status is not (ValidationStatus.Pending or ValidationStatus.Processing or
                ValidationStatus.RetryPending) &&
            !string.Equals(prior?.LastSeenPipelineRunId, pipelineRunId, StringComparison.Ordinal))
        {
            validationHistory = validationHistory
                .Append(new ConfigurationValidationSample(
                    validatedAt,
                    record.Status,
                    record.LatencyMs))
                .TakeLast(MaximumValidationHistorySamples)
                .ToList();
        }

        return new StoredConfiguration(
            record.ConfigHash.ToLowerInvariant(),
            protocol,
            record.Address.Trim(),
            record.Port,
            record.OriginalLink?.Trim() ?? "",
            record.Name ?? "",
            record.Country,
            record.CountryCode,
            record.CountryFlag,
            record.Status,
            record.LatencyMs,
            firstSeenAtUtc,
            record.LastTestedAtUtc,
            record.ValidationVersion,
            record.FailureCount,
            record.WorkerId,
            record.RetryStatus,
            ValidationPersistenceStatus.Persisted,
            pipelineRunId,
            true,
            false,
            rejectionReason)
        {
            ValidationHistory = validationHistory
        };
    }

    private async Task CommitCatalogAndOutputsAsync(
        ConfigurationCatalog catalog,
        string? pipelineRunId,
        CancellationToken cancellationToken)
    {
        var selection = new ProtocolCapacityManager().Select(catalog.Records, _options);
        catalog = catalog with { Records = selection.Records };
        var rendered = RenderOutputs(selection);
        rendered[_statisticsPath] = JsonSerializer.Serialize(
            CreateStatistics(catalog, selection, pipelineRunId), JsonOptions);
        var fileDigests = rendered
            .Select(file => new StorageFileDigest(
                file.Key,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.Value))).ToLowerInvariant()))
            .ToList();
        var pending = new StorageCheckpointDocument(
            StorageVersion,
            Guid.NewGuid().ToString("N"),
            pipelineRunId,
            "Pending",
            catalog.RevisionId,
            DateTimeOffset.UtcNow,
            selection.MasterRecords.Count,
            selection.ProtocolRecords.Values.Sum(protocolRecords => protocolRecords.Count),
            fileDigests,
            null);

        Directory.CreateDirectory(_metadataDirectory);
        foreach (var pair in rendered)
            await WriteFlushedTextAsync(pair.Key + ".tmp", pair.Value, cancellationToken);
        await WriteFlushedJsonAsync(_catalogPath + ".tmp", catalog, cancellationToken);
        await WriteAtomicJsonAsync(_checkpointPath, pending, cancellationToken);

        try
        {
            File.Move(_catalogPath + ".tmp", _catalogPath, overwrite: true);
            await WriteDerivedOutputsAsync(
                catalog, pipelineRunId, cancellationToken, pending.TransactionId);
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"[Configuration Storage] Projection update is pending recovery: {ex.GetType().Name}.");
            throw;
        }
    }

    private async Task WriteDerivedOutputsAsync(
        ConfigurationCatalog catalog,
        string? pipelineRunId,
        CancellationToken cancellationToken,
        string? transactionId = null)
    {
        var selection = new ProtocolCapacityManager().Select(catalog.Records, _options);
        catalog = catalog with { Records = selection.Records };
        var rendered = RenderOutputs(selection);
        var statistics = CreateStatistics(catalog, selection, pipelineRunId);
        rendered[_statisticsPath] = JsonSerializer.Serialize(statistics, JsonOptions);
        foreach (var pair in rendered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WriteFlushedTextAsync(pair.Key + ".tmp", pair.Value, cancellationToken);
            File.Move(pair.Key + ".tmp", pair.Key, overwrite: true);
        }

        var completed = new StorageCheckpointDocument(
            StorageVersion,
            transactionId ?? Guid.NewGuid().ToString("N"),
            pipelineRunId,
            "Completed",
            catalog.RevisionId,
            DateTimeOffset.UtcNow,
            selection.MasterRecords.Count,
            selection.ProtocolRecords.Values.Sum(protocolRecords => protocolRecords.Count),
            rendered.Select(file => new StorageFileDigest(
                file.Key,
                Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(file.Value))).ToLowerInvariant())).ToList(),
            null);
        await WriteAtomicJsonAsync(_checkpointPath, completed, cancellationToken);
    }

    private static ProtocolStorageStatistics CreateStatistics(
        ConfigurationCatalog catalog,
        ProtocolCapacitySelection selection,
        string? pipelineRunId) =>
        new(
            StorageVersion,
            pipelineRunId,
            DateTimeOffset.UtcNow,
            catalog.Records.Count,
            selection.MasterRecords.Count,
            catalog.LegacyImportedCount,
            catalog.LegacyRejectedCount,
            selection.Statistics);

    private Dictionary<string, string> RenderOutputs(ProtocolCapacitySelection selection)
    {
        var masterRecords = selection.MasterRecords
            .OrderBy(record => record.LatencyMs ?? long.MaxValue)
            .ThenBy(record => record.Fingerprint, StringComparer.Ordinal)
            .ToList();
        var masterContent = string.Join(
            "\n", masterRecords.Select(record => record.OriginalLink));
        var output = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [_masterPath] = masterContent
        };

        foreach (var protocol in VpnProtocolCatalog.ProtocolKeys)
        {
            var path = Path.Combine(
                _protocolDirectory, VpnProtocolCatalog.GetFileName(protocol));
            var links = selection.ProtocolRecords[protocol]
                .Select(record => record.OriginalLink);
            output[path] = string.Join("\n", links);
        }

        var encodedMaster = Convert.ToBase64String(Encoding.UTF8.GetBytes(masterContent));
        output[Path.GetFullPath("my-sub.txt")] = encodedMaster;
        output[Path.GetFullPath("serversvalid.txt")] = encodedMaster;
        output[Path.GetFullPath("valid-servers.txt")] = encodedMaster;
        return output.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private async Task RecoverPendingTransactionCoreAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_checkpointPath))
            return;

        var checkpoint = await ReadJsonAsync<StorageCheckpointDocument>(
            _checkpointPath, cancellationToken);
        if (checkpoint is null || checkpoint.Version != StorageVersion)
            throw new InvalidDataException("Storage checkpoint is invalid or unsupported.");
        if (checkpoint.State == "Completed")
        {
            if (!File.Exists(_catalogPath))
            {
                if (!File.Exists(_catalogPath + ".tmp"))
                    throw new InvalidDataException(
                        "A completed storage checkpoint has no authoritative configuration catalog.");
                var staged = await ReadCatalogAsync(_catalogPath + ".tmp", cancellationToken);
                if (!string.Equals(
                        staged.RevisionId, checkpoint.ConfigurationRevisionId,
                        StringComparison.Ordinal))
                    throw new InvalidDataException(
                        "The staged configuration catalog does not match the completed checkpoint.");
                File.Move(_catalogPath + ".tmp", _catalogPath, overwrite: true);
            }
            if (!await OutputsMatchCheckpointAsync(cancellationToken))
            {
                var catalog = await ReadCatalogAsync(_catalogPath, cancellationToken);
                await WriteDerivedOutputsAsync(
                    catalog, checkpoint.PipelineRunId, cancellationToken,
                    checkpoint.TransactionId);
                Console.WriteLine(
                    "[Configuration Storage] Rebuilt subscription outputs from authoritative configuration metadata.");
            }
            return;
        }

        if (checkpoint.State == "Abandoned")
            return;

        if (checkpoint.State != "Pending")
            throw new InvalidDataException(
                $"Storage checkpoint has an unknown state '{checkpoint.State}'.");

        if (!File.Exists(_catalogPath) ||
            !string.Equals(
                (await ReadCatalogAsync(_catalogPath, cancellationToken)).RevisionId,
                checkpoint.ConfigurationRevisionId,
                StringComparison.Ordinal))
        {
            if (File.Exists(_catalogPath + ".tmp"))
            {
                var staged = await ReadCatalogAsync(_catalogPath + ".tmp", cancellationToken);
                if (string.Equals(
                        staged.RevisionId, checkpoint.ConfigurationRevisionId,
                        StringComparison.Ordinal))
                {
                    File.Move(_catalogPath + ".tmp", _catalogPath, overwrite: true);
                }
                else
                {
                    await AbandonUnrecoverableTransactionAsync(checkpoint, cancellationToken);
                    return;
                }
            }
            else
            {
                await AbandonUnrecoverableTransactionAsync(checkpoint, cancellationToken);
                return;
            }
        }

        var recoveredCatalog = await ReadCatalogAsync(_catalogPath, cancellationToken);
        await WriteDerivedOutputsAsync(
            recoveredCatalog, checkpoint.PipelineRunId, cancellationToken,
            checkpoint.TransactionId);
        Console.WriteLine(
            $"[Configuration Storage] Recovered pending transaction {checkpoint.TransactionId}.");
    }

    private async Task AbandonUnrecoverableTransactionAsync(
        StorageCheckpointDocument checkpoint,
        CancellationToken cancellationToken)
    {
        Console.WriteLine(
            $"[Configuration Storage] Pending transaction {checkpoint.TransactionId} had no recoverable catalog stage; " +
            "existing authoritative metadata was retained for replay from worker checkpoints.");
        await WriteAtomicJsonAsync(
            _checkpointPath,
            checkpoint with
            {
                State = "Abandoned",
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Error = "Staged catalog was unavailable; replay required from durable worker records."
            },
            cancellationToken);
    }

    private async Task<bool> OutputsMatchCheckpointAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_checkpointPath))
            return false;

        var checkpoint = await ReadJsonAsync<StorageCheckpointDocument>(
            _checkpointPath, cancellationToken);
        if (checkpoint is null || checkpoint.State != "Completed" ||
            checkpoint.ExpectedFiles is null || checkpoint.ExpectedFiles.Count == 0)
            return false;

        foreach (var file in checkpoint.ExpectedFiles)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Path) ||
                string.IsNullOrWhiteSpace(file.Sha256) || !File.Exists(file.Path))
                return false;
            await using var stream = File.OpenRead(file.Path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(
                stream, cancellationToken)).ToLowerInvariant();
            if (!string.Equals(hash, file.Sha256, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private async Task<ConfigurationCatalog> ReadCatalogAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var catalog = await ReadJsonAsync<ConfigurationCatalog>(path, cancellationToken)
            ?? throw new InvalidDataException($"Configuration catalog '{path}' is empty.");
        if (catalog.Version != StorageVersion ||
            string.IsNullOrWhiteSpace(catalog.RevisionId) ||
            catalog.Records is null)
            throw new InvalidDataException($"Configuration catalog '{path}' is invalid.");

        var fingerprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in catalog.Records)
        {
            if (record is null ||
                string.IsNullOrWhiteSpace(record.Fingerprint) ||
                record.Fingerprint.Length != 64 ||
                record.Fingerprint.Any(character => !Uri.IsHexDigit(character)) ||
                !fingerprints.Add(record.Fingerprint))
                throw new InvalidDataException(
                    $"Configuration catalog '{path}' contains an invalid or duplicate fingerprint.");
        }
        return catalog;
    }

    private static async Task<T?> ReadJsonAsync<T>(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(
            stream, JsonOptions, cancellationToken);
    }

    private static async Task WriteAtomicJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        await WriteFlushedJsonAsync(path + ".tmp", value, cancellationToken);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static async Task WriteFlushedJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        await using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            8192,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static async Task WriteFlushedTextAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        var bytes = Encoding.UTF8.GetBytes(content);
        await using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            8192,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }
}
