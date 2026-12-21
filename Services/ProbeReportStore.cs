using System.Text.Json;
using VpnBackend.Models;

namespace VpnBackend.Services;

/// <summary>Stores deduplicated probe samples as daily aggregates for ranking retrieval.</summary>
public sealed class ProbeReportStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProbeReportStore(IWebHostEnvironment environment)
    {
        _filePath = Path.Combine(environment.ContentRootPath, "data", "probe-reports.json");
    }

    /// <summary>Adds valid samples and atomically replaces the persisted aggregate file.</summary>
    public async Task AddAsync(
        IReadOnlyList<ProbeReport> reports,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var aggregates = await ReadAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;

            foreach (var report in reports)
            {
                var observedAt = DateTimeOffset.FromUnixTimeMilliseconds(report.ObservedAtUnixMs);
                if (observedAt < now.AddDays(-7) || observedAt > now.AddMinutes(5))
                    continue;

                var reportDay = DateOnly.FromDateTime(observedAt.UtcDateTime);
                var aggregate = aggregates.FirstOrDefault(item =>
                    item.ServerId == report.ServerId &&
                    item.NetworkType == report.NetworkType &&
                    item.Day == reportDay);
                if (aggregate is null)
                {
                    aggregate = new DailyProbeAggregate
                    {
                        ServerId = report.ServerId,
                        NetworkType = report.NetworkType,
                        Day = reportDay
                    };
                    aggregates.Add(aggregate);
                }

                if (!aggregate.ReportIds.Add(report.ReportId))
                    continue;

                if (report.Success)
                {
                    aggregate.SuccessCount++;
                    var bucket = $"{report.LatencyMs!.Value / 50 * 50}";
                    aggregate.LatencyBuckets[bucket] =
                        aggregate.LatencyBuckets.GetValueOrDefault(bucket) + 1;
                }
                else
                {
                    aggregate.FailureCount++;
                }

                aggregate.UpdatedAtUtc = observedAt;
            }

            aggregates.RemoveAll(item =>
                item.Day < DateOnly.FromDateTime(now.UtcDateTime).AddDays(-30));
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var tempPath = $"{_filePath}.tmp";
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, aggregates, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Builds recent server rankings without returning individual test reports.</summary>
    public async Task<IReadOnlyList<ServerProbeRanking>> GetRankingsAsync(
        string networkType,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var minimumDay = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-6);
            return (await ReadAsync(cancellationToken))
                .Where(item => item.Day >= minimumDay && item.NetworkType == networkType)
                .GroupBy(item => item.ServerId, StringComparer.Ordinal)
                .Select(group =>
                {
                    var success = group.Sum(item => item.SuccessCount);
                    var failure = group.Sum(item => item.FailureCount);
                    var buckets = group
                        .SelectMany(item => item.LatencyBuckets)
                        .GroupBy(item => item.Key, StringComparer.Ordinal)
                        .ToDictionary(bucket => bucket.Key, bucket => bucket.Sum(item => item.Value));
                    var median = GetMedianBucket(buckets, success);
                    return new ServerProbeRanking(
                        group.Key,
                        networkType,
                        success + failure,
                        success * 100d / Math.Max(1, success + failure),
                        median,
                        group.Max(item => item.UpdatedAtUtc));
                })
                .Where(item => item.SampleCount >= 5)
                .OrderByDescending(item => item.SuccessRate)
                .ThenBy(item => item.MedianLatencyMs ?? int.MaxValue)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<DailyProbeAggregate>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return [];

        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<List<DailyProbeAggregate>>(
                   stream, JsonOptions, cancellationToken) ?? [];
    }

    private static int? GetMedianBucket(Dictionary<string, int> buckets, int sampleCount)
    {
        if (sampleCount == 0)
            return null;

        var target = (sampleCount - 1) / 2;
        var cumulative = 0;
        foreach (var (bucket, count) in buckets.OrderBy(item => int.Parse(item.Key)))
        {
            cumulative += count;
            if (cumulative > target)
                return int.Parse(bucket) + 25;
        }

        return null;
    }
}
