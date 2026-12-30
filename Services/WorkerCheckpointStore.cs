using System.Collections.Concurrent;
using System.Text.Json;
using WeaveNode.Models;

namespace WeaveNode.Services;

public sealed class WorkerCheckpointStore
{
    private static readonly HashSet<string> SupportedProtocols = new(StringComparer.Ordinal)
    {
        "vless", "nm-vless", "vmess", "trojan", "ss", "ssr", "hysteria2", "hy2",
        "tuic", "anytls", "hysteria", "socks", "socks4", "socks4a", "socks5",
        "naive+https", "wireguard", "warp", "mock-vless"
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _rootDirectory;
    private readonly SemaphoreSlim _gate;

    public WorkerCheckpointStore(string rootDirectory = "pipeline-checkpoints")
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _gate = Gates.GetOrAdd(_rootDirectory, static _ => new SemaphoreSlim(1, 1));
    }

    public string GetRecordPath(string pipelineRunId, string workerId, string configHash)
    {
        ValidateIdentifier(pipelineRunId, nameof(pipelineRunId));
        ValidateIdentifier(workerId, nameof(workerId));
        ValidateConfigHash(configHash);
        return Path.Combine(
            _rootDirectory,
            pipelineRunId,
            workerId,
            "records",
            $"{configHash.ToLowerInvariant()}.json");
    }

    public string GetManifestPath(string pipelineRunId, string workerId)
    {
        ValidateIdentifier(pipelineRunId, nameof(pipelineRunId));
        ValidateIdentifier(workerId, nameof(workerId));
        return Path.Combine(_rootDirectory, pipelineRunId, workerId, "manifest.json");
    }

