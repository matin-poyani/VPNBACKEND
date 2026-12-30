using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WeaveNode.Models;

namespace WeaveNode.Services
{
    public sealed record SubscriptionFetchOutcome(
        List<VpnNode> Nodes,
        SourceFailureType? FailureType = null,
        string ErrorCode = "",
        long DownloadMilliseconds = 0,
        long ParseMilliseconds = 0,
        IReadOnlyList<string>? UnsupportedProtocols = null)
    {
        public bool Succeeded => FailureType is null;
    }

    public class SubscriptionConfigurationParser
    {
        private readonly HttpClient _httpClient;

        public SubscriptionConfigurationParser(HttpClient httpClient)
        {
            _httpClient = httpClient;
        }

        public Task<List<VpnNode>> ParseSubscriptionAsync(string subUrl) =>
            ParseSubscriptionAsync(subUrl, CancellationToken.None);

        public async Task<List<VpnNode>> ParseSubscriptionAsync(
            string subUrl,
            CancellationToken cancellationToken)
        {
            var outcome = await ParseSubscriptionDetailedAsync(
                subUrl, TimeSpan.FromSeconds(30), cancellationToken);
            if (!outcome.Succeeded)
            {
                Console.WriteLine(
                    $"[Parser Warning] Source {SourceRetryStateStore.GetSourceId(subUrl)} failed: {outcome.ErrorCode}.");
            }

            return outcome.Nodes;
        }

        public async Task<SubscriptionFetchOutcome> ParseSubscriptionDetailedAsync(
            string subUrl,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(subUrl, UriKind.Absolute, out var sourceUri) ||
                !sourceUri.IsWellFormedOriginalString() ||
                string.IsNullOrWhiteSpace(sourceUri.Host) ||
                (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps))
            {
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), SourceFailureType.HttpPermanent, "InvalidSourceUrl");
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            var downloadTimer = Stopwatch.StartNew();
            Stopwatch? parseTimer = null;
            try
            {
                using var response = await _httpClient.GetAsync(
                    subUrl, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);
                if (!response.IsSuccessStatusCode)
                {
                    downloadTimer.Stop();
                    var failureType = IsTransient(response.StatusCode)
                        ? SourceFailureType.HttpTransient
                        : SourceFailureType.HttpPermanent;
                    return new SubscriptionFetchOutcome(
                        new List<VpnNode>(), failureType, $"Http{(int)response.StatusCode}",
                        downloadTimer.ElapsedMilliseconds);
                }

                var base64Content = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                downloadTimer.Stop();
                if (string.IsNullOrWhiteSpace(base64Content))
                    return new SubscriptionFetchOutcome(
                        new List<VpnNode>(), SourceFailureType.EmptyContent, "EmptyContent",
                        downloadTimer.ElapsedMilliseconds);

                parseTimer = Stopwatch.StartNew();
                var decodedContent = base64Content.Contains("://", StringComparison.OrdinalIgnoreCase)
                    ? base64Content
                    : DecodeSafeBase64(base64Content);
                var lines = decodedContent
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var nodes = new List<VpnNode>();
                var unsupportedProtocols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var line in lines)
                {
                    timeoutSource.Token.ThrowIfCancellationRequested();
                    var trimmed = line.Trim();
                    if (trimmed.Length == 0)
                        continue;

                    var node = ParseNode(trimmed);
                    if (node is not null)
                        nodes.Add(node);
                    else if (TryGetUriScheme(trimmed, out var scheme) &&
                             !IsSupportedProtocol(scheme) &&
                             !IsNonProxyScheme(scheme))
                        unsupportedProtocols.Add(scheme);
                }

