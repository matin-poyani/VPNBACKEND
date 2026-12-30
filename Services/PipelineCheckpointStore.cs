using System.Text.Json;
using System.IO.Compression;
using WeaveNode.Models;

namespace WeaveNode.Services;

public sealed class PipelineCheckpointStore
{
    public const string DefaultFilePath = "pipeline-checkpoint.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public PipelineCheckpointStore(string filePath = DefaultFilePath)
    {
        FilePath = filePath;
    }

    public string FilePath { get; }

    public async Task<PipelineCheckpoint?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(FilePath))
        {
            await using var stream = File.OpenRead(FilePath);
            return await DeserializeAsync(stream, cancellationToken);
        }

        var temporaryPath = FilePath + ".tmp";
        if (File.Exists(temporaryPath))
        {
            await using var temporaryStream = File.OpenRead(temporaryPath);
            var recovered = await DeserializeAsync(temporaryStream, cancellationToken);
            File.Move(temporaryPath, FilePath, overwrite: true);
            Console.WriteLine(
                $"[Checkpoint Recovery] Recovered interrupted pipeline checkpoint '{Path.GetFileName(FilePath)}'.");
            return recovered;
        }

        var compressedPath = FilePath + ".gz";
        if (File.Exists(compressedPath))
        {
            await using var fileStream = File.OpenRead(compressedPath);
            await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
            return await DeserializeAsync(gzipStream, cancellationToken);
        }

        var fullPath = Path.GetFullPath(FilePath);
        var directory = Path.GetDirectoryName(fullPath)!;
        var chunks = Directory.GetFiles(
                directory,
                Path.GetFileName(FilePath) + ".gz.part-*")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        if (chunks.Length == 0)
            return null;

        var joinedPath = Path.Combine(directory, $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp.gz");
        try
        {
            await using (var joinedStream = new FileStream(
                joinedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                foreach (var chunk in chunks)
                {
                    await using var chunkStream = File.OpenRead(chunk);
                    await chunkStream.CopyToAsync(joinedStream, cancellationToken);
                }
            }

            await using var compressedStream = File.OpenRead(joinedPath);
            await using var decompressionStream = new GZipStream(
                compressedStream, CompressionMode.Decompress);
            return await DeserializeAsync(decompressionStream, cancellationToken);
        }
        finally
        {
            try { File.Delete(joinedPath); } catch (IOException) { }
        }
    }

    private static async Task<PipelineCheckpoint> DeserializeAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var checkpoint = await JsonSerializer.DeserializeAsync<PipelineCheckpoint>(
            stream, JsonOptions, cancellationToken);
        if (checkpoint is null || checkpoint.Version != 1)
            throw new InvalidDataException("Pipeline checkpoint is invalid or uses an unsupported version.");
        return checkpoint;
    }

    public async Task SaveAsync(PipelineCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        var temporaryPath = FilePath + ".tmp";
        var directory = Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                8192,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, checkpoint, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporaryPath); } catch (IOException) { }
            throw;
        }
    }

    public async Task RecoverExpiredLeasesAsync(
        PipelineCheckpoint checkpoint,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var changed = false;
        var recovered = new List<ValidationRecord>();
        foreach (var record in checkpoint.Records)
        {
            if (record.Status == ValidationStatus.Processing &&
                record.ProcessingLeaseUntilUtc.HasValue &&
                record.ProcessingLeaseUntilUtc.Value <= now)
            {
                recovered.Add(record with
                {
                    Status = ValidationStatus.RetryPending,
                    ProcessingLeaseUntilUtc = null,
                    WorkerId = null
                });
                changed = true;
            }
            else
            {
                recovered.Add(record);
            }
        }

        if (changed)
        {
            await SaveAsync(checkpoint with
            {
                UpdatedAtUtc = now,
                Records = recovered
            }, cancellationToken);
        }
    }
}
