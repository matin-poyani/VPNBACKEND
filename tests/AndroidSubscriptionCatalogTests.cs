using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WeaveNode.Models;
using WeaveNode.Services;
using Xunit;

namespace WeaveNode.Tests;

[Collection("CurrentDirectory")]
public sealed class AndroidSubscriptionCatalogTests
{
    [Theory]
    [InlineData(100)]
    [InlineData(500)]
    [InlineData(1000)]
    [InlineData(3000)]
    [InlineData(6000)]
    public async Task GenerateAndPublish_ProducesCompleteChecksummedCatalog(int count)
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var records = CreateRecords(count);
            var options = CreateOptions(directory);
            var result = await new AndroidSubscriptionCatalogService(options)
                .GenerateAndPublishAsync(CreateCatalog(records));

            Assert.NotNull(result);
            Assert.Equal(count, result!.TotalConfigurations);
            Assert.Equal(Math.Min(300, count), result.FastStartCount);

            var manifestPath = Path.Combine(options.OutputDirectory, "manifest.json");
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            var root = json.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(count, root.GetProperty("totalConfigurations").GetInt32());
            Assert.Equal(64, root.GetProperty("catalogVersion").GetString()!.Length);
            Assert.True(DateTimeOffset.TryParse(
                root.GetProperty("generatedAt").GetString(),
                out _));
            Assert.Equal(
                AndroidSubscriptionCatalogService.SupportedProtocols,
                root.GetProperty("supportedProtocols").EnumerateArray()
                    .Select(item => item.GetString()));
            Assert.Equal(
                new[] { "vless", "vmess", "trojan", "shadowsocks" },
                root.GetProperty("engineRequirements").GetProperty("xray")
                    .EnumerateArray().Select(item => item.GetString()));
            Assert.Equal(
                new[] { "hysteria2", "tuic" },
                root.GetProperty("engineRequirements").GetProperty("sing-box")
                    .EnumerateArray().Select(item => item.GetString()));

