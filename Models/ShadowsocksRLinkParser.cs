using System.Net;
using System.Text;

namespace VpnBackend.Models;

internal sealed record ShadowsocksRLinkData(
    string Method,
    string Password,
    string Address,
    int Port);

internal static class ShadowsocksRLinkParser
{
    public static bool TryParse(string link, out ShadowsocksRLinkData? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(link) ||
            !link.StartsWith("ssr://", StringComparison.OrdinalIgnoreCase) ||
            !TryDecodeBase64(link["ssr://".Length..], out var decoded))
            return false;

        var parametersIndex = decoded.IndexOf("/?", StringComparison.Ordinal);
        if (parametersIndex >= 0)
            decoded = decoded[..parametersIndex];
        else
            decoded = decoded.TrimEnd('/');

        string address;
        string endpointFields;
        if (decoded.StartsWith("[", StringComparison.Ordinal))
        {
            var closingBracket = decoded.IndexOf(']');
            if (closingBracket < 0 ||
                closingBracket + 1 >= decoded.Length ||
                decoded[closingBracket + 1] != ':')
                return false;
            address = decoded[1..closingBracket];
            endpointFields = decoded[(closingBracket + 2)..];
        }
        else
        {
            var separator = decoded.IndexOf(':');
            if (separator <= 0)
                return false;
            address = decoded[..separator];
            endpointFields = decoded[(separator + 1)..];
        }

        var fields = endpointFields.Split(':', 5);
        if (fields.Length != 5 ||
            !int.TryParse(fields[0], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535 ||
            !fields[1].Equals("origin", StringComparison.OrdinalIgnoreCase) ||
            !fields[3].Equals("plain", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(fields[2]) ||
            !TryDecodeBase64(fields[4], out var password) ||
            string.IsNullOrWhiteSpace(password) ||
            Uri.CheckHostName(address) == UriHostNameType.Unknown)
            return false;

        parsed = new ShadowsocksRLinkData(fields[2], password, address, port);
        return true;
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
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
