using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VpnBackend.Models;

namespace VpnBackend.Services;

public sealed record PipelineOutputResult(
    PipelineCheckpoint Checkpoint,
    bool Publishable,
    string Status);

public sealed class PipelineOutputWriter
{
    public async Task<PipelineOutputResult> PrepareAndWriteAsync(
        PipelineCheckpoint checkpoint,
        UpdaterOptions options,
        CancellationToken cancellationToken)
    {
        var healthy = checkpoint.Records
            .Where(record => record.Status == ValidationStatus.Healthy)
            .ToList();
        var previousHealthyCount = ReadPreviousHealthyCount("valid-servers.txt");
        if (healthy.Count == 0 ||
            (previousHealthyCount > 0 &&
             (double)healthy.Count / previousHealthyCount < options.MinimumHealthyNodeRatio))
        {
            await WriteRunMarkerAsync(false, "healthy-node-count-degraded", checkpoint, cancellationToken);
            Console.WriteLine(
                "[Pipeline Output] Healthy-node count is zero or unexpectedly degraded; existing outputs are unchanged.");
            return new PipelineOutputResult(checkpoint, false, "healthy-node-count-degraded");
        }

        var nodes = healthy.ToDictionary(
            record => record.ConfigHash,
            ToVpnNode,
            StringComparer.Ordinal);
        using (var geoIp = new GeoIPService())
        {
            var addressGroups = nodes.Values
                .Where(node => node.Country.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                .GroupBy(node => node.Address, StringComparer.OrdinalIgnoreCase)
                .Where(group => !string.IsNullOrWhiteSpace(group.Key));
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
                    await geoIp.EnrichAsync(first, token);
                    foreach (var node in group)
                    {
                        node.Country = first.Country;
                        node.CountryCode = first.CountryCode;
                        node.CountryFlag = first.CountryFlag;
                    }
                });
        }

        foreach (var node in nodes.Values)
        {
            node.PingType = "VPN RTT";
            node.DisplayName = node.BuildTelegramLabel(TelegramConfig.ChannelHandle);
            node.Name = node.DisplayName;
            node.OriginalLink = ApplyConfigDisplayName(node.OriginalLink, node.DisplayName);
        }

        var records = checkpoint.Records
            .Select(record => record.Status != ValidationStatus.Healthy
                ? record
                : record with
                {
                    OriginalLink = nodes[record.ConfigHash].OriginalLink,
                    Name = nodes[record.ConfigHash].Name,
                    Country = nodes[record.ConfigHash].Country,
                    CountryCode = nodes[record.ConfigHash].CountryCode,
                    CountryFlag = nodes[record.ConfigHash].CountryFlag
                })
            .OrderBy(record => record.ConfigHash, StringComparer.Ordinal)
            .ToList();
        var preparedCheckpoint = checkpoint with { Records = records };

        var subscription = string.Join(
            "\n",
            records.Where(record => record.Status == ValidationStatus.Healthy)
                .OrderBy(record => record.LatencyMs ?? long.MaxValue)
                .Select(record => record.OriginalLink));
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(subscription));
        await WriteOutputsAtomicallyAsync(encoded, cancellationToken);
        await WriteRunMarkerAsync(true, "publishable", preparedCheckpoint, cancellationToken);
        Console.WriteLine($"[Pipeline Output] Published {healthy.Count} healthy configurations.");
        return new PipelineOutputResult(preparedCheckpoint, true, "publishable");
    }

    private static VpnNode ToVpnNode(ValidationRecord record)
    {
        return new VpnNode
        {
            Protocol = record.Protocol,
            Address = record.Address,
            Port = record.Port,
            OriginalLink = record.OriginalLink ?? "",
            Name = record.Name ?? "",
            Country = record.Country,
            CountryCode = record.CountryCode,
            CountryFlag = record.CountryFlag,
            IsAlive = true,
            PingMs = record.LatencyMs ?? 0
        };
    }

    private static int ReadPreviousHealthyCount(string path)
    {
        if (!File.Exists(path))
            return 0;

        var value = File.ReadAllText(path).Trim();
        var separator = value.IndexOf(':');
        if (separator >= 0 && int.TryParse(value[(separator + 1)..].Trim(), out var count))
            return count;

        var content = TryDecode(value) ?? value;
        return content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => IsSupportedConfigLink(line.Trim()));
    }

    private static string? TryDecode(string value)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsSupportedConfigLink(string link) =>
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

    private static string ApplyConfigDisplayName(string originalLink, string displayName)
    {
        if (originalLink.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var encoded = originalLink["vmess://".Length..].Trim()
                    .Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                var node = JsonNode.Parse(json) as JsonObject;
                if (node is null)
                    return originalLink;
                node["ps"] = displayName;
                return "vmess://" + Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions
                    {
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    })));
            }
            catch (FormatException)
            {
                return originalLink;
            }
            catch (JsonException)
            {
                return originalLink;
            }
        }

        if (!IsSupportedConfigLink(originalLink) ||
            originalLink.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
            return originalLink;

        var fragmentIndex = originalLink.IndexOf('#', StringComparison.Ordinal);
        var basePart = fragmentIndex >= 0 ? originalLink[..fragmentIndex] : originalLink;
        return $"{basePart}#{Uri.EscapeDataString(displayName)}";
    }

    private static async Task WriteOutputsAtomicallyAsync(
        string content,
        CancellationToken cancellationToken)
    {
        const string subscriptionPath = "my-sub.txt";
        const string serversPath = "valid-servers.txt";
        var subscriptionTemp = subscriptionPath + ".tmp";
        var serversTemp = serversPath + ".tmp";
        var subscriptionBackup = subscriptionPath + ".bak";
        var serversBackup = serversPath + ".bak";
        var subscriptionExisted = File.Exists(subscriptionPath);
        var serversExisted = File.Exists(serversPath);
        var preserveBackups = false;

        try
        {
            await File.WriteAllTextAsync(subscriptionTemp, content, cancellationToken);
            await File.WriteAllTextAsync(serversTemp, content, cancellationToken);
            if (subscriptionExisted)
                File.Copy(subscriptionPath, subscriptionBackup, overwrite: true);
            if (serversExisted)
                File.Copy(serversPath, serversBackup, overwrite: true);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(subscriptionTemp, subscriptionPath, overwrite: true);
            File.Move(serversTemp, serversPath, overwrite: true);
        }
        catch (Exception publishException)
        {
            try
            {
                RestoreFile(subscriptionPath, subscriptionBackup, subscriptionExisted);
                RestoreFile(serversPath, serversBackup, serversExisted);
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
            TryDelete(serversTemp);
            if (!preserveBackups)
            {
                TryDelete(subscriptionBackup);
                TryDelete(serversBackup);
            }
        }
    }

    private static void RestoreFile(string path, string backup, bool existed)
    {
        if (existed && File.Exists(backup))
        {
            File.Move(backup, path, overwrite: true);
            return;
        }

        if (!existed)
            TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task WriteRunMarkerAsync(
        bool publishable,
        string status,
        PipelineCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        const string markerPath = ".updater-result.json";
        var temporaryPath = markerPath + ".tmp";
        var marker = new
        {
            publishable,
            status,
            completedAtUtc = DateTimeOffset.UtcNow,
            metrics = new Dictionary<string, long>
            {
                ["output_nodes"] = checkpoint.Records.Count(record =>
                    record.Status == ValidationStatus.Healthy)
            }
        };
        try
        {
            await using (var stream = new FileStream(
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, marker, cancellationToken: cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporaryPath, markerPath, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }
}
