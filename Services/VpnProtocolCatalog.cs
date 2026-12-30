namespace WeaveNode.Services;

public static class VpnProtocolCatalog
{
    private static readonly IReadOnlyDictionary<string, string> FileNames =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["anytls"] = "anytls.txt",
            ["hysteria"] = "hysteria.txt",
            ["hysteria2"] = "hysteria2.txt",
            ["naive-https"] = "naive-https.txt",
            ["shadowsocks"] = "shadowsocks.txt",
            ["socks4"] = "socks4.txt",
            ["socks4a"] = "socks4a.txt",
            ["socks5"] = "socks5.txt",
            ["ssr"] = "ssr.txt",
            ["trojan"] = "trojan.txt",
            ["tuic"] = "tuic.txt",
            ["vless"] = "vless.txt",
            ["vmess"] = "vmess.txt",
            ["warp"] = "warp.txt",
            ["wireguard"] = "wireguard.txt"
        };

    public static IReadOnlyCollection<string> ProtocolKeys =>
        FileNames.Keys.OrderBy(protocol => protocol, StringComparer.Ordinal).ToArray();

    public static bool TryResolveOutputProtocol(
        string? protocol,
        string? originalLink,
        out string outputProtocol)
    {
        outputProtocol = "";
        if (string.IsNullOrWhiteSpace(protocol) ||
            string.IsNullOrWhiteSpace(originalLink))
            return false;

        var protocolKey = protocol.Trim().ToLowerInvariant();
        var separator = originalLink.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0)
            return false;
        var scheme = originalLink[..separator].ToLowerInvariant();

        outputProtocol = protocolKey switch
        {
            "vless" or "nm-vless" when scheme is "vless" or "nm-vless" => "vless",
            "vmess" when scheme == "vmess" => "vmess",
            "trojan" when scheme == "trojan" => "trojan",
            "ss" when scheme == "ss" => "shadowsocks",
            "shadowsocks" when scheme == "ss" => "shadowsocks",
            "hysteria2" or "hy2" when scheme is "hysteria2" or "hy2" => "hysteria2",
            "tuic" when scheme == "tuic" => "tuic",
            "anytls" when scheme == "anytls" => "anytls",
            "hysteria" when scheme == "hysteria" => "hysteria",
            "socks" or "socks5" when scheme is "socks" or "socks5" => "socks5",
            "socks4" when scheme == "socks4" => "socks4",
            "socks4a" when scheme == "socks4a" => "socks4a",
            "naive+https" or "naive-https" when scheme == "naive+https" => "naive-https",
            "wireguard" when scheme == "wireguard" => "wireguard",
            "warp" when scheme == "warp" => "warp",
            "ssr" when scheme == "ssr" => "ssr",
            _ => ""
        };

        return outputProtocol.Length > 0;
    }

    public static string GetFileName(string outputProtocol) =>
        FileNames.TryGetValue(outputProtocol, out var fileName)
            ? fileName
            : throw new InvalidDataException(
                $"No subscription file is defined for protocol '{outputProtocol}'.");
}
