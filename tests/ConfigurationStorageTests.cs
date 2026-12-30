using System.Text;
using System.Text.Json;
using WeaveNode.Models;
using WeaveNode.Services;
using Xunit;

namespace WeaveNode.Tests;

[Collection("CurrentDirectory")]
public sealed class ConfigurationStorageTests
{
    [Fact]
    public async Task SynchronizeOutputs_MigratesLegacySubscriptionsAndPreservesAliases()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var links = new[]
            {
                "vless://first@server.example:443?encryption=none#first",
                "trojan://secret@other.example:443#other"
            };
            var plain = string.Join('\n', links);
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));
            await File.WriteAllTextAsync("my-sub.txt", encoded);
            await File.WriteAllTextAsync("valid-servers.txt", encoded);
            await File.WriteAllTextAsync("serversvalid.txt", plain);

            await CreateStorage(directory).SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "run-1", []));

            var masterLinks = await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "all-configs.txt"));
            Assert.Equal(2, masterLinks.Length);
            Assert.Equal(links.OrderBy(link => link, StringComparer.Ordinal),
                masterLinks.OrderBy(link => link, StringComparer.Ordinal));

            var aliasContents = new[]
            {
                await File.ReadAllTextAsync("my-sub.txt"),
                await File.ReadAllTextAsync("valid-servers.txt"),
                await File.ReadAllTextAsync("serversvalid.txt")
            };
            Assert.All(aliasContents, content =>
                Assert.Equal(
                    links.OrderBy(link => link, StringComparer.Ordinal),
                    Encoding.UTF8.GetString(Convert.FromBase64String(content))
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .OrderBy(link => link, StringComparer.Ordinal)));
            Assert.All(aliasContents.Skip(1), content => Assert.Equal(aliasContents[0], content));

            var migratedCatalog = await ReadCatalogAsync(directory);
            Assert.Equal(2, migratedCatalog.Records.Count);
            Assert.All(migratedCatalog.Records, record => Assert.True(record.IsLegacyImport));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SynchronizeOutputs_WritesEverySupportedProtocolAndDeduplicatesAliases()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var links = CreateSupportedLinks();
            links.Add("nm-vless://vless-id@server.example:443?encryption=none#alias");
            var records = links.Select(link => CreateHealthyRecord(link, 25)).ToList();

            await CreateStorage(directory).SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "run-protocols", records));

            var master = await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "all-configs.txt"));
            var catalog = await ReadCatalogAsync(directory);
            Assert.True(
                master.Length == VpnProtocolCatalog.ProtocolKeys.Count,
                $"Expected {VpnProtocolCatalog.ProtocolKeys.Count} master entries; found " +
                $"{catalog.Records.Count} catalog records: " +
                string.Join(", ", catalog.Records.Select(record => record.Protocol)) +
                $"; written links: {string.Join(" || ", master)}");

            foreach (var protocol in VpnProtocolCatalog.ProtocolKeys)
            {
                var path = Path.Combine(
                    directory, "subscriptions", "protocols",
                    VpnProtocolCatalog.GetFileName(protocol));
                var protocolLinks = await File.ReadAllLinesAsync(path);
                Assert.Single(protocolLinks);
            }

            Assert.True(
                catalog.Records.Count == VpnProtocolCatalog.ProtocolKeys.Count,
                $"Expected one entry for each protocol; found: " +
                string.Join(", ", catalog.Records.Select(record => record.Protocol)));
            Assert.Equal(1, catalog.Records.Count(record => record.Protocol == "vless"));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SynchronizeOutputs_KeepsMasterCompleteWhenProtocolLimitIsReached()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var options = CreateOptions(directory, vlessLimit: 2);
            var records = new[]
            {
                CreateHealthyRecord("vless://slow@server.example:443?encryption=none#slow", 300),
                CreateHealthyRecord("vless://fast@server.example:443?encryption=none#fast", 50),
                CreateHealthyRecord("vless://middle@server.example:443?encryption=none#middle", 100)
            };

            await new ConfigurationStorageService(options).SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "run-cap", records.ToList()));

            var master = await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "all-configs.txt"));
            var vless = await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "protocols", "vless.txt"));
            Assert.Equal(3, master.Length);
            Assert.Equal(2, vless.Length);
            Assert.Contains(vless, link => link.Contains("fast@", StringComparison.Ordinal));
            Assert.Contains(vless, link => link.Contains("middle@", StringComparison.Ordinal));
            Assert.DoesNotContain(vless, link => link.Contains("slow@", StringComparison.Ordinal));

            var statistics = await ReadStatisticsAsync(directory);
            Assert.Equal(1, statistics.Protocols["vless"].CapacityRejectedCount);
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SynchronizeOutputs_EnforcesDefaultOneThousandProtocolLimit()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var records = Enumerable.Range(1, 1001)
                .Select(index => CreateHealthyRecord(
                    $"vless://id{index}@server{index}.example:443?encryption=none#node{index}",
                    index))
                .ToList();

            await CreateStorage(directory).SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "run-default-cap", records));

            Assert.Equal(1001, (await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "all-configs.txt"))).Length);
            Assert.Equal(1000, (await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "protocols", "vless.txt"))).Length);
            var statistics = await ReadStatisticsAsync(directory);
            Assert.Equal(1, statistics.Protocols["vless"].CapacityRejectedCount);
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RecoverOutputs_RebuildsDamagedProjectionsFromCatalog()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var link = "vless://stable@server.example:443?encryption=none#stable";
            var storage = CreateStorage(directory);
            await storage.SynchronizeOutputsAsync(new PipelineCheckpoint(
                1,
                DateTimeOffset.UtcNow,
                "run-recovery",
                [CreateHealthyRecord(link, 40)]));

            var masterPath = Path.Combine(directory, "subscriptions", "all-configs.txt");
            var protocolPath = Path.Combine(directory, "subscriptions", "protocols", "vless.txt");
            await File.WriteAllTextAsync(masterPath, "truncated");
            File.Delete(protocolPath);

            Assert.True(await CreateStorage(directory).RecoverOutputsAsync());

            Assert.Equal(link, await File.ReadAllTextAsync(masterPath));
            Assert.Equal(link, await File.ReadAllTextAsync(protocolPath));
            Assert.Equal("Completed", (await ReadStorageCheckpointAsync(directory)).State);
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RecoverOutputs_CompletesPendingCatalogAndProjectionTransaction()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var first = CreateHealthyRecord(
                "vless://first@server.example:443?encryption=none#first",
                40);
            var second = CreateHealthyRecord(
                "vless://second@server.example:443?encryption=none#second",
                30);
            await CreateStorage(directory).SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "run-interrupted", [first]));

            var metadata = Path.Combine(directory, "subscriptions", "metadata");
            var catalogPath = Path.Combine(metadata, "configurations.json");
            var originalCatalog = await ReadCatalogAsync(directory);
            var stagedCatalog = originalCatalog with
            {
                RevisionId = Guid.NewGuid().ToString("N"),
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Records = originalCatalog.Records
                    .Append(CreateStoredConfiguration(second, "run-interrupted"))
                    .ToList()
            };
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true
            };
            await File.WriteAllTextAsync(
                catalogPath + ".tmp",
                JsonSerializer.Serialize(stagedCatalog, jsonOptions));
            await File.WriteAllTextAsync(
                Path.Combine(metadata, "checkpoints.json"),
                JsonSerializer.Serialize(
                    new StorageCheckpointDocument(
                        1,
                        "interrupted-transaction",
                        "run-interrupted",
                        "Pending",
                        stagedCatalog.RevisionId,
                        DateTimeOffset.UtcNow,
                        2,
                        2,
                        [],
                        null),
                    jsonOptions));
            await File.WriteAllTextAsync(
                Path.Combine(directory, "subscriptions", "protocols", "vless.txt"),
                "partially-replaced");

            Assert.True(await CreateStorage(directory).RecoverOutputsAsync());

            var masterLinks = await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "all-configs.txt"));
            Assert.Equal(
                new[] { first.OriginalLink, second.OriginalLink }
                    .OrderBy(link => link, StringComparer.Ordinal),
                masterLinks.OrderBy(link => link, StringComparer.Ordinal));
            Assert.Equal(
                "Completed",
                (await ReadStorageCheckpointAsync(directory)).State);
            Assert.False(File.Exists(catalogPath + ".tmp"));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentOutputSynchronization_DoesNotDuplicateConfiguration()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var record = CreateHealthyRecord(
                "vless://single@server.example:443?encryption=none#single",
                30);
            var checkpoint = new PipelineCheckpoint(
                1, DateTimeOffset.UtcNow, "run-concurrent", [record]);
            var first = CreateStorage(directory);
            var second = CreateStorage(directory);

            await Task.WhenAll(
                first.SynchronizeOutputsAsync(checkpoint),
                second.SynchronizeOutputsAsync(checkpoint));

            Assert.Single(await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "all-configs.txt")));
            Assert.Single(await File.ReadAllLinesAsync(
                Path.Combine(directory, "subscriptions", "protocols", "vless.txt")));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SynchronizeOutputs_RetainsBoundedValidationHistoryAcrossRuns()
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = CreateTemporaryDirectory();
        try
        {
            Environment.CurrentDirectory = directory;
            var storage = CreateStorage(directory);
            var healthy = CreateHealthyRecord(
                "vless://history@server.example:443?encryption=none#history",
                40);

            await storage.SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "history-1", [healthy]));
            await storage.SynchronizeOutputsAsync(
                new PipelineCheckpoint(
                    1,
                    DateTimeOffset.UtcNow,
                    "history-2",
                    [healthy with
                    {
                        Status = ValidationStatus.Unhealthy,
                        LatencyMs = null,
                        FailureCount = 1,
                        LastTestedAtUtc = DateTimeOffset.UtcNow
                    }]));
            await storage.SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "history-3", [healthy]));
            await storage.SynchronizeOutputsAsync(
                new PipelineCheckpoint(1, DateTimeOffset.UtcNow, "history-3", [healthy]));

            var stored = (await ReadCatalogAsync(directory)).Records.Single();
            Assert.Equal(
                new[]
                {
                    ValidationStatus.Healthy,
                    ValidationStatus.Unhealthy,
                    ValidationStatus.Healthy
                },
                stored.ValidationHistory.Select(sample => sample.Status));
            Assert.Equal("history-3", stored.LastSeenPipelineRunId);
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Directory.Delete(directory, recursive: true);
        }
    }

    private static List<string> CreateSupportedLinks()
    {
        var vmessJson = JsonSerializer.Serialize(new
        {
            v = "2",
            ps = "vmess",
            add = "vmess.example",
            port = "443",
            id = "vmess-id",
            aid = "0",
            net = "tcp",
            type = "none",
            host = "",
            path = "",
            tls = ""
        });
        var ssrPayload = "ssr.example:8388:origin:aes-256-cfb:plain:" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes("password"));

        return
        [
            "anytls://secret@anytls.example:443#anytls",
            "hysteria://secret@hysteria.example:443#hysteria",
            "hysteria2://secret@hysteria2.example:443#hysteria2",
            "naive+https://user:secret@naive.example:443#naive",
            "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@shadowsocks.example:8388#ss",
            "socks4://user:secret@socks4.example:1080#socks4",
            "socks4a://user:secret@socks4a.example:1080#socks4a",
            "socks5://user:secret@socks5.example:1080#socks5",
            "ssr://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(ssrPayload)),
            "trojan://secret@trojan.example:443#trojan",
            "tuic://tuic-id:secret@tuic.example:443#tuic",
            "vless://vless-id@server.example:443?encryption=none#vless",
            "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(vmessJson)),
            "warp://secret@warp.example:443#warp",
            "wireguard://secret@wireguard.example:51820?publicKey=key#wireguard"
        ];
    }

    private static ValidationRecord CreateHealthyRecord(string link, long latency)
    {
        if (!SubscriptionConfigurationParser.TryParseConfigurationLink(link, out var node) ||
            node is null)
            throw new InvalidOperationException($"Test configuration did not parse: {link}");

        return new ValidationRecord(
            ConfigurationFingerprint.FromVpnNode(node),
            node.Protocol,
            ValidationStatus.Healthy,
            latency,
            DateTimeOffset.UtcNow,
            1,
            0,
            null,
            "worker-01",
            null,
            link,
            node.Name,
            "Unknown",
            "",
            "🌍",
            node.Address,
            node.Port,
            DateTimeOffset.UtcNow,
            ValidationRetryStatus.NotRequired,
            null,
            ValidationPersistenceStatus.Persisted);
    }

    private static StoredConfiguration CreateStoredConfiguration(
        ValidationRecord record,
        string pipelineRunId) =>
        new(
            record.ConfigHash,
            "vless",
            record.Address,
            record.Port,
            record.OriginalLink!,
            record.Name!,
            record.Country,
            record.CountryCode,
            record.CountryFlag,
            record.Status,
            record.LatencyMs,
            record.FirstSeenAtUtc!.Value,
            record.LastTestedAtUtc,
            record.ValidationVersion,
            record.FailureCount,
            record.WorkerId,
            record.RetryStatus,
            ValidationPersistenceStatus.Persisted,
            pipelineRunId,
            true,
            false,
            null);

    private static ConfigurationStorageService CreateStorage(string directory) =>
        new(CreateOptions(directory));

    private static ConfigurationStorageOptions CreateOptions(
        string directory,
        int? vlessLimit = null)
    {
        var limits = VpnProtocolCatalog.ProtocolKeys.ToDictionary(
            protocol => protocol,
            _ => ConfigurationStorageOptions.DefaultMaximumConfigurationsPerProtocol,
            StringComparer.Ordinal);
        if (vlessLimit.HasValue)
            limits["vless"] = vlessLimit.Value;

        return new ConfigurationStorageOptions
        {
            MasterFile = Path.Combine(directory, "subscriptions", "all-configs.txt"),
            ProtocolDirectory = Path.Combine(directory, "subscriptions", "protocols"),
            MetadataDirectory = Path.Combine(directory, "subscriptions", "metadata"),
            MaximumConfigurationsPerProtocol = limits
        };
    }

    private static async Task<ConfigurationCatalog> ReadCatalogAsync(string directory) =>
        JsonSerializer.Deserialize<ConfigurationCatalog>(
            await File.ReadAllTextAsync(
                Path.Combine(directory, "subscriptions", "metadata", "configurations.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidDataException("Configuration catalog did not deserialize.");

    private static async Task<ProtocolStorageStatistics> ReadStatisticsAsync(string directory) =>
        JsonSerializer.Deserialize<ProtocolStorageStatistics>(
            await File.ReadAllTextAsync(
                Path.Combine(directory, "subscriptions", "metadata", "protocol-statistics.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidDataException("Protocol statistics did not deserialize.");

    private static async Task<StorageCheckpointDocument> ReadStorageCheckpointAsync(string directory) =>
        JsonSerializer.Deserialize<StorageCheckpointDocument>(
            await File.ReadAllTextAsync(
                Path.Combine(directory, "subscriptions", "metadata", "checkpoints.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidDataException("Storage checkpoint did not deserialize.");

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
