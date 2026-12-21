using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

/// <summary>Publishes aggregate telemetry to one GitHub issue using a server-side token.</summary>
public sealed class GitHubTelemetryPublisher
{
    private const string IssueTitle = "MATIN VPN anonymous telemetry";
    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };
    private static readonly SemaphoreSlim PublishGate = new(1, 1);

    /// <summary>Creates or updates the dashboard issue; raw events and network addresses are excluded.</summary>
    public async Task<bool> PublishAsync(TelemetrySnapshot snapshot, CancellationToken cancellationToken)
    {
        var token = Environment.GetEnvironmentVariable("MATIN_GITHUB_TOKEN");
        var repository = Environment.GetEnvironmentVariable("MATIN_GITHUB_REPOSITORY")
                         ?? "matin-poyani/MATIN-VPN";
        if (string.IsNullOrWhiteSpace(token) ||
            !token.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') ||
            !IsValidRepository(repository))
            return false;

        await PublishGate.WaitAsync(cancellationToken);
        try
        {
            var issueNumber = await FindIssueAsync(repository, token, cancellationToken);
            var method = issueNumber.HasValue ? HttpMethod.Patch : HttpMethod.Post;
            var endpoint = issueNumber.HasValue
                ? $"https://api.github.com/repos/{repository}/issues/{issueNumber.Value}"
                : $"https://api.github.com/repos/{repository}/issues";
            var body = new
            {
                title = IssueTitle,
                body = FormatSnapshot(snapshot)
            };
            using var request = CreateRequest(method, endpoint, token, body);
            using var response = await HttpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"GitHub telemetry publish failed status={(int)response.StatusCode}");
                return false;
            }

            return true;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;
            Console.Error.WriteLine($"GitHub telemetry publish failed cause={error.GetType().Name}");
            return false;
        }
        finally
        {
            PublishGate.Release();
        }
    }

    private static async Task<int?> FindIssueAsync(
        string repository,
        string token,
        CancellationToken cancellationToken)
    {
        var endpoint = $"https://api.github.com/repos/{repository}/issues?state=open&per_page=100";
        using var request = CreateRequest(HttpMethod.Get, endpoint, token);
        using var response = await HttpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub issue lookup failed ({(int)response.StatusCode}).");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        foreach (var issue in document.RootElement.EnumerateArray())
        {
            if (issue.TryGetProperty("pull_request", out _) ||
                !issue.TryGetProperty("title", out var title) ||
                title.GetString() != IssueTitle ||
                !issue.TryGetProperty("number", out var number))
                continue;

            return number.GetInt32();
        }

        return null;
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string endpoint,
        string token,
        object? body = null)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("MATIN-VPN-Telemetry");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    private static string FormatSnapshot(TelemetrySnapshot snapshot)
    {
        var content = new StringBuilder()
            .AppendLine("Aggregate-only app telemetry. No device IDs, VPN configs, IP addresses, or raw logs are included.")
            .AppendLine()
            .AppendLine($"- Installation events: **{snapshot.InstallCount}**")
            .AppendLine($"- Error events: **{snapshot.ErrorCount}**")
            .AppendLine($"- Last event: **{snapshot.UpdatedAtUtc?.ToString("u") ?? "none"}**")
            .AppendLine()
            .AppendLine("## Installation events by app version")
            .AppendLine();
        foreach (var item in snapshot.InstallCountsByVersion.OrderBy(item => item.Key, StringComparer.Ordinal))
            content.AppendLine($"- `{item.Key}`: {item.Value}");

        content.AppendLine().AppendLine("## Error events by app version, Android API, and error type").AppendLine();
        foreach (var item in snapshot.ErrorCountsByType.OrderBy(item => item.Key, StringComparer.Ordinal))
            content.AppendLine($"- `{item.Key}`: {item.Value}");

        return content.ToString();
    }

    private static bool IsValidRepository(string repository) =>
        repository.Length <= 200 &&
        repository.Count(character => character == '/') == 1 &&
        repository.Split('/').All(part =>
            part.Length is > 0 and <= 100 &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'));
}