            var expectedIds = records.Select(record => record.Fingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var chunkIds = new List<string>();
            var chunks = root.GetProperty("chunks").EnumerateArray().ToArray();
            Assert.Equal(result.ChunkCount, chunks.Length);
            var chunkIndex = 0;
            foreach (var chunk in chunks)
            {
                var chunkId = chunk.GetProperty("id").GetString()!;
                Assert.Equal($"chunk-{++chunkIndex:D4}", chunkId);
                var relativePath = chunk.GetProperty("path").GetString()!;
                var path = Path.Combine(options.OutputDirectory, relativePath);
                var lines = await File.ReadAllLinesAsync(path);
                var ids = chunk.GetProperty("configurationIds").EnumerateArray()
                    .Select(item => item.GetString()!).ToArray();
                Assert.Equal(chunk.GetProperty("count").GetInt32(), lines.Length);
                Assert.Equal(lines.Length, ids.Length);
                Assert.Equal(
                    chunk.GetProperty("sha256").GetString(),
                    await ComputeSha256Async(path));
                Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
                chunkIds.AddRange(ids);
            }

            Assert.Equal(
                count,
                chunkIds.Distinct(StringComparer.Ordinal).Count());
            Assert.True(expectedIds.SetEquals(chunkIds));
            Assert.All(chunks.Take(chunks.Length - 1), chunk =>
                Assert.InRange(chunk.GetProperty("count").GetInt32(), 100, 200));

            var fastStart = root.GetProperty("fastStart");
            var fastStartPath = Path.Combine(
                options.OutputDirectory,
                fastStart.GetProperty("path").GetString()!);
            var fastStartLines = await File.ReadAllLinesAsync(fastStartPath);
            var fastStartIds = fastStart.GetProperty("configurationIds")
                .EnumerateArray().Select(item => item.GetString()!).ToArray();
            Assert.Equal(fastStart.GetProperty("count").GetInt32(), fastStartLines.Length);
            Assert.Equal(fastStartLines.Length, fastStartIds.Length);
            Assert.Equal(fastStartIds.Length, fastStartIds.Distinct().Count());
            Assert.All(fastStartIds, id => Assert.Contains(id, chunkIds));
            Assert.Equal(fastStart.GetProperty("sha256").GetString(),
                await ComputeSha256Async(fastStartPath));

            var protocolCounts = root.GetProperty("protocolCounts");
            Assert.Equal(
                AndroidSubscriptionCatalogService.SupportedProtocols.Count,
                protocolCounts.EnumerateObject().Count());
            Assert.Equal(count, protocolCounts.EnumerateObject()
                .Sum(property => property.Value.GetInt32()));
            Assert.All(AndroidSubscriptionCatalogService.SupportedProtocols, protocol =>
                Assert.True(protocolCounts.GetProperty(protocol).GetInt32() > 0));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAndPublish_AllowsConfiguredFastStartAndChunkSizesWithoutCatalogCeiling()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var options = new AndroidSubscriptionCatalogOptions
            {
                OutputDirectory = Path.Combine(directory, "subscriptions", "android"),
                FastStartCount = 10_001,
                ChunkSize = 37
            };
            var result = await new AndroidSubscriptionCatalogService(options)
                .GenerateAndPublishAsync(CreateCatalog(CreateRecords(100)));

            Assert.NotNull(result);
            Assert.Equal(100, result!.FastStartCount);
            Assert.Equal(3, result.ChunkCount);
            var manifest = await ReadManifestAsync(options.OutputDirectory);
            Assert.Equal(new[] { 37, 37, 26 }, manifest.Chunks.Select(chunk => chunk.Count));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAndPublish_NormalizesAliasesAndExcludesUnvalidatedRecords()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var records = CreateRecords(12);
            var aliasRecord = CreateRecord(
                "nm-vless://alias-id@alias.example:443?encryption=none#alias",
                "vless",
                DateTimeOffset.UtcNow,
                20);
            var capacityRejected = CreateRecord(
                "hy2://secret@hy2.example:443#capacity",
                "hysteria2",
                DateTimeOffset.UtcNow,
                25) with { RejectionReason = "protocol-capacity-limit" };
            var legacy = CreateRecord(
                "vless://legacy@legacy.example:443?encryption=none#legacy",
                "vless",
                DateTimeOffset.UtcNow,
                10) with { IsLegacyImport = true };
            var failed = CreateRecord(
                "trojan://failed@failed.example:443#failed",
                "trojan",
                DateTimeOffset.UtcNow,
                10) with { Status = ValidationStatus.Unhealthy };
            records.AddRange([aliasRecord, capacityRejected, legacy, failed]);

            var options = CreateOptions(directory);
            await new AndroidSubscriptionCatalogService(options)
                .GenerateAndPublishAsync(CreateCatalog(records));

            var manifest = await ReadManifestAsync(options.OutputDirectory);
            Assert.Equal(records.Count - 2, manifest.TotalConfigurations);
            var links = await ReadAllChunkLinksAsync(options.OutputDirectory, manifest);
            Assert.Contains(links, link => link.StartsWith("vless://alias-id@", StringComparison.Ordinal));
            Assert.Contains(links, link => link.StartsWith("hysteria2://secret@", StringComparison.Ordinal));
            Assert.DoesNotContain(links, link => link.Contains("legacy.example", StringComparison.Ordinal));
            Assert.DoesNotContain(links, link => link.Contains("failed.example", StringComparison.Ordinal));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAndPublish_UsesValidationHistoryToBreakLatencyTies()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var now = DateTimeOffset.UtcNow;
            var stable = CreateRecord(
                "vless://stable@stable.example:443?encryption=none#stable",
                "vless",
                now,
                50) with
            {
                ValidationHistory = Enumerable.Range(0, 5)
                    .Select(index => new ConfigurationValidationSample(
                        now.AddDays(-index),
                        ValidationStatus.Healthy,
                        50))
                    .ToList()
            };
            var intermittent = CreateRecord(
                "vless://intermittent@intermittent.example:443?encryption=none#intermittent",
                "vless",
                now,
                50) with
            {
                ValidationHistory =
                [
                    new(now.AddDays(-2), ValidationStatus.Healthy, 50),
                    new(now.AddDays(-1), ValidationStatus.Unhealthy, null),
                    new(now, ValidationStatus.Healthy, 50)
                ]
            };
            var records = CreateRecords(6);
            records.Add(stable);
            records.Add(intermittent);
            var options = CreateOptions(directory, fastStartCount: 7);

            await new AndroidSubscriptionCatalogService(options)
                .GenerateAndPublishAsync(CreateCatalog(records));

            var manifest = await ReadManifestAsync(options.OutputDirectory);
            var fastStart = await File.ReadAllLinesAsync(
                Path.Combine(options.OutputDirectory, manifest.FastStart.Path));
            Assert.Equal(stable.OriginalLink, fastStart[^1]);
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAndPublish_IsDeterministicAndPreservesLegacyOutputs()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            const string legacyOutput = "preserved-base64-output";
            await File.WriteAllTextAsync("my-sub.txt", legacyOutput);
            await File.WriteAllTextAsync("serversvalid.txt", legacyOutput);
            await File.WriteAllTextAsync("valid-servers.txt", legacyOutput);
            var records = CreateRecords(500);
            var options = CreateOptions(directory);
            var service = new AndroidSubscriptionCatalogService(options);

            var first = await service.GenerateAndPublishAsync(CreateCatalog(records));
            var firstChunks = await ReadChunkContentsAsync(options.OutputDirectory);
            var second = await service.GenerateAndPublishAsync(
                CreateCatalog(records.AsEnumerable().Reverse().ToArray()));
            var secondChunks = await ReadChunkContentsAsync(options.OutputDirectory);

            Assert.Equal(first!.CatalogVersion, second!.CatalogVersion);
            Assert.Equal(firstChunks, secondChunks);
            Assert.Equal(legacyOutput, await File.ReadAllTextAsync("my-sub.txt"));
            Assert.Equal(legacyOutput, await File.ReadAllTextAsync("serversvalid.txt"));
            Assert.Equal(legacyOutput, await File.ReadAllTextAsync("valid-servers.txt"));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAndPublish_RecoversPriorCatalogAfterInterruptedDirectorySwap()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var records = CreateRecords(100);
            var options = CreateOptions(directory);
            var service = new AndroidSubscriptionCatalogService(options);
            await service.GenerateAndPublishAsync(CreateCatalog(records));
            var originalManifest = await File.ReadAllTextAsync(
                Path.Combine(options.OutputDirectory, "manifest.json"));

            Directory.Move(options.OutputDirectory, options.OutputDirectory + ".backup");
            Directory.CreateDirectory(options.OutputDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(options.OutputDirectory, "manifest.json"),
                "{ interrupted");

            var noEligibleRecords = CreateCatalog([]);
            Assert.Null(await service.GenerateAndPublishAsync(noEligibleRecords));
            Assert.Equal(
                originalManifest,
                await File.ReadAllTextAsync(Path.Combine(options.OutputDirectory, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(
                options.OutputDirectory, "chunks", "chunk-0001.txt")));
            Assert.False(Directory.Exists(options.OutputDirectory + ".backup"));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAndPublish_RejectsDuplicateFingerprintsWithoutReplacingCatalog()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var records = CreateRecords(100);
            var options = CreateOptions(directory);
            var service = new AndroidSubscriptionCatalogService(options);
            await service.GenerateAndPublishAsync(CreateCatalog(records));
            var previousManifest = await File.ReadAllTextAsync(
                Path.Combine(options.OutputDirectory, "manifest.json"));

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.GenerateAndPublishAsync(CreateCatalog(
                    records.Append(records[0]))));

            Assert.Equal(
                previousManifest,
                await File.ReadAllTextAsync(Path.Combine(options.OutputDirectory, "manifest.json")));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AggregateAsync_PublishesAndroidCatalogAfterCompleteWorkerAggregation()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var previousMockValidation = Environment.GetEnvironmentVariable(
            "VPN_PIPELINE_MOCK_VALIDATION");
        var previousAllowIncomplete = Environment.GetEnvironmentVariable(
            "PIPELINE_ALLOW_INCOMPLETE");
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            Environment.SetEnvironmentVariable("VPN_PIPELINE_MOCK_VALIDATION", "false");
            Environment.SetEnvironmentVariable("PIPELINE_ALLOW_INCOMPLETE", "false");
            var records = CreateRecords(6)
                .Select(record => record with
                {
                    Country = "Synthetic",
                    CountryCode = "TS",
                    CountryFlag = "🌍"
                })
                .ToList();
            var configurations = records.Select(record => new PipelineConfiguration(
                record.Fingerprint,
                record.Protocol,
                record.Address,
                record.Port,
                record.OriginalLink,
                record.Name,
                record.Country,
                record.CountryCode,
                record.CountryFlag)).ToList();
            var queue = new PipelineQueue(
                1,
                "aggregate-android-test",
                1,
                configurations);
            var artifact = new ValidationArtifact(
                1,
                queue.PipelineRunId,
                "worker-01",
                DateTimeOffset.UtcNow,
                true,
                records.Select(record => new ValidationRecord(
                    record.Fingerprint,
                    record.Protocol,
                    ValidationStatus.Healthy,
                    record.LatencyMs,
                    record.LastValidatedAtUtc,
                    1,
                    0,
                    null,
                    "worker-01",
                    null,
                    record.OriginalLink,
                    record.Name,
                    record.Country,
                    record.CountryCode,
                    record.CountryFlag,
                    record.Address,
                    record.Port,
                    record.FirstSeenAtUtc,
                    ValidationRetryStatus.NotRequired,
                    null,
                    ValidationPersistenceStatus.Persisted)).ToList());
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true
            };
            await File.WriteAllTextAsync(
                "pipeline-queue.json",
                JsonSerializer.Serialize(queue, jsonOptions));
            Directory.CreateDirectory("worker-results");
            await File.WriteAllTextAsync(
                Path.Combine("worker-results", "worker-01.json"),
                JsonSerializer.Serialize(artifact, jsonOptions));