                parseTimer.Stop();
                return nodes.Count == 0
                    ? new SubscriptionFetchOutcome(nodes, SourceFailureType.InvalidContent, "NoSupportedConfigs",
                        downloadTimer.ElapsedMilliseconds, parseTimer.ElapsedMilliseconds,
                        unsupportedProtocols.OrderBy(protocol => protocol, StringComparer.OrdinalIgnoreCase).ToArray())
                    : new SubscriptionFetchOutcome(nodes, DownloadMilliseconds: downloadTimer.ElapsedMilliseconds,
                        ParseMilliseconds: parseTimer.ElapsedMilliseconds,
                        UnsupportedProtocols: unsupportedProtocols
                            .OrderBy(protocol => protocol, StringComparer.OrdinalIgnoreCase)
                            .ToArray());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                downloadTimer.Stop();
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), SourceFailureType.Timeout, "RequestTimeout",
                    downloadTimer.ElapsedMilliseconds);
            }
            catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
            {
                downloadTimer.Stop();
                var failureType = IsTransient(ex.StatusCode.Value)
                    ? SourceFailureType.HttpTransient
                    : SourceFailureType.HttpPermanent;
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), failureType, $"Http{(int)ex.StatusCode.Value}",
                    downloadTimer.ElapsedMilliseconds);
            }
            catch (HttpRequestException)
            {
                downloadTimer.Stop();
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), SourceFailureType.Network, "NetworkRequestFailed",
                    downloadTimer.ElapsedMilliseconds);
            }
            catch (JsonException)
            {
                downloadTimer.Stop();
                parseTimer?.Stop();
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), SourceFailureType.InvalidContent, "InvalidJson",
                    downloadTimer.ElapsedMilliseconds, parseTimer?.ElapsedMilliseconds ?? 0);
            }
            catch (UriFormatException)
            {
                downloadTimer.Stop();
                parseTimer?.Stop();
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), SourceFailureType.InvalidContent, "InvalidConfigUri",
                    downloadTimer.ElapsedMilliseconds, parseTimer?.ElapsedMilliseconds ?? 0);
            }
            catch (FormatException)
            {
                downloadTimer.Stop();
                parseTimer?.Stop();
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), SourceFailureType.InvalidContent, "InvalidEncoding",
                    downloadTimer.ElapsedMilliseconds, parseTimer?.ElapsedMilliseconds ?? 0);
            }
            catch (IOException)
            {
                downloadTimer.Stop();
                parseTimer?.Stop();
                return new SubscriptionFetchOutcome(
                    new List<VpnNode>(), SourceFailureType.Network, "ContentReadFailed",
                    downloadTimer.ElapsedMilliseconds, parseTimer?.ElapsedMilliseconds ?? 0);
            }
        }

        private static bool IsTransient(HttpStatusCode statusCode) =>
            statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
            (int)statusCode >= 500;

        private static bool TryGetUriScheme(string value, out string scheme)
        {
            scheme = "";
            var separator = value.IndexOf("://", StringComparison.Ordinal);
            if (separator is < 1 or > 32 || !char.IsAsciiLetter(value[0]))
                return false;

            var candidate = value[..separator];
            if (!candidate.All(character =>
                    char.IsAsciiLetterOrDigit(character) || character is '+' or '.' or '-'))
                return false;

            scheme = candidate.ToLowerInvariant();
            return true;
        }

        private static bool IsNonProxyScheme(string scheme) =>
            scheme is "http" or "https" or "ftp" or "mailto" or "file" or "data" or "tg";

        private static bool IsSupportedProtocol(string scheme) =>
            scheme is "vmess" or "vless" or "trojan" or "ss" or "hysteria2" or "hy2" or "tuic" or
                "anytls" or "hysteria" or "socks" or "socks4" or "socks4a" or "socks5" or "naive+https" or
                "wireguard" or "warp" or "nm-vless";

        private static VpnNode? ParseNode(string link)
        {
            try
            {
                if (link.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
                    return ParseVmess(link);

                if (link.StartsWith("ssr://", StringComparison.OrdinalIgnoreCase) &&
                    ShadowsocksRLinkParser.TryParse(link, out var shadowsocksR) &&
                    shadowsocksR is not null)
                {
                    return new VpnNode
                    {
                        Protocol = "ssr",
                        OriginalLink = link,
                        Address = shadowsocksR.Address,
                        Port = shadowsocksR.Port,
                        Name = $"SSR {shadowsocksR.Address}",
                        DisplayName = $"SSR {shadowsocksR.Address}",
                        IsAlive = false
                    };
                }

                if (link.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
                    return ParseShadowsocks(link);

                if (link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ||
                    link.StartsWith("nm-vless://", StringComparison.OrdinalIgnoreCase) ||
                    link.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase) ||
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
                    link.StartsWith("warp://", StringComparison.OrdinalIgnoreCase))
                    return ParseUrlFormat(link);
            }
            catch
            {
                // Ignore malformed configs.
            }

            return null;
        }

        public static bool TryParseConfigurationLink(string link, out VpnNode? node)
        {
            node = ParseNode(link);
            return node is not null;
        }

        private static VpnNode? ParseShadowsocks(string link)
        {
            if (!ShadowsocksLinkParser.TryParse(link, out var shadowsocks) || shadowsocks is null)
                return null;

            return new VpnNode
            {
                Protocol = "ss",
                OriginalLink = link,
                Address = shadowsocks.Address,
                Port = shadowsocks.Port,
                Name = shadowsocks.Name,
                DisplayName = shadowsocks.Name,
                IsAlive = false
            };
        }

        private static VpnNode ParseVmess(string link)
        {
            var base64Json = link.Substring("vmess://".Length);
            var jsonString = DecodeSafeBase64(base64Json);

            using var doc = JsonDocument.Parse(jsonString);
            var root = doc.RootElement;

            var name = root.TryGetProperty("ps", out var psProp)
                ? psProp.GetString() ?? "Unknown VMess"
                : "Unknown VMess";

            return new VpnNode
            {
                Protocol = "vmess",
                OriginalLink = link,
                Address = root.TryGetProperty("add", out var add) ? add.GetString() ?? "" : "",
                Port = root.TryGetProperty("port", out var port)
                    ? port.ValueKind == JsonValueKind.Number ? port.GetInt32() : int.Parse(port.GetString() ?? "0")
                    : 0,
                Name = name,
                DisplayName = name,
                IsAlive = false
            };
        }

        private static VpnNode ParseUrlFormat(string link)
        {
            var uri = new Uri(link);
            if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is < 1 or > 65535)
                throw new UriFormatException("VPN config must include a valid port.");

            var name = !string.IsNullOrEmpty(uri.Fragment)
                ? Uri.UnescapeDataString(uri.Fragment.TrimStart('#'))
                : $"{uri.Scheme.ToUpperInvariant()} {uri.Host}";

            return new VpnNode
            {
                Protocol = uri.Scheme,
                OriginalLink = link,
                Address = uri.Host,
                Port = uri.Port,
                Name = name,
                DisplayName = name,
                IsAlive = false
            };
        }

        private static string DecodeSafeBase64(string base64)
        {
            var normalized = base64.Trim().Replace('-', '+').Replace('_', '/');
            var mod4 = normalized.Length % 4;
            if (mod4 > 0)
            {
                normalized += new string('=', 4 - mod4);
            }

            var data = Convert.FromBase64String(normalized);
            return Encoding.UTF8.GetString(data);
        }
    }
}