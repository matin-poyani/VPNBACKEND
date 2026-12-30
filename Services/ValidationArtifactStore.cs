using System.Text.Json;
using WeaveNode.Models;

namespace WeaveNode.Services;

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
            temporaryPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            8192,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, artifact, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporaryPath, filePath, overwrite: true);
    }

    public async Task<ValidationArtifact> LoadAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var temporaryPath = filePath + ".tmp";
        if (!File.Exists(filePath) && File.Exists(temporaryPath))
        {
            var recovered = await ReadArtifactAsync(temporaryPath, cancellationToken);
            File.Move(temporaryPath, filePath, overwrite: true);
            Console.WriteLine(
                $"[Checkpoint Recovery] Recovered interrupted worker artifact '{Path.GetFileName(filePath)}'.");
            return recovered;
        }

        await using var stream = File.OpenRead(filePath);
        var artifact = await JsonSerializer.DeserializeAsync<ValidationArtifact>(
            stream, JsonOptions, cancellationToken);
        if (artifact is null || artifact.Version is not (1 or 2))
            throw new InvalidDataException($"Validation artifact '{filePath}' is invalid or uses an unsupported version.");
        return artifact;
    }

    private static async Task<ValidationArtifact> ReadArtifactAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var artifact = await JsonSerializer.DeserializeAsync<ValidationArtifact>(
            stream, JsonOptions, cancellationToken);
        if (artifact is null || artifact.Version is not (1 or 2))
            throw new InvalidDataException($"Validation artifact '{filePath}' is invalid or uses an unsupported version.");
        return artifact;
    }
}
