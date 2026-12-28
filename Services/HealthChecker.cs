using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VpnBackend.Models;

namespace VpnBackend.Services
{
    public sealed record HealthCheckMetrics(
        long TcpChecks,
        long TcpFailures,
        long TcpElapsedMilliseconds,
        long XrayChecks,
        long XrayFailures,
        long XrayElapsedMilliseconds,
        long XraySuccesses);

    /// <summary>
    /// این سروه برای تست سلامت سرورهای VPN استفاده می‌شود.
    /// ابتدا TCP را بررسی می‌کند و اگر Xray موجود باشد، یک تست پروتکل-مستقل هم انجام می‌دهد.
    /// </summary>
    public class HealthChecker
    {
        
        private const string ProbeUrl = "https://www.gstatic.com/generate_204";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly string? _xrayBinaryPath;
        private readonly TimeSpan _tcpTimeout;
        private readonly TimeSpan _xrayTimeout;
        private readonly bool _xrayOnly;
        private readonly ConcurrentDictionary<string, long> _xrayFailureCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _xrayFailureSamples = new(StringComparer.Ordinal);
        private long _tcpChecks;
        private long _tcpFailures;
        private long _tcpElapsedMilliseconds;
        private long _xrayChecks;
        private long _xrayFailures;
        private long _xrayElapsedMilliseconds;
        private long _xraySuccesses;

        public HealthChecker(
            string? xrayBinaryPath = null,
            TimeSpan? tcpTimeout = null,
            TimeSpan? xrayTimeout = null,
            bool xrayOnly = false)
        {
            _xrayBinaryPath = string.IsNullOrWhiteSpace(xrayBinaryPath)
                ? ResolveXrayPath()
                : xrayBinaryPath;
            _tcpTimeout = tcpTimeout ?? TimeSpan.FromSeconds(2);
            _xrayTimeout = xrayTimeout ?? TimeSpan.FromSeconds(15);
            _xrayOnly = xrayOnly;
        }

        public async Task<(bool IsAlive, long Ping)> CheckNodeAsync(
            string address,
            int port,
            string? link = null,
            string? protocol = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(address) || port <= 0 || port > 65535)
            {
                if (!_xrayOnly)
                    Interlocked.Increment(ref _tcpFailures);
                if (_xrayOnly)
                    RecordXrayFailure("input-validation", "invalid-endpoint", protocol);
                return (false, -1);
            }

            if (!_xrayOnly)
            {
                var tcpTimer = Stopwatch.StartNew();
                (bool IsAlive, long Ping) tcpResult;
                try
                {
                    tcpResult = await CheckTcpAsync(address, port, cancellationToken);
                }
                finally
                {
                    tcpTimer.Stop();
                    Interlocked.Increment(ref _tcpChecks);
                    Interlocked.Add(ref _tcpElapsedMilliseconds, tcpTimer.ElapsedMilliseconds);
                }

                if (!tcpResult.IsAlive)
                {
                    Interlocked.Increment(ref _tcpFailures);
                    return (false, -1);
                }
            }

            if (string.IsNullOrWhiteSpace(_xrayBinaryPath))
            {
                Interlocked.Increment(ref _xrayFailures);
                RecordXrayFailure("xray-setup", "binary-not-found", protocol);
                return (false, -1);
            }

            var xrayTimer = Stopwatch.StartNew();
            (bool IsAlive, long Ping) xrayResult;
            try
            {
                xrayResult = await CheckNodeWithXrayAsync(
                    address, port, link, protocol, _xrayBinaryPath, cancellationToken);
            }
            finally
            {
                xrayTimer.Stop();
                Interlocked.Increment(ref _xrayChecks);
                Interlocked.Add(ref _xrayElapsedMilliseconds, xrayTimer.ElapsedMilliseconds);
            }

            if (xrayResult.IsAlive)
                Interlocked.Increment(ref _xraySuccesses);
            else
                Interlocked.Increment(ref _xrayFailures);
            return xrayResult;
        }

        public HealthCheckMetrics GetMetrics() => new(
            Interlocked.Read(ref _tcpChecks),
            Interlocked.Read(ref _tcpFailures),
            Interlocked.Read(ref _tcpElapsedMilliseconds),
            Interlocked.Read(ref _xrayChecks),
            Interlocked.Read(ref _xrayFailures),
            Interlocked.Read(ref _xrayElapsedMilliseconds),
            Interlocked.Read(ref _xraySuccesses));

