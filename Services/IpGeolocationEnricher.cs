using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WeaveNode.Models;

namespace WeaveNode.Services
{
    public sealed class IpGeolocationEnricher : IDisposable
    {
        private readonly HttpClient _http;
        private readonly ConcurrentDictionary<string, (string country, string code)> _cache = new();

        private static readonly Dictionary<string, string> CountryFlags = new()
        {
            { "US", "🇺🇸" }, { "GB", "🇬🇧" }, { "CA", "🇨🇦" }, { "AU", "🇦🇺" },
            { "DE", "🇩🇪" }, { "FR", "🇫🇷" }, { "NL", "🇳🇱" }, { "SE", "🇸🇪" },
            { "JP", "🇯🇵" }, { "SG", "🇸🇬" }, { "HK", "🇭🇰" }, { "IN", "🇮🇳" },
            { "BR", "🇧🇷" }, { "MX", "🇲🇽" }, { "RU", "🇷🇺" }, { "KR", "🇰🇷" },
            { "CH", "🇨🇭" }, { "NZ", "🇳🇿" }, { "TW", "🇹🇼" }, { "IR", "🇮🇷" },
            { "AE", "🇦🇪" }, { "TR", "🇹🇷" }, { "MY", "🇲🇾" }, { "TH", "🇹🇭" },
            { "VN", "🇻🇳" }, { "PH", "🇵🇭" }, { "ID", "🇮🇩" }, { "PK", "🇵🇰" },
        };

        public IpGeolocationEnricher()
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        }

        public async Task EnrichAsync(VpnNode node, CancellationToken cancellationToken = default)
        {
            if (_cache.TryGetValue(node.Address, out var cached))
            {
                ApplyLocation(node, cached);
                return;
            }

            try
            {
                var url = $"http://ip-api.com/json/{node.Address}";
                using var response = await _http.GetAsync(url, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[GeoIP Warning] پاسخ ناموفق از GeoIP: {(int)response.StatusCode} {response.StatusCode}");
                    return;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.GetProperty("status").GetString() != "success")
                {
                    Console.WriteLine($"[GeoIP Warning] GeoIP returned a non-success status for {node.Address}.");
                    return;
                }

                var country = root.GetProperty("country").GetString() ?? "Unknown";
                var code = root.GetProperty("countryCode").GetString() ?? "";

                var location = _cache.GetOrAdd(node.Address, (country, code));
                ApplyLocation(node, location);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine($"[GeoIP Warning] Request timed out for {node.Address}.");
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine($"[GeoIP Error] Request failed for {node.Address}: {ex.GetType().Name}");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                Console.WriteLine($"[GeoIP Error] Invalid response for {node.Address}.");
            }
        }

        public void Dispose() => _http.Dispose();

        private static void ApplyLocation(VpnNode node, (string country, string code) location)
        {
            node.Country = location.country;
            node.CountryCode = location.code;
            node.CountryFlag = GetFlag(location.code);
        }

        private static string GetFlag(string countryCode) =>
            CountryFlags.TryGetValue(countryCode?.ToUpperInvariant() ?? "", out var flag) ? flag : "🌍";
    }
}