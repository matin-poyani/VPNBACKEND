using System.Text.Json.Serialization;

namespace WeaveNode.Models;

public sealed record AndroidCatalogManifest(
    int SchemaVersion,
    string CatalogVersion,
    DateTimeOffset GeneratedAt,
    int TotalConfigurations,
    IReadOnlyList<string> SupportedProtocols,
    AndroidEngineRequirements EngineRequirements,
    AndroidCatalogFile FastStart,
    IReadOnlyList<AndroidCatalogChunk> Chunks,
    IReadOnlyDictionary<string, int> ProtocolCounts);

public sealed record AndroidEngineRequirements(
    IReadOnlyList<string> Xray,
    [property: JsonPropertyName("sing-box")] IReadOnlyList<string> SingBox);

public sealed record AndroidCatalogFile(
    string Path,
    int Count,
    string Sha256,
    IReadOnlyList<string> ConfigurationIds);

public sealed record AndroidCatalogChunk(
    string Id,
    string Path,
    int Count,
    string Sha256,
    IReadOnlyList<string> ConfigurationIds);
