using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WeaveNode.Models;

namespace WeaveNode.Services;

public sealed record AndroidCatalogPublicationResult(
    string CatalogVersion,
    int TotalConfigurations,
    int FastStartCount,
    int ChunkCount,
    string OutputDirectory);

public sealed class AndroidSubscriptionCatalogService
{
    private static readonly string[] Protocols =
        ["vless", "vmess", "trojan", "shadowsocks", "hysteria2", "tuic"];
    private static readonly string[] XrayProtocols =
        ["vless", "vmess", "trojan", "shadowsocks"];
    private static readonly string[] SingBoxProtocols = ["hysteria2", "tuic"];
    private static readonly IReadOnlyList<string> ProtocolList =
        Array.AsReadOnly(Protocols);
    private static readonly IReadOnlyDictionary<string, int> ProtocolOrder =
        Protocols.Select((protocol, index) => (protocol, index))
            .ToDictionary(item => item.protocol, item => item.index, StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly AndroidSubscriptionCatalogOptions _options;
    private readonly string _outputDirectory;
    private readonly string _backupDirectory;
    private readonly string _parentDirectory;
    private readonly string _directoryName;
    private readonly SemaphoreSlim _gate;

    public AndroidSubscriptionCatalogService(
        AndroidSubscriptionCatalogOptions? options = null)
    {
        _options = options ?? AndroidSubscriptionCatalogOptions.Load();
        _options.Validate();
        _outputDirectory = Path.GetFullPath(_options.OutputDirectory);
        _parentDirectory = Path.GetDirectoryName(_outputDirectory)
            ?? throw new InvalidOperationException("Android catalog directory must have a parent.");
        _directoryName = Path.GetFileName(_outputDirectory);
        if (string.IsNullOrWhiteSpace(_directoryName))
            throw new InvalidOperationException("Android catalog directory name is invalid.");
        _backupDirectory = _outputDirectory + ".backup";
        _gate = Gates.GetOrAdd(_outputDirectory, static _ => new SemaphoreSlim(1, 1));
    }

    public static IReadOnlyList<string> SupportedProtocols => ProtocolList;

    public static string? GetEngine(string? protocol)
    {
        var normalized = (protocol?.Trim().ToLowerInvariant() ?? "") switch
        {
            "nm-vless" => "vless",
            "ss" => "shadowsocks",
            "hy2" => "hysteria2",
            var value => value
        };

        if (XrayProtocols.Contains(normalized, StringComparer.Ordinal))
            return "xray";
        return SingBoxProtocols.Contains(normalized, StringComparer.Ordinal)
            ? "sing-box"
            : null;
    }

    public async Task<AndroidCatalogPublicationResult?> GenerateAndPublishAsync(
        ConfigurationCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_parentDirectory);
            await RecoverInterruptedPublicationAsync(cancellationToken);
            RemoveStaleStagingDirectories();

            var candidates = SelectEligibleConfigurations(
                catalog.Records, cancellationToken);
            if (candidates.Count == 0)
            {
                Console.WriteLine(
                    "[Android Catalog] No non-legacy, runtime-validated configurations are eligible; " +
                    "the previous catalog was preserved.");
                return null;
            }

            var ranked = Rank(candidates, DateTimeOffset.UtcNow).ToList();
            var fastStart = SelectFastStart(ranked, _options.FastStartCount);
            var stagingDirectory = Path.Combine(
                _parentDirectory, $"{_directoryName}.staging-{Guid.NewGuid():N}");

            try
            {
                var manifest = await CreateStagedCatalogAsync(
                    stagingDirectory,
                    candidates,
                    fastStart,
                    cancellationToken);
                if (!await ValidateCatalogDirectoryAsync(stagingDirectory, cancellationToken))
                    throw new InvalidDataException(
                        "Generated Android catalog failed its completeness or checksum validation.");

                await PublishStagedCatalogAsync(stagingDirectory, cancellationToken);
                Console.WriteLine(
                    $"[Android Catalog] Published {manifest.TotalConfigurations} configurations " +
                    $"in {manifest.Chunks.Count} chunks; fast-start={manifest.FastStart.Count}.");
                return new AndroidCatalogPublicationResult(
                    manifest.CatalogVersion,
                    manifest.TotalConfigurations,
                    manifest.FastStart.Count,
                    manifest.Chunks.Count,
                    _outputDirectory);
            }
            finally
            {
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlyList<AndroidCandidate> SelectEligibleConfigurations(
        IReadOnlyCollection<StoredConfiguration> records,
        CancellationToken cancellationToken)
    {
        var candidates = new Dictionary<string, AndroidCandidate>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.Status != ValidationStatus.Healthy ||
                record.PersistenceStatus != ValidationPersistenceStatus.Persisted ||
                record.IsLegacyImport ||
                record.LastValidatedAtUtc is null ||
                string.IsNullOrWhiteSpace(record.OriginalLink) ||
                record.OriginalLink.Contains('\r') ||
                record.OriginalLink.Contains('\n') ||
                !VpnProtocolCatalog.TryResolveOutputProtocol(
                    record.Protocol, record.OriginalLink, out var protocol) ||
                GetEngine(protocol) is not { } engine ||
                !SubscriptionConfigurationParser.TryParseConfigurationLink(
                    record.OriginalLink, out var node) ||
                node is null ||
                !string.Equals(node.Address, record.Address, StringComparison.OrdinalIgnoreCase) ||
                node.Port != record.Port ||
                !string.Equals(
                    ConfigurationFingerprint.FromVpnNode(node),
                    record.Fingerprint,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var normalizedLink = NormalizeAndroidScheme(record.OriginalLink, protocol);
            var validationHistory = record.ValidationHistory ?? [];
            if (validationHistory.Count == 0)
            {
                validationHistory =
                [
                    new ConfigurationValidationSample(
                        record.LastValidatedAtUtc.Value,
                        record.Status,
                        record.LatencyMs)
                ];
            }

            var candidate = new AndroidCandidate(
                record,
                protocol,
                engine,
                record.Fingerprint.ToLowerInvariant(),
                normalizedLink,
                validationHistory);
            if (!candidates.TryAdd(candidate.Id, candidate))
                throw new InvalidDataException(
                    $"Android catalog source contains duplicate fingerprint '{candidate.Id}'.");
        }

        return candidates.Values
            .OrderBy(candidate => candidate.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static IEnumerable<AndroidCandidate> Rank(
        IEnumerable<AndroidCandidate> candidates,
        DateTimeOffset now)
    {
        var recentFailureWindow = now.AddDays(-7);
        return candidates
            .OrderByDescending(candidate => candidate.Record.Status == ValidationStatus.Healthy)
            .ThenBy(candidate => candidate.Record.LatencyMs ?? long.MaxValue)
            .ThenByDescending(candidate => StabilityRate(candidate.ValidationHistory))
            .ThenBy(candidate => candidate.ValidationHistory.Count(sample =>
                sample.Status != ValidationStatus.Healthy &&
                sample.ValidatedAtUtc >= recentFailureWindow))
            .ThenByDescending(candidate => candidate.ValidationHistory.Count)
            .ThenBy(candidate => ProtocolOrder[candidate.Protocol])
            .ThenByDescending(candidate =>
                candidate.Record.LastValidatedAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(candidate => candidate.Id, StringComparer.Ordinal);
    }

    private static double StabilityRate(
        IReadOnlyCollection<ConfigurationValidationSample> history)
    {
        if (history.Count == 0)
            return 0;
        return (double)history.Count(sample => sample.Status == ValidationStatus.Healthy) /
               history.Count;
    }

    private static List<AndroidCandidate> SelectFastStart(
        IReadOnlyList<AndroidCandidate> ranked,
        int maximumCount)
    {
        var selected = new List<AndroidCandidate>(Math.Min(maximumCount, ranked.Count));
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var protocol in Protocols)
        {
            var candidate = ranked.FirstOrDefault(item => item.Protocol == protocol);
            if (candidate is not null && selected.Count < maximumCount &&
                selectedIds.Add(candidate.Id))
                selected.Add(candidate);
        }

        foreach (var candidate in ranked)
        {
            if (selected.Count >= maximumCount)
                break;
            if (selectedIds.Add(candidate.Id))
                selected.Add(candidate);
        }

        return selected;
    }

    private async Task<AndroidCatalogManifest> CreateStagedCatalogAsync(
        string stagingDirectory,
        IReadOnlyList<AndroidCandidate> candidates,
        IReadOnlyList<AndroidCandidate> fastStart,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.Combine(stagingDirectory, "chunks"));
        var fastStartPath = Path.Combine(stagingDirectory, "fast-start.txt");
        await WriteLinesFlushedAsync(
            fastStartPath,
            fastStart.Select(candidate => candidate.Link),
            cancellationToken);
        var fastStartDescriptor = new AndroidCatalogFile(
            "fast-start.txt",
            fastStart.Count,
            await ComputeSha256Async(fastStartPath, cancellationToken),
            fastStart.Select(candidate => candidate.Id).ToArray());

        var chunkCount = (int)Math.Ceiling((double)candidates.Count / _options.ChunkSize);
        var chunkDescriptors = new List<AndroidCatalogChunk>(chunkCount);
        var chunkIndex = 0;
        for (var start = 0; start < candidates.Count; start += _options.ChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            chunkIndex++;
            var id = $"chunk-{chunkIndex:D4}";
            var relativePath = $"chunks/{id}.txt";
            var path = Path.Combine(stagingDirectory, "chunks", $"{id}.txt");
            var count = Math.Min(_options.ChunkSize, candidates.Count - start);
            var records = EnumerateRange(candidates, start, count);
            await WriteLinesFlushedAsync(
                path,
                records.Select(candidate => candidate.Link),
                cancellationToken);
            chunkDescriptors.Add(new AndroidCatalogChunk(
                id,
                relativePath,
                count,
                await ComputeSha256Async(path, cancellationToken),
                records.Select(candidate => candidate.Id).ToArray()));
        }

        var protocolCounts = Protocols.ToDictionary(
            protocol => protocol,
            protocol => candidates.Count(candidate => candidate.Protocol == protocol),
            StringComparer.Ordinal);
        var catalogVersion = CreateCatalogVersion(fastStartDescriptor, chunkDescriptors);
        var manifest = new AndroidCatalogManifest(
            1,
            catalogVersion,
            DateTimeOffset.UtcNow,
            candidates.Count,
            Protocols,
            new AndroidEngineRequirements(XrayProtocols, SingBoxProtocols),
            fastStartDescriptor,
            chunkDescriptors,
            protocolCounts);
        var manifestPath = Path.Combine(stagingDirectory, "manifest.json");
        await WriteFlushedJsonAsync(manifestPath, manifest, cancellationToken);
        return manifest;
    }

    private static IEnumerable<T> EnumerateRange<T>(
        IReadOnlyList<T> values,
        int start,
        int count)
    {
        for (var index = start; index < start + count; index++)
            yield return values[index];
    }

    private Task PublishStagedCatalogAsync(
        string stagingDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_outputDirectory))
            throw new IOException(
                $"Android catalog path '{_outputDirectory}' is a file, not a directory.");

        var movedPrevious = false;
        if (Directory.Exists(_outputDirectory))
        {
            if (Directory.Exists(_backupDirectory))
                throw new InvalidDataException(
                    "An unrecovered Android catalog backup exists.");
            Directory.Move(_outputDirectory, _backupDirectory);
            movedPrevious = true;
        }

        try
        {
            Directory.Move(stagingDirectory, _outputDirectory);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException)
        {
            if (movedPrevious &&
                Directory.Exists(_backupDirectory) &&
                !Directory.Exists(_outputDirectory))
                Directory.Move(_backupDirectory, _outputDirectory);
            throw;
        }

        if (movedPrevious && Directory.Exists(_backupDirectory))
            Directory.Delete(_backupDirectory, recursive: true);
        return Task.CompletedTask;
    }

    private async Task RecoverInterruptedPublicationAsync(
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_backupDirectory))
            return;

