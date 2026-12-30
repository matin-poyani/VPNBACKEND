using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace WeaveNode.Services;

public sealed record ConfigurationSourceDiscoveryResult(
    IReadOnlyList<string> SourceUrls,
    IReadOnlyList<string> Warnings);

public sealed class ConfigurationSourceDiscovery(HttpClient httpClient)
{
    private const int MaxRepositories = 15;
    private const int MaxSources = 100;
    private const int MaxTreeResponseBytes = 8 * 1024 * 1024;
    private const int MaxSourceFileBytes = 2 * 1024 * 1024;
    private static readonly string[] RepositoryQueries =
    [
        "vless config",
        "vmess config",
        "trojan proxy config",
        "shadowsocks config",
        "hysteria2 config",
        "tuic proxy config",
        "anytls config",
        "hysteria proxy",
        "socks proxy config",
        "wireguard vpn config",
        "shadowsocksr config",
        "nm-vless config"
    ];
    private static readonly string[] CodeQueries =
    [
        "vless://",
        "vmess://",
        "trojan://",
        "ss://",
        "hysteria2://",
        "hy2://",
        "tuic://",
        "anytls://",
        "hysteria://",
        "socks://",
        "socks4://",
        "socks4a://",
        "socks5://",
        "naive+https://",
        "ssr://",
        "nm-vless://",
        "wireguard://",
        "warp://"
    ];
    private static readonly string[] SupportedExtensions =
    [
        ".txt", ".yaml", ".yml", ".json", ".conf", ".sub", ".md", ".list"
    ];
    private static readonly string[] RelevantPathTerms =
    [
        "config", "subscription", "proxy", "vpn", "vless", "vmess", "trojan",
        "shadowsocks", "shadowsocksr", "hysteria", "tuic", "anytls", "socks",
        "wireguard", "naive", "sub", "all"
    ];

    public async Task<ConfigurationSourceDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var repositories = new Dictionary<string, RepositoryReference>(StringComparer.OrdinalIgnoreCase);
        var codeMatches = new HashSet<CodeMatch>();

