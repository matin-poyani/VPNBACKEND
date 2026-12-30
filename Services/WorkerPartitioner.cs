using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;

namespace WeaveNode.Services;

public static class WorkerPartitioner
{
    public const int DefaultMaximumParallelWorkers = 20;
    public const int MaximumWorkerCount = 256;

    public static IReadOnlyList<string> DefaultWorkerIds { get; } =
        GenerateWorkerIds(DefaultMaximumParallelWorkers);

    public static int ResolveWorkerCount(
        int configurationCount,
        string? requestedWorkerCount,
        int maximumParallelWorkers = DefaultMaximumParallelWorkers)
    {
        if (configurationCount < 1)
            throw new ArgumentOutOfRangeException(nameof(configurationCount));
        if (maximumParallelWorkers is < 1 or > MaximumWorkerCount)
            throw new ArgumentOutOfRangeException(nameof(maximumParallelWorkers));

        if (string.IsNullOrWhiteSpace(requestedWorkerCount) ||
            string.Equals(requestedWorkerCount.Trim(), "auto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(requestedWorkerCount.Trim(), "0", StringComparison.Ordinal))
            return Math.Min(configurationCount, maximumParallelWorkers);

        if (!int.TryParse(requestedWorkerCount, out var requested) ||
            requested is < 1 or > MaximumWorkerCount)
            throw new InvalidOperationException(
                $"VPN_WORKER_COUNT must be 'auto' or an integer between 1 and {MaximumWorkerCount}.");
        var effectiveRequested = Math.Min(configurationCount, requested);
        if (effectiveRequested > maximumParallelWorkers)
            throw new InvalidOperationException(
                $"VPN_WORKER_COUNT ({effectiveRequested}) cannot exceed VPN_MAX_PARALLEL_WORKERS " +
                $"({maximumParallelWorkers}); increase the parallel-worker setting to allow it.");

        return effectiveRequested;
    }

    public static IReadOnlyList<string> GenerateWorkerIds(int workerCount)
    {
        if (workerCount is < 1 or > MaximumWorkerCount)
            throw new ArgumentOutOfRangeException(nameof(workerCount));

        return Enumerable.Range(1, workerCount)
            .Select(index => $"worker-{index:D2}")
            .ToArray();
    }

    public static string ResolveWorkerId(string configHash, int workerCount)
    {
        if (workerCount < 1)
            throw new ArgumentOutOfRangeException(nameof(workerCount));
        if (string.IsNullOrWhiteSpace(configHash))
            throw new ArgumentException("Configuration hash is required.", nameof(configHash));

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(configHash), digest);
        var value = BinaryPrimitives.ReadUInt64BigEndian(digest);
        var index = (int)(value % (ulong)workerCount);
        return $"worker-{index + 1:D2}";
    }

    public static bool IsAssigned(string configHash, string workerId, int workerCount)
    {
        return string.Equals(ResolveWorkerId(configHash, workerCount), workerId, StringComparison.OrdinalIgnoreCase);
    }
}
