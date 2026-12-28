using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VpnBackend.Models
{
    public class VpnNode
    {
        public string Protocol { get; set; } = "";
        public string Address { get; set; } = "";
        public int Port { get; set; }
        public string OriginalLink { get; set; } = "";
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public bool IsAlive { get; set; }
        public long PingMs { get; set; }
        public string PingType { get; set; } = "";

        public string Country { get; set; } = "Unknown";
        public string CountryCode { get; set; } = "";
        public string CountryFlag { get; set; } = "🌍";
        public string TelegramChannelHandle { get; set; } = "@vpn_free_iranin";

        public string BuildTelegramLabel(string? channelHandle = null)
        {
            var handle = string.IsNullOrWhiteSpace(channelHandle) ? TelegramChannelHandle : channelHandle.Trim();
            var flag = string.IsNullOrWhiteSpace(CountryFlag) ? "🌍" : CountryFlag;
            var country = string.IsNullOrWhiteSpace(Country) ||
                          Country.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                ? ""
                : Country.Trim();

            var ping = PingMs > 0
                ? $" {PingType} {PingMs}ms".TrimEnd()
                : "";
            return $"{handle} {flag} {country}{ping}".Trim();
        }

        public string GetDeduplicationKey()
        {
            var canonical = OriginalLink;

            try
            {
                if (OriginalLink.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
                {
                    var encoded = OriginalLink["vmess://".Length..].Trim().Replace('-', '+').Replace('_', '/');
                    encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                    using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
                    canonical = "vmess|" + string.Join("&", document.RootElement.EnumerateObject()
                        .Where(property => !property.Name.Equals("ps", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(property => $"{property.Name.ToLowerInvariant()}={property.Value.GetRawText()}"));
                }
                else if (OriginalLink.StartsWith("ss://", StringComparison.OrdinalIgnoreCase) &&
                         ShadowsocksLinkParser.TryParse(OriginalLink, out var shadowsocks) &&
                         shadowsocks is not null)
                {
                    canonical = string.Join(
                        "|",
                        "ss",
                        shadowsocks.Method.ToLowerInvariant(),
                        shadowsocks.Password,
                        shadowsocks.Address.ToLowerInvariant(),
                        shadowsocks.Port,
                        shadowsocks.Plugin ?? "");
                }
                else if (OriginalLink.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("nm-vless://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("anytls://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("hysteria://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("socks4://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("socks4a://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("naive+https://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("wireguard://", StringComparison.OrdinalIgnoreCase) ||
                         OriginalLink.StartsWith("warp://", StringComparison.OrdinalIgnoreCase))
                {
                    var uri = new Uri(OriginalLink);
                    var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                        .Select(part =>
                        {
                            var separator = part.IndexOf('=');
                            var key = separator < 0 ? part : part[..separator];
                            var value = separator < 0 ? "" : part[(separator + 1)..];
                            return $"{Uri.UnescapeDataString(key.Replace('+', ' ')).ToLowerInvariant()}={Uri.UnescapeDataString(value.Replace('+', ' '))}";
                        })
                        .OrderBy(part => part, StringComparer.Ordinal);

                    var scheme = uri.Scheme.ToLowerInvariant() switch
                    {
                        "hy2" => "hysteria2",
                        "socks" => "socks5",
                        "nm-vless" => "vless",
                        _ => uri.Scheme.ToLowerInvariant()
                    };
                    canonical = $"{scheme}|{Uri.UnescapeDataString(uri.UserInfo)}|{uri.Host.ToLowerInvariant()}|{uri.Port}|{string.Join("&", query)}";
                }
                else if (OriginalLink.StartsWith("ssr://", StringComparison.OrdinalIgnoreCase) &&
                         ShadowsocksRLinkParser.TryParse(OriginalLink, out var shadowsocksR) &&
                         shadowsocksR is not null)
                {
                    canonical = string.Join(
                        "|",
                        "ssr",
                        shadowsocksR.Method.ToLowerInvariant(),
                        shadowsocksR.Password,
                        shadowsocksR.Address.ToLowerInvariant(),
                        shadowsocksR.Port);
                }
            }
            catch
            {
                canonical = OriginalLink;
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }
    }
}