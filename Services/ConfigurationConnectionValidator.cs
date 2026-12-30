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
using WeaveNode.Models;

namespace WeaveNode.Services
{
    public sealed record ConnectionValidationMetrics(
        long TcpChecks,
        long TcpFailures,
        long TcpElapsedMilliseconds,
        long XrayChecks,
        long XrayFailures,
        long XrayElapsedMilliseconds,
        long XraySuccesses,
        long SingBoxChecks,
        long SingBoxFailures,
        long SingBoxElapsedMilliseconds,
        long SingBoxSuccesses);

    /// <summary>
    /// این سروه برای تست سلامت سرورهای VPN استفاده می‌شود.
    /// Runs the native proxy runtime for each supported protocol and optionally performs a TCP precheck.
    /// </summary>
    public class ConfigurationConnectionValidator
    {
        
        private const string ProbeUrl = "https://www.gstatic.com/generate_204";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly string? _xrayBinaryPath;
        private readonly string? _singBoxBinaryPath;
        private readonly TimeSpan _tcpTimeout;
        private readonly TimeSpan _proxyTimeout;
        private readonly bool _runtimeOnly;
        private readonly ConcurrentDictionary<string, long> _healthFailureCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _healthFailureSamples = new(StringComparer.Ordinal);
        private long _tcpChecks;
        private long _tcpFailures;
        private long _tcpElapsedMilliseconds;
        private long _xrayChecks;
        private long _xrayFailures;
        private long _xrayElapsedMilliseconds;
        private long _xraySuccesses;
        private long _singBoxChecks;
        private long _singBoxFailures;
        private long _singBoxElapsedMilliseconds;
        private long _singBoxSuccesses;

        public ConfigurationConnectionValidator(
            string? xrayBinaryPath = null,
            TimeSpan? tcpTimeout = null,
            TimeSpan? proxyTimeout = null,
            bool runtimeOnly = false,
            string? singBoxBinaryPath = null)
        {
            _xrayBinaryPath = string.IsNullOrWhiteSpace(xrayBinaryPath)
                ? ResolveXrayPath()
                : xrayBinaryPath;
            _singBoxBinaryPath = string.IsNullOrWhiteSpace(singBoxBinaryPath)
                ? ResolveSingBoxPath()
                : singBoxBinaryPath;
            _tcpTimeout = tcpTimeout ?? TimeSpan.FromSeconds(2);
            _proxyTimeout = proxyTimeout ?? TimeSpan.FromSeconds(15);
            _runtimeOnly = runtimeOnly;
        }

        public async Task<(bool IsAlive, long Ping)> ValidateConnectionAsync(
            string address,
            int port,
            string? link = null,
            string? protocol = null,
            CancellationToken cancellationToken = default)
        {
            var runtime = GetRuntime(protocol, link);
            if (runtime is null)
            {
                RecordHealthFailure("unsupported", "runtime-selection", "unsupported-protocol", protocol);
                return (false, -1);
            }

            if (string.IsNullOrEmpty(address) || port <= 0 || port > 65535)
            {
                if (!_runtimeOnly)
                    Interlocked.Increment(ref _tcpFailures);
                RecordHealthFailure(runtime, "input-validation", "invalid-endpoint", protocol);
                return (false, -1);
            }

            if (!_runtimeOnly)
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

            var runtimeTimer = Stopwatch.StartNew();
            (bool IsAlive, long Ping) result;
            try
            {
                if (runtime == "sing-box")
                {
                    if (string.IsNullOrWhiteSpace(_singBoxBinaryPath))
                    {
                        RecordHealthFailure(runtime, "setup", "binary-not-found", protocol);
                        result = (false, -1);
                    }
                    else
                    {
                        result = await CheckNodeWithSingBoxAsync(
                            link, protocol, _singBoxBinaryPath, cancellationToken);
                    }
                }
                else if (string.IsNullOrWhiteSpace(_xrayBinaryPath))
                {
                    RecordHealthFailure(runtime, "setup", "binary-not-found", protocol);
                    result = (false, -1);
                }
                else
                {
                    result = await CheckNodeWithXrayAsync(
                        address, port, link, protocol, _xrayBinaryPath, cancellationToken);
                }
            }
            finally
            {
                runtimeTimer.Stop();
                if (runtime == "sing-box")
                {
                    Interlocked.Increment(ref _singBoxChecks);
                    Interlocked.Add(ref _singBoxElapsedMilliseconds, runtimeTimer.ElapsedMilliseconds);
                }
                else
                {
                    Interlocked.Increment(ref _xrayChecks);
                    Interlocked.Add(ref _xrayElapsedMilliseconds, runtimeTimer.ElapsedMilliseconds);
                }
            }

            if (result.IsAlive)
            {
                if (runtime == "sing-box")
                    Interlocked.Increment(ref _singBoxSuccesses);
                else
                    Interlocked.Increment(ref _xraySuccesses);
            }
            else
            {
                if (runtime == "sing-box")
                    Interlocked.Increment(ref _singBoxFailures);
                else
                    Interlocked.Increment(ref _xrayFailures);
            }
            return result;
        }

