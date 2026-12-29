using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;

namespace VpnBackend.Services;

public static class WorkerPartitioner
{
    public static IReadOnlyList<string> DefaultWorkerIds { get; } =
        Enumerable.Range(1, 10).Select(index => $"worker-{index:D2}").ToArray();

    public static IReadOnlyList<string> GenerateWorkerIds(int workerCount)
    {
        if (workerCount < 1)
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