            Assert.Equal(0, await new ConfigurationPipelineCommands()
                .AggregateAsync(CancellationToken.None));

            var manifest = await ReadManifestAsync(
                Path.Combine(directory, "subscriptions", "android"));
            Assert.Equal(6, manifest.TotalConfigurations);
            Assert.Equal(6, manifest.FastStart.Count);
            Assert.Single(manifest.Chunks);
            Assert.Equal(6, (await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "android", "chunks", "chunk-0001.txt"))).Length);
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Environment.SetEnvironmentVariable(
                "VPN_PIPELINE_MOCK_VALIDATION", previousMockValidation);
            Environment.SetEnvironmentVariable(
                "PIPELINE_ALLOW_INCOMPLETE", previousAllowIncomplete);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EngineMapping_IsExactAndDoesNotTreatSingBoxProtocolsAsXray()
    {
        Assert.Equal("xray", AndroidSubscriptionCatalogService.GetEngine("vless"));
        Assert.Equal("xray", AndroidSubscriptionCatalogService.GetEngine("vmess"));
        Assert.Equal("xray", AndroidSubscriptionCatalogService.GetEngine("trojan"));
        Assert.Equal("xray", AndroidSubscriptionCatalogService.GetEngine("shadowsocks"));
        Assert.Equal("sing-box", AndroidSubscriptionCatalogService.GetEngine("hysteria2"));
        Assert.Equal("sing-box", AndroidSubscriptionCatalogService.GetEngine("tuic"));
        Assert.Equal("xray", AndroidSubscriptionCatalogService.GetEngine("nm-vless"));
        Assert.Equal("sing-box", AndroidSubscriptionCatalogService.GetEngine("hy2"));
        Assert.Null(AndroidSubscriptionCatalogService.GetEngine("wireguard"));
    }

    private static List<StoredConfiguration> CreateRecords(int count)
    {
        var protocols = AndroidSubscriptionCatalogService.SupportedProtocols;
        var now = DateTimeOffset.UtcNow;
        return Enumerable.Range(1, count)
            .Select(index => CreateRecord(
                CreateLink(index, protocols[(index - 1) % protocols.Count]),
                protocols[(index - 1) % protocols.Count],
                now.AddMinutes(-index),
                index % 500 + 1))
            .ToList();
    }

    private static StoredConfiguration CreateRecord(
        string link,
        string protocol,
        DateTimeOffset validatedAt,
        long latency)
    {
        if (!SubscriptionConfigurationParser.TryParseConfigurationLink(link, out var node) ||
            node is null)
            throw new InvalidOperationException("Synthetic Android config did not parse.");

        return new StoredConfiguration(
            ConfigurationFingerprint.FromVpnNode(node),
            protocol,
            node.Address,
            node.Port,
            link,
            node.Name,
            "Unknown",
            "",
            "🌍",
            ValidationStatus.Healthy,
            latency,
            validatedAt.AddDays(-2),
            validatedAt,
            1,
            0,
            "worker-01",
            ValidationRetryStatus.NotRequired,
            ValidationPersistenceStatus.Persisted,
            "synthetic-run",
            true,
            false,
            null)
        {
            ValidationHistory =
            [
                new(validatedAt.AddDays(-1), ValidationStatus.Healthy, latency + 10),
                new(validatedAt, ValidationStatus.Healthy, latency)
            ]
        };
    }

    private static string CreateLink(int index, string protocol)
    {
        var host = $"node-{index}.example";
        return protocol switch
        {
            "vless" when index % 6 == 1 =>
                $"nm-vless://id-{index}@{host}:443?encryption=none#node-{index}",
            "vless" =>
                $"vless://id-{index}@{host}:443?encryption=none#node-{index}",
            "vmess" => CreateVmessLink(index, host),
            "trojan" => $"trojan://password-{index}@{host}:443#{index}",
            "shadowsocks" => $"ss://aes-128-gcm:password-{index}@{host}:8388#{index}",
            "hysteria2" when index % 6 == 5 =>
                $"hy2://password-{index}@{host}:443?sni={host}#{index}",
            "hysteria2" =>
                $"hysteria2://password-{index}@{host}:443?sni={host}#{index}",
            "tuic" =>
                $"tuic://{GuidFromIndex(index)}:password-{index}@{host}:443#{index}",
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
    }

    private static string CreateVmessLink(int index, string host)
    {
        var json = JsonSerializer.Serialize(new
        {
            v = "2",
            ps = $"node-{index}",
            add = host,
            port = "443",
            id = GuidFromIndex(index),
            aid = "0",
            net = "tcp",
            type = "none",
            host = "",
            path = "",
            tls = ""
        });
        return "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static string GuidFromIndex(int index) =>
        new Guid(index, 0, 0, new byte[8]).ToString("D");

    private static ConfigurationCatalog CreateCatalog(
        IEnumerable<StoredConfiguration> records)
    {
        var now = DateTimeOffset.UtcNow;
        return new ConfigurationCatalog(
            1,
            "synthetic-revision",
            now,
            "synthetic-run",
            true,
            0,
            0,
            records.ToList());
    }

    private static AndroidSubscriptionCatalogOptions CreateOptions(
        string directory,
        int fastStartCount = 300) =>
        new()
        {
            OutputDirectory = Path.Combine(directory, "subscriptions", "android"),
            FastStartCount = fastStartCount,
            ChunkSize = 150
        };

    private static async Task<AndroidCatalogManifest> ReadManifestAsync(string directory) =>
        JsonSerializer.Deserialize<AndroidCatalogManifest>(
            await File.ReadAllTextAsync(Path.Combine(directory, "manifest.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidDataException("Android manifest was empty.");

    private static async Task<List<string>> ReadAllChunkLinksAsync(
        string directory,
        AndroidCatalogManifest manifest)
    {
        var links = new List<string>(manifest.TotalConfigurations);
        foreach (var chunk in manifest.Chunks)
            links.AddRange(await File.ReadAllLinesAsync(Path.Combine(directory, chunk.Path)));
        return links;
    }

    private static async Task<string[]> ReadChunkContentsAsync(string directory)
    {
        var manifest = await ReadManifestAsync(directory);
        return await Task.WhenAll(manifest.Chunks.Select(async chunk =>
            await File.ReadAllTextAsync(Path.Combine(directory, chunk.Path))));
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
