// Local, unsupervised statistical anomaly detection. No model calls or side effects.
internal sealed record MetricAnomaly(string Metric, string Status, decimal? Current,
    int BaselineSamples, decimal? Median = null, decimal? Threshold = null,
    decimal? Score = null, string? Direction = null);
internal sealed record AnomalyReport(string Status, DateTimeOffset? ReceivedAt, MetricAnomaly[] Metrics);

internal static class AnomalyDetection
{
    internal static readonly TimeSpan Window = TimeSpan.FromHours(1);
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);
    internal const int MinSamples = 30;
    internal const int MaxSamples = 720;
    private const decimal ScoreThreshold = 3.5m;

    internal static bool IsFresh(Sample sample, DateTimeOffset now) =>
        sample.ReceivedAt <= now && now - sample.ReceivedAt <= MaxAge;

    internal static AnomalyReport Analyze(Sample? latest, IEnumerable<Sample> history, DateTimeOffset now)
    {
        if (latest is null) return new("waiting", null, []);
        if (!IsFresh(latest, now)) return new("stale", latest.ReceivedAt, []);

        // Never learn from the sample being evaluated or future values. Bound work and
        // reject duplicate timestamps so repeated writes cannot create a fake baseline.
        var prior = history.Where(s => s.ReceivedAt < latest.ReceivedAt &&
                                      s.ReceivedAt >= latest.ReceivedAt - Window)
            .OrderByDescending(s => s.ReceivedAt).DistinctBy(s => s.ReceivedAt)
            .Take(MaxSamples).ToArray();
        MetricAnomaly[] metrics =
        [
            Evaluate("cpuPercent", s => s.CpuPercent, 10m),
            Evaluate("ramPercent", s => s.RamPercent, 5m),
            Evaluate("diskUsedPercent", s => s.DiskUsedPercent, 3m)
        ];
        var status = metrics.Any(m => m.Status == "anomaly") ? "anomaly"
            : metrics.Any(m => m.Status == "normal") ? "normal" : "learning";
        return new(status, latest.ReceivedAt, metrics);

        MetricAnomaly Evaluate(string metric, Func<SystemMeasurement, decimal?> select, decimal minimumDelta)
        {
            var current = select(latest.Values);
            if (!Valid(current)) return new(metric, "missing", null, 0);
            var baseline = prior.Where(s => Valid(select(s.Values))).ToArray();
            if (baseline.Length < MinSamples ||
                baseline[0].ReceivedAt - baseline[^1].ReceivedAt < TimeSpan.FromMinutes(2))
                return new(metric, "learning", current, baseline.Length);

            var values = baseline.Select(s => select(s.Values)!.Value).ToArray();
            var median = Median(values);
            var mad = Median(values.Select(v => Math.Abs(v - median)).ToArray());
            // Robust estimate of spread; the floor prevents noise/zero MAD from
            // generating alerts. Threshold is expressed in percentage points.
            var threshold = Math.Max(minimumDelta, ScoreThreshold * 1.4826m * mad);
            var deviation = current!.Value - median;
            var score = Math.Abs(deviation) / threshold * ScoreThreshold;
            var anomalous = Math.Abs(deviation) >= threshold;
            return new(metric, anomalous ? "anomaly" : "normal", current, baseline.Length,
                Math.Round(median, 2), Math.Round(threshold, 2), Math.Round(score, 2),
                anomalous ? (deviation > 0 ? "high" : "low") : null);
        }
    }

    private static bool Valid(decimal? value) => value is >= 0 and <= 100;

    private static decimal Median(decimal[] values)
    {
        Array.Sort(values);
        var middle = values.Length / 2;
        return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2m : values[middle];
    }
}