        public ConnectionValidationMetrics GetMetrics() => new(
            Interlocked.Read(ref _tcpChecks),
            Interlocked.Read(ref _tcpFailures),
            Interlocked.Read(ref _tcpElapsedMilliseconds),
            Interlocked.Read(ref _xrayChecks),
            Interlocked.Read(ref _xrayFailures),
            Interlocked.Read(ref _xrayElapsedMilliseconds),
            Interlocked.Read(ref _xraySuccesses),
            Interlocked.Read(ref _singBoxChecks),
            Interlocked.Read(ref _singBoxFailures),
            Interlocked.Read(ref _singBoxElapsedMilliseconds),
            Interlocked.Read(ref _singBoxSuccesses));

        public IReadOnlyDictionary<string, long> GetHealthFailureDiagnostics() =>
            _healthFailureCounts.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        private void RecordHealthFailure(string runtime, string stage, string category, string? protocol, string? detail = null)
        {
            var protocolName = string.IsNullOrWhiteSpace(protocol) ? "unknown" : protocol.ToLowerInvariant();
            var key = $"{runtime}/{stage}/{category}/{protocolName}";
            _healthFailureCounts.AddOrUpdate(key, 1, static (_, count) => count + 1);
            var sampleNumber = _healthFailureSamples.AddOrUpdate(key, 1, static (_, count) => count + 1);
            if (sampleNumber <= 3)
            {
                var detailText = string.IsNullOrWhiteSpace(detail) ? "" : $" detail={detail}";
                Console.WriteLine($"[Health Diagnostic] failure={key}{detailText}");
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

        private static string? GetRuntime(string? protocol, string? link)
        {
            var normalizedProtocol = protocol?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(normalizedProtocol) &&
                Uri.TryCreate(link, UriKind.Absolute, out var uri))
                normalizedProtocol = uri.Scheme.ToLowerInvariant();

            return normalizedProtocol switch
            {
                "vless" or "nm-vless" or "vmess" or "trojan" or "ss" => "xray",
                "hysteria2" or "hy2" or "tuic" or "anytls" or "hysteria" or
                    "socks" or "socks4" or "socks4a" or "socks5" or "naive+https" or
                    "wireguard" or "warp" or "ssr" => "sing-box",
                _ => null
            };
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
                RecordHealthFailure("xray", "config-build", "missing-config", protocol);
                return (false, -1);
            }

            var socksPort = GetAvailablePort();
            string? config;
            try
            {
                config = BuildXrayConfig(link, address, port, protocol, socksPort);
            }
            catch (Exception ex)
            {
                RecordHealthFailure("xray", "config-build", "builder-exception", protocol, ex.GetType().Name);
                return (false, -1);
            }

            if (string.IsNullOrWhiteSpace(config))
            {
                RecordHealthFailure("xray", "config-build", "unsupported-or-invalid-config", protocol);
                return (false, -1);
            }

            return await CheckNodeWithProxyAsync(
                "xray", xrayBinaryPath, config, socksPort, ["run", "-config"], protocol, cancellationToken);
        }