        foreach (var query in RepositoryQueries)
        {
            var uri = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(query)}&sort=updated&order=desc&per_page=10";
            using var document = await GetJsonAsync(uri, warnings, cancellationToken);
            if (document is null ||
                !document.RootElement.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in items.EnumerateArray().Take(2))
            {
                if (!TryReadRepository(item, out var repository))
                    continue;
                AddRepository(repositories, repository);
            }
        }

        var searchToken = Environment.GetEnvironmentVariable("GH_SEARCH_TOKEN");
        if (string.IsNullOrWhiteSpace(searchToken))
        {
            warnings.Add("GH_SEARCH_TOKEN is not set; GitHub code search was skipped.");
        }
        else
        {
            foreach (var query in CodeQueries)
            {
                var encodedQuery = Uri.EscapeDataString($"\"{query}\"");
                var uri = $"https://api.github.com/search/code?q={encodedQuery}&per_page=10";
                using var document = await GetJsonAsync(uri, warnings, cancellationToken);
                if (document is null ||
                    !document.RootElement.TryGetProperty("items", out var items) ||
                    items.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("repository", out var repositoryElement) ||
                        !TryReadRepository(repositoryElement, out var repository) ||
                        !item.TryGetProperty("path", out var pathElement) ||
                        pathElement.ValueKind != JsonValueKind.String)
                        continue;

                    AddRepository(repositories, repository);
                    var path = pathElement.GetString();
                    if (!string.IsNullOrWhiteSpace(path) && HasSupportedExtension(path))
                        codeMatches.Add(new CodeMatch(repository.FullName, path));
                }
            }
        }

        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repository in repositories.Values.OrderBy(
                     value => value.FullName, StringComparer.OrdinalIgnoreCase))
        {
            if (sources.Count >= MaxSources)
                break;

            var treeUri = $"https://api.github.com/repos/{repository.FullName}/git/trees/{Uri.EscapeDataString(repository.DefaultBranch)}?recursive=1";
            using var document = await GetJsonAsync(treeUri, warnings, cancellationToken);
            if (document is null)
                continue;

            if (document.RootElement.TryGetProperty("truncated", out var truncated) &&
                truncated.ValueKind == JsonValueKind.True)
                warnings.Add($"GitHub tree for {repository.FullName} was truncated.");

            if (!document.RootElement.TryGetProperty("tree", out var tree) ||
                tree.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var entry in tree.EnumerateArray())
            {
                if (sources.Count >= MaxSources)
                    break;
                if (!entry.TryGetProperty("type", out var type) ||
                    type.GetString() != "blob" ||
                    !entry.TryGetProperty("path", out var pathElement) ||
                    pathElement.ValueKind != JsonValueKind.String)
                    continue;

                var path = pathElement.GetString();
                if (string.IsNullOrWhiteSpace(path) ||
                    !entry.TryGetProperty("size", out var size) ||
                    !size.TryGetInt32(out var fileSize) ||
                    fileSize <= 0 ||
                    fileSize > MaxSourceFileBytes)
                    continue;

                if (!IsCandidatePath(path) &&
                    !codeMatches.Contains(new CodeMatch(repository.FullName, path)))
                    continue;

                sources.Add(BuildRawUrl(repository, path));
            }
        }

        return new ConfigurationSourceDiscoveryResult(
            sources.OrderBy(url => url, StringComparer.OrdinalIgnoreCase).ToList(),
            warnings);
    }

    private async Task<JsonDocument?> GetJsonAsync(
        string uri,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.UserAgent.ParseAdd("WeaveNodeSubscriptionUpdater/1.0");
            var token = Environment.GetEnvironmentVariable("GH_SEARCH_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                warnings.Add($"GitHub API returned HTTP {(int)response.StatusCode} for {GetEndpoint(uri)}.");
                return null;
            }

            if (response.Content.Headers.ContentLength > MaxTreeResponseBytes)
            {
                warnings.Add($"GitHub API response exceeded the {MaxTreeResponseBytes}-byte limit for {GetEndpoint(uri)}.");
                return null;
            }

            await using var content = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var read = await content.ReadAsync(chunk, timeout.Token);
                if (read == 0)
                    break;
                if (buffer.Length + read > MaxTreeResponseBytes)
                {
                    warnings.Add($"GitHub API response exceeded the {MaxTreeResponseBytes}-byte limit for {GetEndpoint(uri)}.");
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }

            return JsonDocument.Parse(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            warnings.Add($"GitHub API request timed out for {GetEndpoint(uri)}.");
            return null;
        }
        catch (HttpRequestException ex)
        {
            warnings.Add($"GitHub API request failed for {GetEndpoint(uri)} ({ex.GetType().Name}).");
            return null;
        }
        catch (IOException ex)
        {
            warnings.Add($"GitHub API response could not be read for {GetEndpoint(uri)} ({ex.GetType().Name}).");
            return null;
        }
        catch (JsonException)
        {
            warnings.Add($"GitHub API returned invalid JSON for {GetEndpoint(uri)}.");
            return null;
        }
    }

    private static bool TryReadRepository(JsonElement element, out RepositoryReference repository)
    {
        repository = default!;
        if (!element.TryGetProperty("full_name", out var fullName) ||
            fullName.ValueKind != JsonValueKind.String ||
            !element.TryGetProperty("default_branch", out var defaultBranch) ||
            defaultBranch.ValueKind != JsonValueKind.String)
            return false;

        var name = fullName.GetString();
        var branch = defaultBranch.GetString();
        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(branch) ||
            name.Split('/').Length != 2)
            return false;

        repository = new RepositoryReference(name, branch);
        return true;
    }

    private static void AddRepository(
        Dictionary<string, RepositoryReference> repositories,
        RepositoryReference repository)
    {
        if (repositories.Count < MaxRepositories || repositories.ContainsKey(repository.FullName))
            repositories.TryAdd(repository.FullName, repository);
    }

    private static bool IsCandidatePath(string path) =>
        HasSupportedExtension(path) &&
        RelevantPathTerms.Any(term => path.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static bool HasSupportedExtension(string path) =>
        SupportedExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    private static string BuildRawUrl(RepositoryReference repository, string path)
    {
        var escapedPath = string.Join(
            '/',
            path.Split('/').Select(Uri.EscapeDataString));
        return $"https://raw.githubusercontent.com/{repository.FullName}/{Uri.EscapeDataString(repository.DefaultBranch)}/{escapedPath}";
    }

    private static string GetEndpoint(string uri)
    {
        var parsed = new Uri(uri);
        return parsed.AbsolutePath;
    }

    private sealed record RepositoryReference(string FullName, string DefaultBranch);
    private sealed record CodeMatch(string RepositoryFullName, string Path);
}
