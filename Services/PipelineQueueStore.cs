using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

public sealed class PipelineQueueStore
{
    public const string DefaultFilePath = "pipeline-queue.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public PipelineQueueStore(string filePath = DefaultFilePath)
    {
        FilePath = filePath;
    }

    public string FilePath { get; }

    public async Task SaveAsync(PipelineQueue queue, CancellationToken cancellationToken = default)
    {
        var temporaryPath = FilePath + ".tmp";
        var directory = Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        await using (var stream = new FileStream(
            temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, queue, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        File.Move(temporaryPath, FilePath, overwrite: true);
    }

    public async Task<PipelineQueue> LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(FilePath);
        var queue = await JsonSerializer.DeserializeAsync<PipelineQueue>(
            stream, JsonOptions, cancellationToken);
        if (queue is null || queue.Version != 1)
            throw new InvalidDataException("Pipeline queue is invalid or uses an unsupported version.");
        return queue;
    }
}
