using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

public sealed class ValidationArtifactStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public async Task SaveAsync(
        string filePath,
        ValidationArtifact artifact,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var temporaryPath = filePath + ".tmp";
        await using (var stream = new FileStream(
            temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, artifact, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        File.Move(temporaryPath, filePath, overwrite: true);
    }

    public async Task<ValidationArtifact> LoadAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(filePath);
        var artifact = await JsonSerializer.DeserializeAsync<ValidationArtifact>(
            stream, JsonOptions, cancellationToken);
        if (artifact is null || artifact.Version != 1)
            throw new InvalidDataException($"Validation artifact '{filePath}' is invalid or uses an unsupported version.");
        return artifact;
    }
}
