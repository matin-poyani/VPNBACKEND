using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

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
        if (!File.Exists(FilePath))
            return null;

        await using var stream = File.OpenRead(FilePath);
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
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, checkpoint, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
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
