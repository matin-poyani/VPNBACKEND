using System.Text;

namespace VpnBackend.Models;

internal sealed record ShadowsocksLinkData(
    string Method,
    string Password,
    string Address,
    int Port,
    string? Plugin,
    string Name);

internal static class ShadowsocksLinkParser
{
    public static bool TryParse(string link, out ShadowsocksLinkData? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(link) ||
            !link.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var value = link["ss://".Length..];
            var fragmentIndex = value.IndexOf('#');
            var name = fragmentIndex >= 0
                ? Uri.UnescapeDataString(value[(fragmentIndex + 1)..])
                : "";
            if (fragmentIndex >= 0)
                value = value[..fragmentIndex];

            var queryIndex = value.IndexOf('?');
            var plugin = queryIndex >= 0 ? GetPlugin(value[(queryIndex + 1)..]) : null;
            if (queryIndex >= 0)
                value = value[..queryIndex];

            string credentials;
            string server;
            var separator = value.LastIndexOf('@');
            if (separator >= 0)
            {
                var userInfo = Uri.UnescapeDataString(value[..separator]);
                credentials = userInfo.Contains(':')
                    ? userInfo
                    : TryDecodeBase64(userInfo, out var decodedUserInfo)
                    ? decodedUserInfo
                    : userInfo;
                server = value[(separator + 1)..];
            }
            else
            {
                if (!TryDecodeBase64(value, out var decodedValue))
                    return false;

                separator = decodedValue.LastIndexOf('@');
                if (separator < 0)
                    return false;

                credentials = decodedValue[..separator];
                server = decodedValue[(separator + 1)..];
            }

            var credentialSeparator = credentials.IndexOf(':');
            if (credentialSeparator <= 0 || credentialSeparator == credentials.Length - 1)
                return false;

            var method = credentials[..credentialSeparator];
            var password = credentials[(credentialSeparator + 1)..];
            if (!Uri.TryCreate($"http://{server}", UriKind.Absolute, out var endpoint) ||
                string.IsNullOrWhiteSpace(endpoint.Host) ||
                (endpoint.IsDefaultPort && !server.EndsWith(":80", StringComparison.Ordinal)) ||
                endpoint.Port is < 1 or > 65535 ||
                endpoint.AbsolutePath != "/")
                return false;

            parsed = new ShadowsocksLinkData(
                method,
                password,
                endpoint.Host,
                endpoint.Port,
                plugin,
                string.IsNullOrWhiteSpace(name) ? $"SS {endpoint.Host}" : name);
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? GetPlugin(string query)
    {
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var key = separator < 0 ? part : part[..separator];
            if (!string.Equals(
                    Uri.UnescapeDataString(key.Replace('+', ' ')),
                    "plugin",
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var value = separator < 0 ? "" : part[(separator + 1)..];
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return null;
    }

    private static bool TryDecodeBase64(string value, out string decoded)
    {
        decoded = "";
        var normalized = value.Trim().Replace('-', '+').Replace('_', '/');
        if (normalized.Length % 4 == 1)
            return false;

        normalized = normalized.PadRight((normalized.Length + 3) / 4 * 4, '=');
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
            return decoded.Contains(':');
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
