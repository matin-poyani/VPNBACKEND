using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.RateLimiting;
using WeaveNode.Models;
using WeaveNode.Services;

namespace WeaveNode;

/// <summary>Hosts the backend's membership, server-report, and anonymous-telemetry endpoints.</summary>
public static partial class ProbeReportApi
{
    private static readonly HashSet<string> NetworkTypes =
        new(["wifi", "mobile", "other"], StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, MembershipChallenge> MembershipChallenges = new();
    private static readonly HttpClient TelegramHttpClient = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly TimeSpan MembershipChallengeLifetime = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> TelemetryKinds =
        new(["install", "error"], StringComparer.Ordinal);

    private sealed class MembershipChallenge
    {
        public DateTimeOffset ExpiresAt { get; init; }
        public int State;
    }

    [GeneratedRegex("^[a-f0-9]{64}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerIdPattern();

    [GeneratedRegex("^[a-f0-9]{32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReportIdPattern();

    [GeneratedRegex("^[A-Za-z0-9._+-]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex AppVersionPattern();

    [GeneratedRegex("^[A-Za-z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorTypePattern();

    /// <summary>Builds the API host, rate limits public endpoints, and starts listening.</summary>
    public static async Task RunAsync()
    {
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Services.AddSingleton<ProbeReportStore>();
        builder.Services.AddSingleton<TelemetryReportStore>();
        builder.Services.AddSingleton<GitHubTelemetryPublisher>();
        builder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy("report-upload", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
            options.AddPolicy("membership-challenge", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 6,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
            options.AddPolicy("membership-check", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 60,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
            options.AddPolicy("telemetry-upload", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 12,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
        });
        var app = builder.Build();
        app.UseRateLimiter();
        var publicApiBase = Environment.GetEnvironmentVariable("PUBLIC_API_BASE_URL")?.TrimEnd('/');
        var publicApiConfigured = Uri.TryCreate(publicApiBase, UriKind.Absolute, out var publicApiUri) &&
                                  publicApiUri.Scheme == Uri.UriSchemeHttps;
        var botUsername = "VpnFreeIranin_Bot";

        app.MapPost("/api/membership/challenges", (HttpContext context) =>
        {
            if (!publicApiConfigured || string.IsNullOrWhiteSpace(TelegramBotConfiguration.Token))
                return Results.Problem(
                    "Membership verification is not configured.",
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    extensions: new Dictionary<string, object?>
                    {
                        ["error"] = "membership_verification_not_configured"
                    });

            PruneExpiredMembershipChallenges();
            var challengeId = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            MembershipChallenges[challengeId] = new MembershipChallenge
            {
                ExpiresAt = DateTimeOffset.UtcNow.Add(MembershipChallengeLifetime)
            };
            var loginUrl = $"{publicApiBase}/api/membership/login?challengeId={challengeId}";
            return Results.Ok(new { challengeId, loginUrl });
        }).RequireRateLimiting("membership-challenge");

        app.MapGet("/api/membership/challenges/{challengeId}", (string challengeId) =>
        {
            if (!MembershipChallenges.TryGetValue(challengeId, out var challenge) ||
                challenge.ExpiresAt <= DateTimeOffset.UtcNow)
                return Results.NotFound(new { status = "expired" });

            return Results.Ok(new
            {
                status = Volatile.Read(ref challenge.State) switch
                {
                    1 => "member",
                    2 => "not_member",
                    _ => "pending"
                }
            });
        }).RequireRateLimiting("membership-check");

        app.MapGet("/api/membership/login", (string challengeId, HttpContext context) =>
        {
            if (!MembershipChallenges.TryGetValue(challengeId, out var challenge) ||
                challenge.ExpiresAt <= DateTimeOffset.UtcNow)
                return Results.NotFound("درخواست بررسی عضویت منقضی شده است. به برنامه برگردید و دوباره تلاش کنید.");
            if (!publicApiConfigured)
                return Results.Problem("Membership verification is not configured.", statusCode: 503);

            var callbackUrl = $"{publicApiBase}/api/membership/auth?challengeId={Uri.EscapeDataString(challengeId)}";
            var encodedBotName = HtmlEncoder.Default.Encode(botUsername);
            var encodedCallback = HtmlEncoder.Default.Encode(callbackUrl);
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'none'; script-src https://telegram.org 'unsafe-inline'; " +
                "frame-src https://oauth.telegram.org; style-src 'unsafe-inline'; " +
                "base-uri 'none'; frame-ancestors 'none'";
            var html = $"""
                <!doctype html><html lang="fa" dir="rtl"><meta charset="utf-8">
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>بررسی عضویت MATIN VPN</title>
                <body style="font-family:sans-serif;text-align:center;padding:32px">
                <h2>برای بررسی عضویت، با تلگرام وارد شوید</h2>
                <p>پس از تأیید عضویت، به برنامه برگردید.</p>
                <script async src="https://telegram.org/js/telegram-widget.js?22"
                  data-telegram-login="{encodedBotName}" data-size="large"
                  data-auth-url="{encodedCallback}" data-request-access="write"></script>
                <p><a href="https://t.me/vpn_free_iranin">عضویت در کانال</a></p>
                </body></html>
                """;
            return Results.Content(html, "text/html; charset=utf-8");
        }).RequireRateLimiting("membership-check");

        app.MapGet("/api/membership/auth", async (
            HttpRequest request,
            CancellationToken cancellationToken) =>
        {
            var challengeId = request.Query["challengeId"].ToString();
            if (!MembershipChallenges.TryGetValue(challengeId, out var challenge) ||
                challenge.ExpiresAt <= DateTimeOffset.UtcNow)
                return Results.NotFound("درخواست بررسی عضویت منقضی شده است.");

            if (!TryValidateTelegramLogin(request.Query, TelegramBotConfiguration.Token, out var userId))
            {
                Interlocked.Exchange(ref challenge.State, 2);
                return Results.BadRequest("ورود تلگرام معتبر نبود. به برنامه برگردید و دوباره تلاش کنید.");
            }

            var isMember = await IsChannelMemberAsync(userId, TelegramBotConfiguration.Token!, cancellationToken);
            Interlocked.Exchange(ref challenge.State, isMember ? 1 : 2);
            var message = isMember
                ? "عضویت شما تأیید شد. اکنون به برنامه MATIN VPN برگردید."
                : "عضویت در کانال تأیید نشد. ابتدا عضو شوید و سپس بررسی را دوباره از برنامه انجام دهید.";
            var safeMessage = HtmlEncoder.Default.Encode(message);
            return Results.Content(
                $"<!doctype html><html lang=\"fa\" dir=\"rtl\"><meta charset=\"utf-8\">" +
                $"<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
                $"<body style=\"font-family:sans-serif;text-align:center;padding:32px\"><h2>{safeMessage}</h2>" +
                "<a href=\"https://t.me/vpn_free_iranin\">رفتن به کانال</a></body></html>",
                "text/html; charset=utf-8");
        }).RequireRateLimiting("membership-check");

        app.MapPost("/api/reports", async (
            ProbeReportBatch batch,
            ProbeReportStore store,
            CancellationToken cancellationToken) =>
        {
            if (batch.Reports is null || batch.Reports.Count is < 1 or > 50)
                return Results.BadRequest(new { error = "batch_size_must_be_1_to_50" });

            if (batch.Reports.Any(report =>
                    report is null ||
                    string.IsNullOrWhiteSpace(report.ReportId) ||
                    !ReportIdPattern().IsMatch(report.ReportId) ||
                    string.IsNullOrWhiteSpace(report.ServerId) ||
                    !ServerIdPattern().IsMatch(report.ServerId) ||
                    string.IsNullOrWhiteSpace(report.NetworkType) ||
                    !NetworkTypes.Contains(report.NetworkType) ||
                    (report.Success && report.LatencyMs is not (>= 0 and <= 120_000)) ||
                    (!report.Success && report.LatencyMs is not null) ||
                    report.ObservedAtUnixMs <= 0 ||
                    report.ObservedAtUnixMs < DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds() ||
                    report.ObservedAtUnixMs > DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds()))
                return Results.BadRequest(new { error = "invalid_report" });

            await store.AddAsync(batch.Reports, cancellationToken);
            return Results.Accepted();
        })
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024))
            .RequireRateLimiting("report-upload");

        app.MapGet("/api/reports", async (
            string? network,
            ProbeReportStore store,
            CancellationToken cancellationToken) =>
        {
            if (network is null || !NetworkTypes.Contains(network))
                return Results.BadRequest(new { error = "network_must_be_wifi_mobile_or_other" });

            return Results.Ok(await store.GetRankingsAsync(network, cancellationToken));
        });

        // Store only aggregate counters; the GitHub issue never receives per-event identifiers.
        app.MapPost("/api/telemetry", async (
            TelemetryEventBatch batch,
            TelemetryReportStore store,
            GitHubTelemetryPublisher publisher,
            CancellationToken cancellationToken) =>
        {
            if (batch.Events is null || batch.Events.Count is < 1 or > 50)
                return Results.BadRequest(new { error = "batch_size_must_be_1_to_50" });

            var minimumTime = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds();
            var maximumTime = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
            if (batch.Events.Any(report =>
                    report is null ||
                    string.IsNullOrWhiteSpace(report.EventId) ||
                    !ReportIdPattern().IsMatch(report.EventId) ||
                    !TelemetryKinds.Contains(report.Kind) ||
                    string.IsNullOrWhiteSpace(report.AppVersion) ||
                    !AppVersionPattern().IsMatch(report.AppVersion) ||
                    report.AndroidApi is < 24 or > 100 ||
                    (report.Kind == "install" && report.ErrorType is not null) ||
                    (report.Kind == "error" &&
                     (string.IsNullOrWhiteSpace(report.ErrorType) ||
                      !ErrorTypePattern().IsMatch(report.ErrorType))) ||
                    report.ObservedAtUnixMs < minimumTime ||
                    report.ObservedAtUnixMs > maximumTime))
                return Results.BadRequest(new { error = "invalid_telemetry_event" });

            var snapshot = await store.AddAsync(batch.Events, cancellationToken);
            if (!await publisher.PublishAsync(snapshot, cancellationToken))
            {
                return Results.Problem(
                    "Telemetry could not be published to the configured GitHub repository.",
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    extensions: new Dictionary<string, object?>
                    {
                        ["error"] = "github_telemetry_unavailable"
                    });
            }

            return Results.Accepted();
        })
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024))
            .RequireRateLimiting("telemetry-upload");

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        await app.RunAsync();
    }

    private static bool TryValidateTelegramLogin(
        IQueryCollection query,
        string? botToken,
        out long userId)
    {
        userId = 0;
        if (string.IsNullOrWhiteSpace(botToken) ||
            !long.TryParse(query["id"], out userId) ||
            !long.TryParse(query["auth_date"], out var authDate) ||
            string.IsNullOrWhiteSpace(query["hash"]))
            return false;

        var nowUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (authDate > nowUnixSeconds + 60 || authDate < nowUnixSeconds - 300)
            return false;

        var dataCheckString = string.Join(
            "\n",
            query
                .Where(pair => pair.Key != "hash")
                .Select(pair => $"{pair.Key}={pair.Value}")
                .OrderBy(value => value, StringComparer.Ordinal));
        var secretKey = SHA256.HashData(Encoding.UTF8.GetBytes(botToken));
        var expectedHash = HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(dataCheckString));
        try
        {
            var suppliedHash = Convert.FromHexString(query["hash"].ToString());
            return suppliedHash.Length == expectedHash.Length &&
                   CryptographicOperations.FixedTimeEquals(suppliedHash, expectedHash);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static async Task<bool> IsChannelMemberAsync(
        long userId,
        string botToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = $"https://api.telegram.org/bot{botToken}" +
                      $"/getChatMember?chat_id=%40vpn_free_iranin&user_id={userId}";
            using var response = await TelegramHttpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode) return false;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var payload = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!payload.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean() ||
                !payload.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status))
                return false;

            var statusValue = status.GetString();
            if (statusValue is "creator" or "administrator" or "member") return true;
            return statusValue == "restricted" &&
                   result.TryGetProperty("is_member", out var isMember) &&
                   isMember.GetBoolean();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            Console.Error.WriteLine($"Telegram membership check failed: {error.GetType().Name}");
            return false;
        }
    }

    private static void PruneExpiredMembershipChallenges()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var challenge in MembershipChallenges)
        {
            if (challenge.Value.ExpiresAt <= now)
                MembershipChallenges.TryRemove(challenge.Key, out _);
        }
    }
}
