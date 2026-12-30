using System.Text.Json;
using WeaveNode.Models;

namespace WeaveNode.Services;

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
            temporaryPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            8192,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, queue, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporaryPath, FilePath, overwrite: true);
    }

    public async Task<PipelineQueue> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(FilePath) && File.Exists(FilePath + ".tmp"))
        {
            var recovered = await ReadQueueAsync(FilePath + ".tmp", cancellationToken);
            File.Move(FilePath + ".tmp", FilePath, overwrite: true);
            Console.WriteLine(
                $"[Checkpoint Recovery] Recovered interrupted queue '{Path.GetFileName(FilePath)}'.");
            return recovered;
        }

        return await ReadQueueAsync(FilePath, cancellationToken);
    }

    private static async Task<PipelineQueue> ReadQueueAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var queue = await JsonSerializer.DeserializeAsync<PipelineQueue>(
            stream, JsonOptions, cancellationToken);
        if (queue is null || queue.Version != 1)
            throw new InvalidDataException("Pipeline queue is invalid or uses an unsupported version.");
        return queue;
    }
}
