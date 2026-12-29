using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

public static class ConfigurationFingerprint
{
    public static string FromVpnNode(VpnNode node) =>
        FromCanonicalText(Canonicalize(node.OriginalLink));

    public static string FromCanonicalText(string canonicalText)
    {
        var bytes = Encoding.UTF8.GetBytes(canonicalText);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static string Canonicalize(string originalLink)
    {
        if (string.IsNullOrWhiteSpace(originalLink))
            return "";

        var canonical = originalLink.Trim();
        try
        {
            if (canonical.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
            {
                var encoded = canonical["vmess://".Length..].Trim()
                    .Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                using var document = JsonDocument.Parse(
                    Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
                var properties = document.RootElement.EnumerateObject()
                    .Where(property => !property.Name.Equals("ps", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(property =>
                        $"{property.Name.ToLowerInvariant()}={property.Value.GetRawText()}");
                return "vmess|" + string.Join("&", properties);
            }

            if (canonical.StartsWith("ss://", StringComparison.OrdinalIgnoreCase) &&
                ShadowsocksLinkParser.TryParse(canonical, out var ss) &&
                ss is not null)
            {
                return string.Join("|",
                    "ss",
                    ss.Method.Trim().ToLowerInvariant(),
                    ss.Password,
                    ss.Address.Trim().ToLowerInvariant(),
                    ss.Port,
                    ss.Plugin ?? "");
            }

            if (Uri.TryCreate(canonical, UriKind.Absolute, out var uri))
            {
                var query = uri.Query.TrimStart('?')
                    .Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part =>
                    {
                        var separator = part.IndexOf('=');
                        var key = separator < 0 ? part : part[..separator];
                        var value = separator < 0 ? "" : part[(separator + 1)..];
                        return Uri.UnescapeDataString(key.Replace('+', ' ').Trim()).ToLowerInvariant()
                            + "="
                            + Uri.UnescapeDataString(value.Replace('+', ' ').Trim());
                    })
                    .OrderBy(part => part, StringComparer.Ordinal)
                    .ToArray();

                var scheme = uri.Scheme.ToLowerInvariant() switch
                {
                    "hy2" => "hysteria2",
                    "socks" => "socks5",
                    "nm-vless" => "vless",
                    _ => uri.Scheme.ToLowerInvariant()
                };

                var fragmentRemoved = canonical.Split('#', 2)[0];
                return fragmentRemoved.Length > 0
                    ? $"{scheme}|{Uri.UnescapeDataString(uri.UserInfo)}|{uri.Host.ToLowerInvariant()}|{uri.Port}|{string.Join("&", query)}"
                    : canonical;
            }
        }
        catch
        {
            // Fall back to the original trimmed link.
        }

        return canonical.Split('#', 2)[0].Trim();
    }
}