        private async Task<(bool IsAlive, long Ping)> CheckNodeWithSingBoxAsync(
            string? link,
            string? protocol,
            string singBoxBinaryPath,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(link))
            {
                RecordHealthFailure("sing-box", "config-build", "missing-config", protocol);
                return (false, -1);
            }

            var socksPort = GetAvailablePort();
            string? config;
            try
            {
                config = BuildSingBoxConfig(link, protocol, socksPort);
            }
            catch (Exception ex)
            {
                RecordHealthFailure("sing-box", "config-build", "builder-exception", protocol, ex.GetType().Name);
                return (false, -1);
            }

            if (string.IsNullOrWhiteSpace(config))
            {
                RecordHealthFailure("sing-box", "config-build", "unsupported-or-invalid-config", protocol);
                return (false, -1);
            }

            return await CheckNodeWithProxyAsync(
                "sing-box", singBoxBinaryPath, config, socksPort, ["run", "-c"], protocol, cancellationToken);
        }

        private async Task<(bool IsAlive, long Ping)> CheckNodeWithProxyAsync(
            string runtime,
            string binaryPath,
            string config,
            int socksPort,
            IReadOnlyList<string> commandArguments,
            string? protocol,
            CancellationToken cancellationToken)
        {
            var tempFile = Path.Combine(Path.GetTempPath(), $"{runtime}-check-{Guid.NewGuid():N}.json");
            Process? process = null;
            Task<string>? outputTask = null;
            Task<string>? errorTask = null;
            var stage = "write-config";

            try
            {
                await File.WriteAllTextAsync(tempFile, config, cancellationToken);

                var psi = new ProcessStartInfo
                {
                    FileName = binaryPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                foreach (var argument in commandArguments)
                    psi.ArgumentList.Add(argument);
                psi.ArgumentList.Add(tempFile);

                stage = "start-process";
                process = Process.Start(psi);
                if (process is null)
                {
                    RecordHealthFailure(runtime, stage, "process-start-returned-null", protocol);
                    return (false, -1);
                }

                outputTask = process.StandardOutput.ReadToEndAsync();
                errorTask = process.StandardError.ReadToEndAsync();
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cancellation.CancelAfter(_proxyTimeout);

                stage = "wait-for-proxy";
                if (!await WaitForProxyAsync(process, socksPort, cancellation.Token))
                {
                    if (process.HasExited)
                    {
                        var errorOutput = await ReadProcessOutputAsync(errorTask);
                        var standardOutput = await ReadProcessOutputAsync(outputTask);
                        var category = ClassifyProxyProcessOutput(errorOutput + "\n" + standardOutput);
                        RecordHealthFailure(runtime, "startup", category, protocol, $"exit={process.ExitCode}");
                    }
                    else
                    {
                        RecordHealthFailure(runtime, stage, "startup-timeout", protocol);
                    }
                    return (false, -1);
                }

                var stopwatch = Stopwatch.StartNew();
                stage = "probe-through-socks";
                await ProbeThroughProxyAsync(socksPort, cancellation.Token, _proxyTimeout);
                stopwatch.Stop();
                return (true, stopwatch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                RecordHealthFailure(runtime, stage, "timeout", protocol);
                return (false, -1);
            }
            catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
            {
                RecordHealthFailure(runtime, stage, $"http-{(int)ex.StatusCode.Value}", protocol);
                return (false, -1);
            }
            catch (Exception)
            {
                RecordHealthFailure(runtime, stage, "exception", protocol);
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
                    Console.WriteLine($"[Health Warning] حذف فایل موقت {runtime} ناموفق بود: {deleteEx.GetType().Name}");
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

        private static string ClassifyProxyProcessOutput(string output)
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
            if (normalized.Contains("has been removed and migrated to flat", StringComparison.Ordinal))
                return "xray-legacy-outbound-config";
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

        private static async Task ProbeThroughProxyAsync(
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
                    throw new IOException("SOCKS5 proxy rejected no-auth negotiation.");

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
                    throw new IOException($"SOCKS5 connect failed with code {reply[1]}.");

                var addressLength = reply[3] switch
                {
                    1 => 4,
                    4 => 16,
                    3 => await ReadSocksDomainLengthAsync(stream, ct),
                    _ => throw new IOException("SOCKS5 proxy returned an invalid address type.")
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

        private static string? BuildSingBoxConfig(string link, string? protocol, int socksPort)
        {
            var normalizedProtocol = string.IsNullOrWhiteSpace(protocol)
                ? link.StartsWith("ssr://", StringComparison.OrdinalIgnoreCase) ? "ssr" : null
                : protocol.Trim().ToLowerInvariant();
            if (normalizedProtocol == "ssr")
                return BuildSingBoxShadowsocksRConfig(link, socksPort);

            if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
                string.IsNullOrWhiteSpace(uri.Host))
                return null;

            normalizedProtocol ??= uri.Scheme.ToLowerInvariant();
            var query = ParseQuery(uri.Query);
            var server = uri.Host;
            var port = uri.Port;
            if (port is < 1 or > 65535)
                return null;

            if (normalizedProtocol is "wireguard" or "warp")
                return BuildSingBoxWireGuardConfig(uri, query, socksPort);

            var tls = BuildSingBoxTlsSettings(uri, query);
            JsonObject outbound;
            if (normalizedProtocol is "hysteria2" or "hy2")
            {
                var password = Uri.UnescapeDataString(uri.UserInfo);
                if (string.IsNullOrWhiteSpace(password))
                    return null;

                outbound = new JsonObject
                {
                    ["type"] = "hysteria2",
                    ["tag"] = "proxy",
                    ["server"] = server,
                    ["password"] = password,
                    ["tls"] = tls
                };

                var serverPorts = GetQueryValue(query, "server_ports") ?? GetQueryValue(query, "mport");
                if (!string.IsNullOrWhiteSpace(serverPorts))
                {
                    var ports = new JsonArray();
                    foreach (var serverPort in serverPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        ports.Add(serverPort);
                    if (ports.Count == 0)
                        return null;
                    outbound["server_ports"] = ports;
                }
                else
                {
                    outbound["server_port"] = port;
                }

                var obfsType = GetQueryValue(query, "obfs");
                if (!string.IsNullOrWhiteSpace(obfsType))
                {
                    var obfsPassword = GetQueryValue(query, "obfs-password") ??
                                       GetQueryValue(query, "obfs_password");
                    if (string.IsNullOrWhiteSpace(obfsPassword))
                        return null;
                    outbound["obfs"] = new JsonObject
                    {
                        ["type"] = obfsType,
                        ["password"] = obfsPassword
                    };
                }

                AddPositiveInteger(query, "up_mbps", "upmbps", outbound);
                AddPositiveInteger(query, "down_mbps", "downmbps", outbound);
            }
            else if (normalizedProtocol == "hysteria")
            {
                var upMbps = ReadPositiveInteger(query, "up_mbps", "upmbps");
                var downMbps = ReadPositiveInteger(query, "down_mbps", "downmbps");
                if ((!string.IsNullOrWhiteSpace(GetQueryValue(query, "up_mbps") ?? GetQueryValue(query, "upmbps")) && upMbps is null) ||
                    (!string.IsNullOrWhiteSpace(GetQueryValue(query, "down_mbps") ?? GetQueryValue(query, "downmbps")) && downMbps is null))
                    return null;

                outbound = new JsonObject
                {
                    ["type"] = "hysteria",
                    ["tag"] = "proxy",
                    ["server"] = server,
                    ["server_port"] = port,
                    ["up_mbps"] = upMbps ?? 100,
                    ["down_mbps"] = downMbps ?? 100,
                    ["tls"] = tls
                };

                var auth = GetQueryValue(query, "auth_str") ??
                           GetQueryValue(query, "auth") ??
                           Uri.UnescapeDataString(uri.UserInfo);
                if (!string.IsNullOrWhiteSpace(auth))
                    outbound["auth_str"] = auth;

                var obfs = GetQueryValue(query, "obfs");
                if (!string.IsNullOrWhiteSpace(obfs))
                    outbound["obfs"] = obfs;

                var serverPorts = GetQueryValue(query, "server_ports") ?? GetQueryValue(query, "mport");
                if (!string.IsNullOrWhiteSpace(serverPorts))
                {
                    var ports = new JsonArray();
                    foreach (var serverPort in serverPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        ports.Add(serverPort);
                    if (ports.Count == 0)
                        return null;
                    outbound.Remove("server_port");
                    outbound["server_ports"] = ports;
                }
            }
            else if (normalizedProtocol == "tuic")
            {
                var userInfo = Uri.UnescapeDataString(uri.UserInfo);
                var separator = userInfo.IndexOf(':');
                var uuid = separator < 0 ? userInfo : userInfo[..separator];
                var password = separator < 0 ? "" : userInfo[(separator + 1)..];
                if (!Guid.TryParse(uuid, out var parsedUuid))
                    return null;

                var congestionControl = (GetQueryValue(query, "congestion_control") ?? "cubic").ToLowerInvariant();
                if (congestionControl is not ("cubic" or "new_reno" or "bbr"))
                    return null;
                var udpRelayMode = (GetQueryValue(query, "udp_relay_mode") ?? "native").ToLowerInvariant();
                if (udpRelayMode is not ("native" or "quic"))
                    return null;

                outbound = new JsonObject
                {
                    ["type"] = "tuic",
                    ["tag"] = "proxy",
                    ["server"] = server,
                    ["server_port"] = port,
                    ["uuid"] = parsedUuid.ToString(),
                    ["password"] = password,
                    ["congestion_control"] = congestionControl,
                    ["udp_relay_mode"] = udpRelayMode,
                    ["tls"] = tls
                };

                var heartbeat = GetQueryValue(query, "heartbeat");
                if (!string.IsNullOrWhiteSpace(heartbeat))
                    outbound["heartbeat"] = heartbeat;
                if (IsTrue(GetQueryValue(query, "zero_rtt_handshake")))
                    outbound["zero_rtt_handshake"] = true;
            }
            else if (normalizedProtocol == "anytls")
            {
                var password = Uri.UnescapeDataString(uri.UserInfo);
                if (string.IsNullOrWhiteSpace(password))
                    return null;

                outbound = new JsonObject
                {
                    ["type"] = "anytls",
                    ["tag"] = "proxy",
                    ["server"] = server,
                    ["server_port"] = port,
                    ["password"] = password,
                    ["tls"] = tls
                };
            }
            else if (normalizedProtocol is "socks" or "socks4" or "socks4a" or "socks5")
            {
                var credentials = Uri.UnescapeDataString(uri.UserInfo).Split(':', 2);
                var version = normalizedProtocol switch
                {
                    "socks4" => "4",
                    "socks4a" => "4a",
                    _ => "5"
                };
                outbound = new JsonObject
                {
                    ["type"] = "socks",
                    ["tag"] = "proxy",
                    ["server"] = server,
                    ["server_port"] = port,
                    ["version"] = version
                };
                if (credentials.Length > 0 && !string.IsNullOrWhiteSpace(credentials[0]))
                    outbound["username"] = credentials[0];
                if (credentials.Length > 1 && !string.IsNullOrWhiteSpace(credentials[1]))
                    outbound["password"] = credentials[1];
            }
            else if (normalizedProtocol == "naive+https")
            {
                var credentials = Uri.UnescapeDataString(uri.UserInfo).Split(':', 2);
                if (credentials.Length != 2 ||
                    string.IsNullOrWhiteSpace(credentials[0]) ||
                    string.IsNullOrWhiteSpace(credentials[1]))
                    return null;

                var serverName = GetQueryValue(query, "sni") ??
                                 GetQueryValue(query, "server_name") ??
                                 uri.Host;
                outbound = new JsonObject
                {
                    ["type"] = "naive",
                    ["tag"] = "proxy",
                    ["server"] = server,
                    ["server_port"] = port,
                    ["username"] = credentials[0],
                    ["password"] = credentials[1],
                    ["tls"] = new JsonObject
                    {
                        ["enabled"] = true,
                        ["server_name"] = serverName
                    }
                };
            }
            else
            {
                return null;
            }

            return BuildSingBoxProxyConfig(outbound, socksPort);
        }

        private static string? BuildSingBoxShadowsocksRConfig(string link, int socksPort)
        {
            if (!ShadowsocksRLinkParser.TryParse(link, out var shadowsocksR) || shadowsocksR is null)
                return null;

            var outbound = new JsonObject
            {
                ["type"] = "shadowsocks",
                ["tag"] = "proxy",
                ["server"] = shadowsocksR.Address,
                ["server_port"] = shadowsocksR.Port,
                ["method"] = shadowsocksR.Method,
                ["password"] = shadowsocksR.Password
            };
            return BuildSingBoxProxyConfig(outbound, socksPort);
        }

        private static string BuildSingBoxProxyConfig(JsonObject outbound, int socksPort)
        {
            var inbounds = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "socks",
                    ["tag"] = "socks-in",
                    ["listen"] = IPAddress.Loopback.ToString(),
                    ["listen_port"] = socksPort
                }
            };
            var config = new JsonObject
            {
                ["log"] = new JsonObject { ["level"] = "error" },
                ["inbounds"] = inbounds,
                ["outbounds"] = new JsonArray
                {
                    outbound,
                    new JsonObject { ["type"] = "direct", ["tag"] = "direct" }
                }
            };

            return config.ToJsonString(JsonOptions);
        }

        private static JsonObject BuildSingBoxTlsSettings(
            Uri uri,
            IReadOnlyDictionary<string, string> query)
        {
            var serverName = GetQueryValue(query, "sni") ??
                             GetQueryValue(query, "server_name") ??
                             GetQueryValue(query, "peer") ??
                             uri.Host;
            var insecure = IsTrue(
                GetQueryValue(query, "insecure") ??
                GetQueryValue(query, "allow_insecure") ??
                GetQueryValue(query, "allowInsecure"));
            var tls = new JsonObject
            {
                ["enabled"] = true,
                ["server_name"] = serverName,
                ["insecure"] = insecure
            };

            var alpnValue = GetQueryValue(query, "alpn");
            if (!string.IsNullOrWhiteSpace(alpnValue))
            {
                var alpn = new JsonArray();
                foreach (var protocol in alpnValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    alpn.Add(protocol);
                if (alpn.Count > 0)
                    tls["alpn"] = alpn;
            }

            return tls;
        }

        private static string? BuildSingBoxWireGuardConfig(
            Uri uri,
            IReadOnlyDictionary<string, string> query,
            int socksPort)
        {
            var privateKey = GetQueryValue(query, "private_key") ??
                             GetQueryValue(query, "privatekey") ??
                             Uri.UnescapeDataString(uri.UserInfo);
            var publicKey = GetQueryValue(query, "public_key") ??
                            GetQueryValue(query, "publickey") ??
                            GetQueryValue(query, "peer_public_key");
            var addressesValue = GetQueryValue(query, "local_address") ??
                                 GetQueryValue(query, "address");
            if (string.IsNullOrWhiteSpace(privateKey) ||
                string.IsNullOrWhiteSpace(publicKey) ||
                string.IsNullOrWhiteSpace(addressesValue))
                return null;

            var addresses = new JsonArray();
            foreach (var address in addressesValue.Split(
                         ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!System.Net.IPAddress.TryParse(address.Split('/')[0], out var ipAddress))
                    return null;
                addresses.Add(address.Contains('/', StringComparison.Ordinal)
                    ? address
                    : $"{address}/{(ipAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}");
            }
            if (addresses.Count == 0)
                return null;

            var allowedIpsValue = GetQueryValue(query, "allowed_ips") ?? "0.0.0.0/0,::/0";
            var allowedIps = new JsonArray();
            foreach (var allowedIp in allowedIpsValue.Split(
                         ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                allowedIps.Add(allowedIp);
            if (allowedIps.Count == 0)
                return null;

            var peer = new JsonObject
            {
                ["address"] = uri.Host,
                ["port"] = uri.Port,
                ["public_key"] = publicKey,
                ["allowed_ips"] = allowedIps
            };

            var preSharedKey = GetQueryValue(query, "pre_shared_key") ??
                               GetQueryValue(query, "presharedkey");
            if (!string.IsNullOrWhiteSpace(preSharedKey))
                peer["pre_shared_key"] = preSharedKey;

            var reservedValue = GetQueryValue(query, "reserved");
            if (!string.IsNullOrWhiteSpace(reservedValue))
            {
                var reserved = new JsonArray();
                foreach (var value in reservedValue.Split(',', StringSplitOptions.TrimEntries))
                {
                    if (!byte.TryParse(value, System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                        return null;
                    reserved.Add(parsed);
                }
                if (reserved.Count != 3)
                    return null;
                peer["reserved"] = reserved;
            }

            var endpoint = new JsonObject
            {
                ["type"] = "wireguard",
                ["tag"] = "proxy",
                ["address"] = addresses,
                ["private_key"] = privateKey,
                ["peers"] = new JsonArray(peer)
            };
            var config = new JsonObject
            {
                ["log"] = new JsonObject { ["level"] = "error" },
                ["inbounds"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "socks",
                        ["tag"] = "socks-in",
                        ["listen"] = IPAddress.Loopback.ToString(),
                        ["listen_port"] = socksPort
                    }
                },
                ["outbounds"] = new JsonArray
                {
                    new JsonObject { ["type"] = "direct", ["tag"] = "direct" }
                },
                ["endpoints"] = new JsonArray { endpoint },
                ["route"] = new JsonObject
                {
                    ["rules"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["action"] = "route",
                            ["outbound"] = "proxy"
                        }
                    },
                    ["final"] = "direct"
                }
            };

            return config.ToJsonString(JsonOptions);
        }

        private static void AddPositiveInteger(
            IReadOnlyDictionary<string, string> query,
            string propertyName,
            string queryName,
            JsonObject target)
        {
            if (int.TryParse(
                    GetQueryValue(query, queryName),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var value) &&
                value > 0)
                target[propertyName] = value;
        }

        private static int? ReadPositiveInteger(
            IReadOnlyDictionary<string, string> query,
            string propertyName,
            string queryName)
        {
            var value = GetQueryValue(query, propertyName) ?? GetQueryValue(query, queryName);
            return int.TryParse(
                    value,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed) && parsed > 0
                ? parsed
                : null;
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
                "nm-vless" => BuildVlessXrayConfig(link, address, port, socksPort),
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
                            address,
                            port,
                            id,
                            security = cipher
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
                            address,
                            port,
                            id = Uri.UnescapeDataString(uri.UserInfo),
                            encryption = GetQueryValue(query, "encryption") ?? "none",
                            flow = GetQueryValue(query, "flow") ?? ""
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
                            address,
                            port,
                            password = Uri.UnescapeDataString(uri.UserInfo),
                            email = "xray-test@example.com"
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
                            address = shadowsocks.Address,
                            port = shadowsocks.Port,
                            method = shadowsocks.Method,
                            password = shadowsocks.Password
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

        private static string? GetQueryValue(IReadOnlyDictionary<string, string> query, string key) =>
            query.TryGetValue(key, out var value) ? value : null;

        private static bool IsTrue(string? value) =>
            value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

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

        private static string ResolveSingBoxPath()
        {
            var candidates = new List<string>
            {
                Environment.GetEnvironmentVariable("SING_BOX_BINARY_PATH") ?? "",
                Environment.GetEnvironmentVariable("SING_BOX_PATH") ?? "",
                "/usr/local/bin/sing-box",
                "/usr/bin/sing-box",
                "sing-box",
                "sing-box.exe"
            };

            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;

                if (candidate is "sing-box" or "sing-box.exe")
                    return candidate;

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