    public async Task<IReadOnlyDictionary<string, ValidationRecord>> LoadRecordsAsync(
        string pipelineRunId,
        string workerId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await LoadRecordsCoreAsync(pipelineRunId, workerId, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ValidationRecord?> LoadRecordAsync(
        string pipelineRunId,
        string workerId,
        string configHash,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentifier(pipelineRunId, nameof(pipelineRunId));
        ValidateIdentifier(workerId, nameof(workerId));
        ValidateConfigHash(configHash);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadRecordCoreAsync(
                pipelineRunId, workerId, configHash, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> PersistRecordAsync(
        string pipelineRunId,
        string workerId,
        ValidationRecord record,
        bool retryExisting = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateRecord(pipelineRunId, workerId, record);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var recordPath = GetRecordPath(
                pipelineRunId, workerId, record.ConfigHash.ToLowerInvariant());
            await RecoverTemporaryRecordAsync(
                recordPath + ".tmp", pipelineRunId, workerId, cancellationToken);
            var existing = await ReadRecordCoreAsync(
                pipelineRunId, workerId, record.ConfigHash, cancellationToken);

            if (existing is not null && !retryExisting)
                return false;

            var now = DateTimeOffset.UtcNow;
            var normalized = record with
            {
                ConfigHash = record.ConfigHash.ToLowerInvariant(),
                Protocol = record.Protocol.Trim().ToLowerInvariant(),
                Address = record.Address.Trim(),
                OriginalLink = record.OriginalLink!.Trim(),
                WorkerId = workerId,
                FirstSeenAtUtc = existing?.FirstSeenAtUtc ?? record.FirstSeenAtUtc ?? now,
                LastTestedAtUtc = record.LastTestedAtUtc ?? now,
                RetryStatus = record.Status == ValidationStatus.Healthy
                    ? ValidationRetryStatus.NotRequired
                    : ValidationRetryStatus.RetryPending,
                NextRetryAtUtc = record.Status == ValidationStatus.Healthy
                    ? null
                    : record.NextRetryAtUtc ?? now,
                PersistenceStatus = ValidationPersistenceStatus.Persisted
            };
            var checkpointRecord = new WorkerCheckpointRecord(
                1, pipelineRunId, workerId, normalized);
            await WriteAtomicJsonAsync(
                GetRecordPath(pipelineRunId, workerId, normalized.ConfigHash),
                checkpointRecord,
                cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorkerCheckpointManifest> SaveManifestAsync(
        string pipelineRunId,
        string workerId,
        IEnumerable<string> expectedConfigHashes,
        bool completed,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentifier(pipelineRunId, nameof(pipelineRunId));
        ValidateIdentifier(workerId, nameof(workerId));
        var expected = expectedConfigHashes
            .Select(hash =>
            {
                ValidateConfigHash(hash);
                return hash.ToLowerInvariant();
            })
            .Distinct(StringComparer.Ordinal)
            .OrderBy(hash => hash, StringComparer.Ordinal)
            .ToList();

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (completed)
            {
                var recordsDirectory = Path.Combine(
                    _rootDirectory, pipelineRunId, workerId, "records");
                await RecoverTemporaryRecordsAsync(
                    recordsDirectory, pipelineRunId, workerId, cancellationToken);
                var actualCount = Directory.Exists(recordsDirectory)
                    ? Directory.EnumerateFiles(recordsDirectory, "*.json").LongCount()
                    : 0;
                if (actualCount != expected.Count)
                    throw new InvalidDataException(
                        $"Worker '{workerId}' cannot be marked complete: its durable results do not cover the immutable queue.");

                foreach (var hash in expected)
                {
                    var record = await ReadRecordCoreAsync(
                        pipelineRunId, workerId, hash, cancellationToken);
                    if (record is null ||
                        record.PersistenceStatus != ValidationPersistenceStatus.Persisted ||
                        record.Status is ValidationStatus.Pending or ValidationStatus.Processing or
                            ValidationStatus.RetryPending)
                        throw new InvalidDataException(
                            $"Worker '{workerId}' cannot be marked complete: its durable results do not cover the immutable queue.");
                }
            }

            var manifest = new WorkerCheckpointManifest(
                1, pipelineRunId, workerId, expected, completed, DateTimeOffset.UtcNow);
            await WriteAtomicJsonAsync(
                GetManifestPath(pipelineRunId, workerId),
                manifest,
                cancellationToken);
            return manifest;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ValidationArtifact?> LoadArtifactAsync(
        string pipelineRunId,
        string workerId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var manifestPath = GetManifestPath(pipelineRunId, workerId);
            var manifest = await ReadJsonWithRecoveryAsync<WorkerCheckpointManifest>(
                manifestPath, cancellationToken);
            if (manifest is null)
                return null;
            if (manifest.Version != 1 ||
                !string.Equals(manifest.PipelineRunId, pipelineRunId, StringComparison.Ordinal) ||
                !string.Equals(manifest.WorkerId, workerId, StringComparison.Ordinal))
                throw new InvalidDataException($"Worker checkpoint manifest '{manifestPath}' is invalid.");

            var records = await LoadRecordsCoreAsync(pipelineRunId, workerId, cancellationToken);
            return new ValidationArtifact(
                2,
                pipelineRunId,
                workerId,
                manifest.UpdatedAtUtc,
                manifest.Completed,
                records.Values.OrderBy(record => record.ConfigHash, StringComparer.Ordinal).ToList(),
                manifest.ExpectedConfigHashes);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, ValidationRecord>> LoadRecordsCoreAsync(
        string pipelineRunId,
        string workerId,
        CancellationToken cancellationToken)
    {
        var recordsDirectory = Path.Combine(
            _rootDirectory, pipelineRunId, workerId, "records");
        if (!Directory.Exists(recordsDirectory))
            return new Dictionary<string, ValidationRecord>(StringComparer.Ordinal);

        await RecoverTemporaryRecordsAsync(
            recordsDirectory, pipelineRunId, workerId, cancellationToken);
        var records = new Dictionary<string, ValidationRecord>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(recordsDirectory, "*.json"))
        {
            var hash = Path.GetFileNameWithoutExtension(path);
            var record = await ReadRecordCoreAsync(
                pipelineRunId, workerId, hash, cancellationToken)
                ?? throw new InvalidDataException(
                    $"Worker checkpoint record '{path}' disappeared while it was being read.");
            if (!records.TryAdd(record.ConfigHash.ToLowerInvariant(), record))
                throw new InvalidDataException($"Worker checkpoint contains duplicate fingerprint '{hash}'.");
        }

        return records;
    }

    private async Task<ValidationRecord?> ReadRecordCoreAsync(
        string pipelineRunId,
        string workerId,
        string configHash,
        CancellationToken cancellationToken)
    {
        var recordPath = GetRecordPath(pipelineRunId, workerId, configHash);
        if (!File.Exists(recordPath))
            return null;

        var envelope = await ReadJsonAsync<WorkerCheckpointRecord>(
            recordPath, cancellationToken);
        if (envelope is null ||
            envelope.Version != 1 ||
            !string.Equals(envelope.PipelineRunId, pipelineRunId, StringComparison.Ordinal) ||
            !string.Equals(envelope.WorkerId, workerId, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"Worker checkpoint record '{recordPath}' has an invalid identity.");
        ValidateRecord(pipelineRunId, workerId, envelope.Record);
        if (!string.Equals(
                Path.GetFileNameWithoutExtension(recordPath),
                envelope.Record.ConfigHash,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Worker checkpoint record '{recordPath}' has a fingerprint mismatch.");
        return envelope.Record;
    }

    private async Task RecoverTemporaryRecordsAsync(
        string recordsDirectory,
        string pipelineRunId,
        string workerId,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(recordsDirectory))
            return;

        foreach (var temporaryPath in Directory.GetFiles(recordsDirectory, "*.json.tmp"))
        {
            await RecoverTemporaryRecordAsync(
                temporaryPath, pipelineRunId, workerId, cancellationToken);
        }
    }

    private async Task RecoverTemporaryRecordAsync(
        string temporaryPath,
        string pipelineRunId,
        string workerId,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(temporaryPath))
            return;

        cancellationToken.ThrowIfCancellationRequested();
        var destinationPath = temporaryPath[..^4];
        try
        {
            var temporary = await ReadJsonAsync<WorkerCheckpointRecord>(
                temporaryPath, cancellationToken);
            if (temporary is null || temporary.Version != 1)
                throw new InvalidDataException("Temporary checkpoint record is empty or invalid.");
            if (!string.Equals(temporary.PipelineRunId, pipelineRunId, StringComparison.Ordinal) ||
                !string.Equals(temporary.WorkerId, workerId, StringComparison.Ordinal))
                throw new InvalidDataException("Temporary checkpoint identity does not match its directory.");
            ValidateRecord(pipelineRunId, workerId, temporary.Record);
            if (!string.Equals(
                    Path.GetFileNameWithoutExtension(destinationPath),
                    temporary.Record.ConfigHash,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Temporary checkpoint fingerprint does not match its filename.");

            WorkerCheckpointRecord? existing = null;
            if (File.Exists(destinationPath))
            {
                try
                {
                    existing = await ReadJsonAsync<WorkerCheckpointRecord>(
                        destinationPath, cancellationToken);
                }
                catch (JsonException)
                {
                    Console.WriteLine(
                        $"[Checkpoint Recovery] Existing record '{Path.GetFileName(destinationPath)}' is corrupt; trying its temporary replacement.");
                }
            }

            var temporaryTime = temporary.Record.LastTestedAtUtc ?? DateTimeOffset.MinValue;
            var existingTime = existing?.Record.LastTestedAtUtc ?? DateTimeOffset.MinValue;
            if (existing is null || temporaryTime > existingTime)
            {
                File.Move(temporaryPath, destinationPath, overwrite: true);
                Console.WriteLine(
                    $"[Checkpoint Recovery] Recovered interrupted record {temporary.Record.ConfigHash}.");
            }
            else
            {
                File.Delete(temporaryPath);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            Console.WriteLine(
                $"[Checkpoint Recovery] Ignoring incomplete temporary record '{Path.GetFileName(temporaryPath)}': {ex.GetType().Name}.");
            if (File.Exists(destinationPath))
                File.Delete(temporaryPath);
            else
                throw new InvalidDataException(
                    $"Could not recover worker checkpoint '{temporaryPath}'.", ex);
        }
    }

    private static async Task<T?> ReadJsonWithRecoveryAsync<T>(
        string path,
        CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            try
            {
                return await ReadJsonAsync<T>(path, cancellationToken);
            }
            catch (JsonException) when (File.Exists(path + ".tmp"))
            {
                var recoveredTemporary = await ReadJsonAsync<T>(path + ".tmp", cancellationToken);
                if (recoveredTemporary is null)
                    throw;
                File.Move(path + ".tmp", path, overwrite: true);
                Console.WriteLine(
                    $"[Checkpoint Recovery] Replaced corrupt file '{Path.GetFileName(path)}' with its complete temporary version.");
                return recoveredTemporary;
            }
        }

        var temporaryPath = path + ".tmp";
        if (!File.Exists(temporaryPath))
            return default;

        var recovered = await ReadJsonAsync<T>(temporaryPath, cancellationToken);
        if (recovered is null)
            return default;
        File.Move(temporaryPath, path, overwrite: true);
        Console.WriteLine($"[Checkpoint Recovery] Recovered interrupted file '{Path.GetFileName(path)}'.");
        return recovered;
    }

    private static async Task<T?> ReadJsonAsync<T>(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }

    private static async Task WriteAtomicJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = path + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                8192,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch (Exception cleanupException) when (
                cleanupException is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine(
                    $"[Checkpoint Warning] Could not remove temporary file '{Path.GetFileName(temporaryPath)}'.");
            }

            throw;
        }
    }

    private static void ValidateRecord(
        string pipelineRunId,
        string workerId,
        ValidationRecord record)
    {
        ValidateIdentifier(pipelineRunId, nameof(pipelineRunId));
        ValidateIdentifier(workerId, nameof(workerId));
        ValidateConfigHash(record.ConfigHash);
        if (string.IsNullOrWhiteSpace(record.Protocol) ||
            string.IsNullOrWhiteSpace(record.Address) ||
            Uri.CheckHostName(record.Address.Trim()) == UriHostNameType.Unknown ||
            record.Port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(record.OriginalLink) ||
            record.ValidationVersion < 1 ||
            record.FailureCount < 0 ||
            !Enum.IsDefined(record.Status) ||
            record.LastTestedAtUtc is null ||
            (record.WorkerId is not null &&
             !string.Equals(record.WorkerId, workerId, StringComparison.Ordinal)))
            throw new InvalidDataException(
                $"Configuration '{record.ConfigHash}' is missing a protocol, endpoint, or original link.");
        var protocol = record.Protocol.Trim().ToLowerInvariant();
        var schemeSeparator = record.OriginalLink.IndexOf("://", StringComparison.Ordinal);
        var scheme = schemeSeparator > 0
            ? record.OriginalLink[..schemeSeparator].ToLowerInvariant()
            : "";
        var normalizedScheme = scheme switch
        {
            "nm-vless" or "mock-vless" => "vless",
            _ => scheme
        };
        if (!SupportedProtocols.Contains(protocol) ||
            (protocol != scheme && protocol != normalizedScheme))
            throw new InvalidDataException(
                $"Configuration '{record.ConfigHash}' has an unsupported or mismatched protocol.");
        if (!string.Equals(
                ConfigurationFingerprint.FromCanonicalText(
                    ConfigurationFingerprint.Canonicalize(record.OriginalLink)),
                record.ConfigHash,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Configuration '{record.ConfigHash}' does not match its canonical SHA-256 fingerprint.");
        if (record.Status is ValidationStatus.Pending or ValidationStatus.Processing or ValidationStatus.RetryPending)
            throw new InvalidDataException(
                $"Configuration '{record.ConfigHash}' does not contain a completed validation result.");
    }

    private static void ValidateIdentifier(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
            throw new ArgumentException("Checkpoint identifiers may contain only ASCII letters, digits, '-' and '_'.",
                parameterName);
    }

    private static void ValidateConfigHash(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length != 64 ||
            value.Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException("Configuration checkpoint fingerprints must be 64 hexadecimal SHA-256 characters.");
    }
}
