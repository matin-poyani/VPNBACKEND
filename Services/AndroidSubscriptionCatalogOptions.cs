using Microsoft.Extensions.Configuration;

namespace WeaveNode.Services;

public sealed class AndroidSubscriptionCatalogOptions
{
    public string OutputDirectory { get; init; } = "subscriptions/android";
    public int FastStartCount { get; init; } = 300;
    public int ChunkSize { get; init; } = 150;

    public static AndroidSubscriptionCatalogOptions Load()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
        var section = configuration.GetSection("androidCatalog");

        var options = new AndroidSubscriptionCatalogOptions
        {
            OutputDirectory = section["outputDirectory"] ?? "subscriptions/android",
            FastStartCount = ReadEnvironmentInt(
                "VPN_ANDROID_CATALOG_FAST_START_COUNT",
                section.GetValue<int?>("fastStartCount") ?? 300),
            ChunkSize = ReadEnvironmentInt(
                "VPN_ANDROID_CATALOG_CHUNK_SIZE",
                section.GetValue<int?>("chunkSize") ?? 150)
        };
        options.Validate();
        return options;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
            throw new InvalidOperationException("Android catalog output directory is required.");
        if (FastStartCount < 1)
            throw new InvalidOperationException(
                "Android catalog fast-start count must be greater than zero.");
        if (ChunkSize < 1)
            throw new InvalidOperationException(
                "Android catalog chunk size must be greater than zero.");
    }

    private static int ReadEnvironmentInt(string name, int fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!int.TryParse(value, out var parsed))
            throw new InvalidOperationException($"{name} must be an integer.");
        return parsed;
    }
}
