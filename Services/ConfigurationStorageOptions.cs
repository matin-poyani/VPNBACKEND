using Microsoft.Extensions.Configuration;

namespace WeaveNode.Services;

public sealed class ConfigurationStorageOptions
{
    public const int DefaultMaximumConfigurationsPerProtocol = 1000;

    public string MasterFile { get; init; } = "subscriptions/all-configs.txt";
    public string ProtocolDirectory { get; init; } = "subscriptions/protocols";
    public string MetadataDirectory { get; init; } = "subscriptions/metadata";
    public bool OnlyStoreHealthyConfigurations { get; init; } = true;
    public bool RemoveDuplicates { get; init; } = true;
    public Dictionary<string, int> MaximumConfigurationsPerProtocol { get; init; } =
        VpnProtocolCatalog.ProtocolKeys.ToDictionary(
            protocol => protocol,
            _ => DefaultMaximumConfigurationsPerProtocol,
            StringComparer.Ordinal);

    public static ConfigurationStorageOptions Load()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
        var section = configuration.GetSection("storage");
        var limits = VpnProtocolCatalog.ProtocolKeys.ToDictionary(
            protocol => protocol,
            _ => DefaultMaximumConfigurationsPerProtocol,
            StringComparer.Ordinal);

        foreach (var entry in section.GetSection("maximumConfigurationsPerProtocol").GetChildren())
        {
            var protocol = entry.Key.Trim().ToLowerInvariant();
            if (!limits.ContainsKey(protocol))
                throw new InvalidOperationException(
                    $"Unknown storage protocol limit '{entry.Key}'.");
            if (!int.TryParse(entry.Value, out var maximum) || maximum is < 0 or > 1_000_000)
                throw new InvalidOperationException(
                    $"Storage limit for '{entry.Key}' must be between 0 and 1000000.");
            limits[protocol] = maximum;
        }

        var removeDuplicates = section.GetValue<bool?>("removeDuplicates") ?? true;
        if (!removeDuplicates)
            throw new InvalidOperationException(
                "Storage deduplication is mandatory and cannot be disabled.");

        return new ConfigurationStorageOptions
        {
            MasterFile = section["masterFile"] ?? "subscriptions/all-configs.txt",
            ProtocolDirectory = section["protocolDirectory"] ?? "subscriptions/protocols",
            MetadataDirectory = section["metadataDirectory"] ?? "subscriptions/metadata",
            OnlyStoreHealthyConfigurations =
                section.GetValue<bool?>("onlyStoreHealthyConfigurations") ?? true,
            RemoveDuplicates = true,
            MaximumConfigurationsPerProtocol = limits
        };
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(MasterFile) ||
            string.IsNullOrWhiteSpace(ProtocolDirectory) ||
            string.IsNullOrWhiteSpace(MetadataDirectory))
            throw new InvalidOperationException("Storage output and metadata paths are required.");
        if (!RemoveDuplicates)
            throw new InvalidOperationException(
                "Storage deduplication is mandatory and cannot be disabled.");

        foreach (var protocol in VpnProtocolCatalog.ProtocolKeys)
        {
            if (!MaximumConfigurationsPerProtocol.TryGetValue(protocol, out var maximum) ||
                maximum is < 0 or > 1_000_000)
                throw new InvalidOperationException(
                    $"A valid storage limit is required for protocol '{protocol}'.");
        }
    }
}