        public IReadOnlyDictionary<string, long> GetXrayFailureDiagnostics() =>
            _xrayFailureCounts.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        private void RecordXrayFailure(string stage, string category, string? protocol, string? detail = null)
        {
            var protocolName = string.IsNullOrWhiteSpace(protocol) ? "unknown" : protocol.ToLowerInvariant();
            var key = $"{stage}/{category}/{protocolName}";
            _xrayFailureCounts.AddOrUpdate(key, 1, static (_, count) => count + 1);
            var sampleNumber = _xrayFailureSamples.AddOrUpdate(key, 1, static (_, count) => count + 1);
            if (sampleNumber <= 3)
            {
                var detailText = string.IsNullOrWhiteSpace(detail) ? "" : $" detail={detail}";
                Console.WriteLine($"[Xray Diagnostic] failure={key}{detailText}");
            }
        }

        private async Task<(bool IsAlive, long Ping)> CheckTcpAsync(
            string address,
            int port,
            CancellationToken cancellationToken)
        {
            using var tcpClient = new TcpClient();
            var stopwatch = new Stopwatch();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_tcpTimeout);

            try
            {
                stopwatch.Start();
                await tcpClient.ConnectAsync(address, port, timeout.Token);

                if (tcpClient.Connected)
                {
                    stopwatch.Stop();
                    return (true, stopwatch.ElapsedMilliseconds);
                }

                return (false, -1);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (false, -1);
            }
            catch (Exception)
            {
                return (false, -1);
            }
        }

        private async Task<(bool IsAlive, long Ping)> CheckNodeWithXrayAsync(
            string address,
            int port,
            string? link,
            string? protocol,
            string xrayBinaryPath,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(link))
            {
                RecordXrayFailure("config-build", "missing-config", protocol);
                return (false, -1);
            }

            var socksPort = GetAvailablePort();
            string? xrayConfig;
            try
            {
                xrayConfig = BuildXrayConfig(link, address, port, protocol, socksPort);
            }
            catch (Exception ex)
            {
                RecordXrayFailure("config-build", "builder-exception", protocol, ex.GetType().Name);
                return (false, -1);
            }

            if (string.IsNullOrWhiteSpace(xrayConfig))
            {
                RecordXrayFailure("config-build", "unsupported-or-invalid-config", protocol);
                return (false, -1);
            }

            string tempFile = Path.Combine(Path.GetTempPath(), $"xray-check-{Guid.NewGuid():N}.json");
            Process? process = null;
            Task<string>? outputTask = null;
            Task<string>? errorTask = null;
            var stage = "write-config";

            try
            {
                await File.WriteAllTextAsync(tempFile, xrayConfig, cancellationToken);

                var psi = new ProcessStartInfo
                {
                    FileName = xrayBinaryPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("run");
                psi.ArgumentList.Add("-config");
                psi.ArgumentList.Add(tempFile);

                stage = "start-process";
                process = Process.Start(psi);
                if (process == null)
                {
                    RecordXrayFailure(stage, "process-start-returned-null", protocol);
                    return (false, -1);
                }

                outputTask = process.StandardOutput.ReadToEndAsync();
                errorTask = process.StandardError.ReadToEndAsync();
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cancellation.CancelAfter(_xrayTimeout);

                stage = "wait-for-socks";
                if (!await WaitForProxyAsync(process, socksPort, cancellation.Token))
                {
                    if (process.HasExited)
                    {
                        var errorOutput = await ReadProcessOutputAsync(errorTask);
                        var standardOutput = await ReadProcessOutputAsync(outputTask);
                        var category = ClassifyXrayProcessOutput(errorOutput + "\n" + standardOutput);
                        RecordXrayFailure(
                            "xray-startup",
                            category,
                            protocol,
                            $"exit={process.ExitCode}");
                    }
                    else
                    {
                        RecordXrayFailure("wait-for-socks", "startup-timeout", protocol);
                    }
                    return (false, -1);
                }

                var stopwatch = Stopwatch.StartNew();
                stage = "probe-through-socks";
                await ProbeThroughXrayAsync(socksPort, cancellation.Token, _xrayTimeout);
                stopwatch.Stop();
                return (true, stopwatch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                RecordXrayFailure(stage, "timeout", protocol);
                return (false, -1);
            }
            catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
            {
                RecordXrayFailure(stage, $"http-{(int)ex.StatusCode.Value}", protocol);
                return (false, -1);
            }
            catch (Exception)
            {
                RecordXrayFailure(stage, "exception", protocol, "see-stage-and-category");
                return (false, -1);
            }
            finally
            {
                if (process is not null)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                    }
                    catch { }

                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                    catch { }

                    if (outputTask is not null)
                    {
                        try { await outputTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                        catch (TimeoutException) { }
                        catch (OperationCanceledException) { }
                        catch (IOException) { }
                    }

                    if (errorTask is not null)
                    {
                        try { await errorTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                        catch (TimeoutException) { }
                        catch (OperationCanceledException) { }
                        catch (IOException) { }
                    }

                    process.Dispose();
                }

                try { File.Delete(tempFile); }
                catch (Exception deleteEx)
                {
                    Console.WriteLine($"[Health Warning] حذف فایل موقت Xray ناموفق بود: {deleteEx.Message}");
                }
            }
        }

        private static async Task<string> ReadProcessOutputAsync(Task<string>? outputTask)
        {
            if (outputTask is null)
                return "";
            try
            {
                return await outputTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                return "";
            }
            catch (IOException)
            {
                return "";
            }
        }

        private static string ClassifyXrayProcessOutput(string output)
        {
            var normalized = output.ToLowerInvariant();
            if (normalized.Contains("reality only supports", StringComparison.Ordinal))
                return "unsupported-reality-transport";
            if (normalized.Contains("unknown transport protocol", StringComparison.Ordinal) ||
                normalized.Contains("http transport", StringComparison.Ordinal) &&
                normalized.Contains("removed", StringComparison.Ordinal))
                return "unsupported-transport";
            if (normalized.Contains("failed to build reality", StringComparison.Ordinal) ||
                normalized.Contains("empty \"realitysettings\"", StringComparison.Ordinal))
                return "invalid-reality-config";
            if (normalized.Contains("unknown field", StringComparison.Ordinal))
                return "config-unknown-field";
            if (normalized.Contains("cannot unmarshal", StringComparison.Ordinal))
                return "config-type-mismatch";
            if (normalized.Contains("invalid character", StringComparison.Ordinal) ||
                normalized.Contains("unexpected end of json input", StringComparison.Ordinal))
                return "config-invalid-json";
            if (normalized.Contains("unknown cipher", StringComparison.Ordinal))
                return "config-unknown-cipher";
            if (normalized.Contains("unsupported security", StringComparison.Ordinal) ||
                normalized.Contains("unknown security", StringComparison.Ordinal))
                return "config-unsupported-security";
            if (normalized.Contains("invalid protocol", StringComparison.Ordinal) ||
                normalized.Contains("unknown protocol", StringComparison.Ordinal))
                return "config-invalid-protocol";
            if (normalized.Contains("failed to build inbound config", StringComparison.Ordinal))
                return "config-invalid-inbound";
            if (normalized.Contains("failed to build outbound config", StringComparison.Ordinal))
                return "config-invalid-outbound";
            if (normalized.Contains("failed to load config", StringComparison.Ordinal) ||
                normalized.Contains("failed to read config", StringComparison.Ordinal))
                return "config-rejected";
            if (normalized.Contains("failed to dial", StringComparison.Ordinal) ||
                normalized.Contains("connection refused", StringComparison.Ordinal) ||
                normalized.Contains("i/o timeout", StringComparison.Ordinal))
                return "remote-connection-failed";
            return "process-exited-before-proxy";
        }

        private static int GetAvailablePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static async Task<bool> WaitForProxyAsync(Process process, int socksPort, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && !process.HasExited)
            {
                using var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, socksPort, ct);
                    return true;
                }
                catch (SocketException)
                {
                    await Task.Delay(100, ct);
                }
            }

            return false;
        }

        private static async Task ProbeThroughXrayAsync(
            int socksPort,
            CancellationToken ct,
            TimeSpan timeout)
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectCallback = (context, token) => ConnectThroughSocksAsync(socksPort, context.DnsEndPoint, token)
            };
            using var client = new HttpClient(handler) { Timeout = timeout };
            using var response = await client.GetAsync(ProbeUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
        }

        private static async ValueTask<Stream> ConnectThroughSocksAsync(
            int socksPort, DnsEndPoint destination, CancellationToken ct)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, socksPort, ct);
                var stream = new NetworkStream(socket, ownsSocket: true);
                await stream.WriteAsync(new byte[] { 5, 1, 0 }, ct);

                var greeting = new byte[2];
                await stream.ReadExactlyAsync(greeting, ct);
                if (greeting[0] != 5 || greeting[1] != 0)
                    throw new IOException("Xray SOCKS5 proxy rejected no-auth negotiation.");

                var hostname = Encoding.ASCII.GetBytes(new System.Globalization.IdnMapping().GetAscii(destination.Host));
                if (hostname.Length is 0 or > 255)
                    throw new IOException("Probe host is not valid for SOCKS5.");

                var request = new byte[7 + hostname.Length];
                request[0] = 5;
                request[1] = 1;
                request[2] = 0;
                request[3] = 3;
                request[4] = (byte)hostname.Length;
                hostname.CopyTo(request, 5);
                request[^2] = (byte)(destination.Port >> 8);
                request[^1] = (byte)destination.Port;
                await stream.WriteAsync(request, ct);

                var reply = new byte[4];
                await stream.ReadExactlyAsync(reply, ct);
                if (reply[0] != 5 || reply[1] != 0)
                    throw new IOException($"Xray SOCKS5 connect failed with code {reply[1]}.");

                var addressLength = reply[3] switch
                {
                    1 => 4,
                    4 => 16,
                    3 => await ReadSocksDomainLengthAsync(stream, ct),
                    _ => throw new IOException("Xray SOCKS5 returned an invalid address type.")
                };
                var boundAddress = new byte[addressLength + 2];
                await stream.ReadExactlyAsync(boundAddress, ct);
                return stream;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private static async Task<int> ReadSocksDomainLengthAsync(Stream stream, CancellationToken ct)
        {
            var length = new byte[1];
            await stream.ReadExactlyAsync(length, ct);
            return length[0];
        }

        private static string? BuildXrayConfig(string link, string address, int port, string? protocol, int socksPort)
        {
            var normalizedProtocol = (protocol ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(normalizedProtocol))
            {
                if (link.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase)) normalizedProtocol = "vmess";
                else if (link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)) normalizedProtocol = "vless";
                else if (link.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase)) normalizedProtocol = "trojan";
                else if (link.StartsWith("ss://", StringComparison.OrdinalIgnoreCase)) normalizedProtocol = "ss";
            }

            normalizedProtocol = normalizedProtocol.ToLowerInvariant();

            return normalizedProtocol switch
            {
                "vmess" => BuildVmessXrayConfig(link, address, port, socksPort),
                "vless" => BuildVlessXrayConfig(link, address, port, socksPort),
                "trojan" => BuildTrojanXrayConfig(link, address, port, socksPort),
                "ss" => BuildShadowsocksXrayConfig(link, socksPort),
                _ => null
            };
        }

        private static string BuildVmessXrayConfig(string link, string address, int port, int socksPort)
        {
            var base64Json = link.Substring("vmess://".Length);
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(NormalizeBase64(base64Json)));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
            var tls = root.TryGetProperty("tls", out var tlsProp) && tlsProp.ValueKind == JsonValueKind.String ? tlsProp.GetString() ?? "none" : "none";
            var net = root.TryGetProperty("net", out var netProp) && netProp.ValueKind == JsonValueKind.String ? netProp.GetString() ?? "tcp" : "tcp";
            var alterId = root.TryGetProperty("aid", out var aidProp) && int.TryParse(aidProp.ToString(), out var parsedAlterId) ? parsedAlterId : 0;
            var cipher = root.TryGetProperty("scy", out var cipherProp) ? cipherProp.GetString() ?? "auto" : "auto";
            var serverName = GetJsonString(root, "sni") ?? GetJsonString(root, "host") ?? address;
            var networkType = GetJsonString(root, "type") ?? "none";

            var config = new
            {
                log = new { loglevel = "warning" },
                inbounds = new[]
                {
                    new
                    {
                        port = socksPort,
                        protocol = "socks",
                        settings = new { auth = "noauth", udp = true },
                        sniffing = new { enabled = true, destOverride = new[] { "http", "tls" } }
                    }
                },
                outbounds = new[]
                {
                    new
                    {
                        protocol = "vmess",
                        settings = new
                        {
                            vnext = new[]
                            {
                                new
                                {
                                    address = address,
                                    port = port,
                                    users = new[]
                                    {
                                        new { id = id, alterId, security = cipher }
                                    }
                                }
                            }
                        },
                        streamSettings = BuildStreamSettings(
                            net,
                            string.Equals(tls, "tls", StringComparison.OrdinalIgnoreCase) || tls == "1" ? "tls" : "none",
                            serverName,
                            GetJsonString(root, "fp"),
                            GetJsonString(root, "host"),
                            GetJsonString(root, "path"),
                            networkType,
                            null,
                            null,
                            null,
                            false)
                    }
                }
            };

            return JsonSerializer.Serialize(config, JsonOptions);
        }

        private static string BuildVlessXrayConfig(string link, string address, int port, int socksPort)
        {
            var uri = new Uri(link);
            var query = ParseQuery(uri.Query);
            var serverName = GetQueryValue(query, "sni") ?? GetQueryValue(query, "serverName") ?? address;
            var config = new
            {
                log = new { loglevel = "warning" },
                inbounds = new[] { new { port = socksPort, protocol = "socks", settings = new { auth = "noauth", udp = true } } },
                outbounds = new[]
                {
                    new
                    {
                        protocol = "vless",
                        settings = new
                        {
                            vnext = new[]
                            {
                                new
                                {
                                    address,
                                    port,
                                    users = new[] { new { id = Uri.UnescapeDataString(uri.UserInfo), encryption = GetQueryValue(query, "encryption") ?? "none", flow = GetQueryValue(query, "flow") ?? "", level = 0 } }
                                }
                            }
                        },
                        streamSettings = BuildStreamSettings(
                            GetQueryValue(query, "type") ?? "tcp",
                            GetQueryValue(query, "security") ?? "none",
                            serverName,
                            GetQueryValue(query, "fp"),
                            GetQueryValue(query, "host"),
                            GetQueryValue(query, "path") ?? GetQueryValue(query, "serviceName"),
                            GetQueryValue(query, "headerType"),
                            GetQueryValue(query, "pbk"),
                            GetQueryValue(query, "sid"),
                            GetQueryValue(query, "spx"),
                            IsTrue(GetQueryValue(query, "allowInsecure")))
                    }
                }
            };
            return JsonSerializer.Serialize(config, JsonOptions);
        }

        private static string BuildTrojanXrayConfig(string link, string address, int port, int socksPort)
        {
            var uri = new Uri(link);
            var query = ParseQuery(uri.Query);
            var serverName = GetQueryValue(query, "sni") ?? GetQueryValue(query, "serverName") ?? address;
            var config = new
            {
                log = new { loglevel = "warning" },
                inbounds = new[] { new { port = socksPort, protocol = "socks", settings = new { auth = "noauth", udp = true } } },
                outbounds = new[]
                {
                    new
                    {
                        protocol = "trojan",
                        settings = new
                        {
                            servers = new[] { new { address, port, password = Uri.UnescapeDataString(uri.UserInfo), email = "xray-test@example.com" } }
                        },
                        streamSettings = BuildStreamSettings(
                            GetQueryValue(query, "type") ?? "tcp",
                            GetQueryValue(query, "security") ?? "tls",
                            serverName,
                            GetQueryValue(query, "fp"),
                            GetQueryValue(query, "host"),
                            GetQueryValue(query, "path") ?? GetQueryValue(query, "serviceName"),
                            GetQueryValue(query, "headerType"),
                            null,
                            null,
                            null,
                            IsTrue(GetQueryValue(query, "allowInsecure")))
                    }
                }
            };
            return JsonSerializer.Serialize(config, JsonOptions);
        }

        private static string? BuildShadowsocksXrayConfig(string link, int socksPort)
        {
            if (!ShadowsocksLinkParser.TryParse(link, out var shadowsocks) ||
                shadowsocks is null ||
                !string.IsNullOrWhiteSpace(shadowsocks.Plugin))
                return null;

            var config = new
            {
                log = new { loglevel = "warning" },
                inbounds = new[]
                {
                    new
                    {
                        port = socksPort,
                        protocol = "socks",
                        settings = new { auth = "noauth", udp = true }
                    }
                },
                outbounds = new[]
                {
                    new
                    {
                        protocol = "shadowsocks",
                        settings = new
                        {
                            servers = new[]
                            {
                                new
                                {
                                    address = shadowsocks.Address,
                                    port = shadowsocks.Port,
                                    method = shadowsocks.Method,
                                    password = shadowsocks.Password
                                }
                            }
                        }
                    }
                }
            };

            return JsonSerializer.Serialize(config, JsonOptions);
        }

        private static JsonObject BuildStreamSettings(
            string network, string security, string? serverName, string? fingerprint,
            string? host, string? path, string? headerType, string? publicKey,
            string? shortId, string? spiderX, bool allowInsecure)
        {
            var normalizedNetwork = string.IsNullOrWhiteSpace(network) ? "tcp" : network.ToLowerInvariant();
            var normalizedSecurity = string.IsNullOrWhiteSpace(security) ? "none" : security.ToLowerInvariant();
            var stream = new JsonObject { ["network"] = normalizedNetwork, ["security"] = normalizedSecurity };
            if (normalizedSecurity == "tls")
                stream["tlsSettings"] = new JsonObject { ["serverName"] = serverName, ["allowInsecure"] = allowInsecure, ["fingerprint"] = fingerprint };
            else if (normalizedSecurity == "reality")
                stream["realitySettings"] = new JsonObject { ["serverName"] = serverName, ["fingerprint"] = fingerprint ?? "chrome", ["publicKey"] = publicKey, ["shortId"] = shortId, ["spiderX"] = spiderX ?? "" };

            if (normalizedNetwork == "ws")
                stream["wsSettings"] = new JsonObject { ["path"] = path ?? "/", ["headers"] = new JsonObject { ["Host"] = host ?? "" } };
            else if (normalizedNetwork == "grpc")
                stream["grpcSettings"] = new JsonObject { ["serviceName"] = path ?? "", ["authority"] = host ?? "", ["multiMode"] = string.Equals(headerType, "multi", StringComparison.OrdinalIgnoreCase) };
            else if (normalizedNetwork is "http" or "h2")
            {
                stream["network"] = "http";
                stream["httpSettings"] = new JsonObject
                {
                    ["path"] = path ?? "/",
                    ["host"] = new JsonArray((host ?? serverName ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(value => (JsonNode?)JsonValue.Create(value.Trim())).ToArray())
                };
            }
            else if (normalizedNetwork == "tcp" && string.Equals(headerType, "http", StringComparison.OrdinalIgnoreCase))
                stream["tcpSettings"] = new JsonObject { ["header"] = new JsonObject { ["type"] = "http" } };

            return stream;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = part.IndexOf('=');
                var key = separator < 0 ? part : part[..separator];
                var value = separator < 0 ? "" : part[(separator + 1)..];
                values[Uri.UnescapeDataString(key.Replace('+', ' '))] = Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            return values;
        }

        private static string? GetQueryValue(Dictionary<string, string> query, string key) => query.TryGetValue(key, out var value) ? value : null;

        private static bool IsTrue(string? value) => value is "1" or "true";

        private static string? GetJsonString(JsonElement element, string propertyName) =>
            element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static string ResolveXrayPath()
        {
            var candidates = new List<string>();

            var envXrayBinaryPath = Environment.GetEnvironmentVariable("XRAY_BINARY_PATH");
            var envXrayPath = Environment.GetEnvironmentVariable("XRAY_PATH");

            if (!string.IsNullOrWhiteSpace(envXrayBinaryPath)) candidates.Add(envXrayBinaryPath);
            if (!string.IsNullOrWhiteSpace(envXrayPath)) candidates.Add(envXrayPath);
            candidates.Add("/usr/local/bin/xray");
            candidates.Add("/usr/bin/xray");
            candidates.Add("/opt/xray/xray");
            candidates.Add("xray");

            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;

                if (candidate.Equals("xray", StringComparison.OrdinalIgnoreCase))
                    return "xray";

                if (File.Exists(candidate))
                    return candidate;
            }

            return string.Empty;
        }

        private static string NormalizeBase64(string base64)
        {
            var normalized = base64.Trim().Replace('-', '+').Replace('_', '/');
            while (normalized.Length % 4 != 0)
                normalized += "=";
            return normalized;
        }
    }
}