        var backupIsValid = await ValidateCatalogDirectoryAsync(
            _backupDirectory, cancellationToken);
        if (!Directory.Exists(_outputDirectory))
        {
            Directory.Move(_backupDirectory, _outputDirectory);
            Console.WriteLine("[Android Catalog] Restored the prior catalog after interrupted publication.");
            return;
        }

        var currentIsValid = await ValidateCatalogDirectoryAsync(
            _outputDirectory, cancellationToken);
        if (currentIsValid)
        {
            Directory.Delete(_backupDirectory, recursive: true);
            return;
        }

        if (!backupIsValid)
            throw new InvalidDataException(
                "Both the published Android catalog and its recovery backup are invalid; neither was changed.");

        Directory.Delete(_outputDirectory, recursive: true);
        Directory.Move(_backupDirectory, _outputDirectory);
        Console.WriteLine("[Android Catalog] Recovered the prior valid catalog after an interrupted swap.");
    }

    private void RemoveStaleStagingDirectories()
    {
        if (!Directory.Exists(_parentDirectory))
            return;

        var prefix = $"{_directoryName}.staging-";
        foreach (var directory in Directory.GetDirectories(_parentDirectory))
        {
            var name = Path.GetFileName(directory);
            var suffix = name.StartsWith(prefix, StringComparison.Ordinal)
                ? name[prefix.Length..]
                : "";
            if (string.Equals(Path.GetDirectoryName(directory), _parentDirectory,
                    StringComparison.OrdinalIgnoreCase) &&
                suffix.Length == 32 &&
                suffix.All(Uri.IsHexDigit))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<bool> ValidateCatalogDirectoryAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ValidateCatalogDirectoryCoreAsync(directory, cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or InvalidDataException or
                ArgumentException or NotSupportedException or UnauthorizedAccessException or FormatException)
        {
            return false;
        }
    }

    private static async Task<bool> ValidateCatalogDirectoryCoreAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifestPath))
            return false;

        AndroidCatalogManifest? manifest;
        try
        {
            await using var stream = File.OpenRead(manifestPath);
            manifest = await JsonSerializer.DeserializeAsync<AndroidCatalogManifest>(
                stream, JsonOptions, cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or InvalidDataException)
        {
            return false;
        }

        if (manifest is null ||
            manifest.SchemaVersion != 1 ||
            manifest.TotalConfigurations < 1 ||
            manifest.SupportedProtocols is null ||
            manifest.EngineRequirements is null ||
            manifest.EngineRequirements.Xray is null ||
            manifest.EngineRequirements.SingBox is null ||
            manifest.Chunks is null ||
            manifest.FastStart is null ||
            !manifest.SupportedProtocols.SequenceEqual(Protocols, StringComparer.Ordinal) ||
            !manifest.EngineRequirements.Xray.SequenceEqual(XrayProtocols, StringComparer.Ordinal) ||
            !manifest.EngineRequirements.SingBox.SequenceEqual(SingBoxProtocols, StringComparer.Ordinal) ||
            manifest.FastStart.Path != "fast-start.txt" ||
            manifest.FastStart.Count is < 1 ||
            manifest.FastStart.ConfigurationIds is null ||
            manifest.FastStart.ConfigurationIds.Count != manifest.FastStart.Count ||
            manifest.Chunks.Count == 0 ||
            manifest.ProtocolCounts is null ||
            manifest.ProtocolCounts.Count != Protocols.Length ||
            !Protocols.All(protocol => manifest.ProtocolCounts.ContainsKey(protocol)))
            return false;

        var allIds = new HashSet<string>(StringComparer.Ordinal);
        var protocolCounts = Protocols.ToDictionary(
            protocol => protocol, _ => 0, StringComparer.Ordinal);
        var expectedChunkIds = 0;
        foreach (var chunk in manifest.Chunks)
        {
            expectedChunkIds++;
            var expectedId = $"chunk-{expectedChunkIds:D4}";
            if (chunk is null ||
                chunk.Id != expectedId ||
                chunk.Path != $"chunks/{expectedId}.txt" ||
                chunk.Count < 1 ||
                chunk.ConfigurationIds is null ||
                chunk.ConfigurationIds.Count != chunk.Count ||
                !IsSha256(chunk.Sha256))
                return false;

            var ids = await ValidateLinesAsync(
                directory,
                chunk.Path,
                chunk.Count,
                chunk.Sha256,
                chunk.ConfigurationIds,
                protocolCounts,
                cancellationToken);
            if (ids is null || ids.Any(id => !allIds.Add(id)))
                return false;
        }

        if (allIds.Count != manifest.TotalConfigurations ||
            !Protocols.All(protocol =>
                manifest.ProtocolCounts[protocol] == protocolCounts[protocol]))
            return false;

        var fastStartIds = await ValidateLinesAsync(
            directory,
            manifest.FastStart.Path,
            manifest.FastStart.Count,
            manifest.FastStart.Sha256,
            manifest.FastStart.ConfigurationIds,
            protocolCounts: null,
            cancellationToken);
        if (fastStartIds is null ||
            fastStartIds.Distinct(StringComparer.Ordinal).Count() != fastStartIds.Count ||
            fastStartIds.Any(id => !allIds.Contains(id)) ||
            !string.Equals(
                CreateCatalogVersion(manifest.FastStart, manifest.Chunks),
                manifest.CatalogVersion,
                StringComparison.Ordinal))
            return false;

        return true;
    }

    private static async Task<IReadOnlyList<string>?> ValidateLinesAsync(
        string directory,
        string relativePath,
        int expectedCount,
        string expectedSha256,
        IReadOnlyList<string> expectedIds,
        Dictionary<string, int>? protocolCounts,
        CancellationToken cancellationToken)
    {
        if (Path.IsPathRooted(relativePath) ||
            relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment is "." or ".."))
            return null;
        if (expectedIds.Any(id => !IsSha256(id)))
            return null;

        var path = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path) ||
            !string.Equals(
                await ComputeSha256Async(path, cancellationToken),
                expectedSha256,
                StringComparison.Ordinal))
            return null;

        var lines = await File.ReadAllLinesAsync(path, cancellationToken);
        if (lines.Length != expectedCount || expectedIds.Count != expectedCount)
            return null;

        for (var index = 0; index < lines.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SubscriptionConfigurationParser.TryParseConfigurationLink(lines[index], out var node) ||
                node is null ||
                !string.Equals(
                    ConfigurationFingerprint.FromVpnNode(node),
                    expectedIds[index],
                    StringComparison.Ordinal))
                return null;

            if (protocolCounts is not null)
            {
                if (!VpnProtocolCatalog.TryResolveOutputProtocol(
                        node.Protocol, node.OriginalLink, out var protocol) ||
                    !protocolCounts.ContainsKey(protocol))
                    return null;
                protocolCounts[protocol]++;
            }
        }

        return expectedIds;
    }

    private static string CreateCatalogVersion(
        AndroidCatalogFile fastStart,
        IReadOnlyList<AndroidCatalogChunk> chunks)
    {
        var descriptor = new StringBuilder()
            .Append(fastStart.Path).Append(':').Append(fastStart.Sha256).Append('\n');
        foreach (var chunk in chunks)
            descriptor.Append(chunk.Path).Append(':').Append(chunk.Sha256).Append('\n');
        return ConfigurationFingerprint.FromCanonicalText(descriptor.ToString());
    }

    private static string NormalizeAndroidScheme(string link, string protocol)
    {
        var schemeEnd = link.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
            return link;

        var scheme = protocol switch
        {
            "vless" => "vless",
            "hysteria2" => "hysteria2",
            _ => link[..schemeEnd]
        };
        return $"{scheme}{link[schemeEnd..]}";
    }

    private static async Task WriteLinesFlushedAsync(
        string path,
        IEnumerable<string> lines,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            8192,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await using var writer = new StreamWriter(
            stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 8192, leaveOpen: true);
        writer.NewLine = "\n";
        foreach (var line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
        }
        await writer.FlushAsync(cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static async Task WriteFlushedJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            8192,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(
            stream, cancellationToken)).ToLowerInvariant();
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private sealed record AndroidCandidate(
        StoredConfiguration Record,
        string Protocol,
        string Engine,
        string Id,
        string Link,
        IReadOnlyList<ConfigurationValidationSample> ValidationHistory);
}
