internal static class AnomalyDetectionTests
{
    internal static void Run()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        Sample[] History(decimal cpu = 20, decimal? ram = 50, decimal? disk = 40) =>
            Enumerable.Range(1, 60).Select(i => new Sample(now.AddSeconds(-5 * i),
                new SystemMeasurement(cpu, ram, disk))).ToArray();
        Sample Current(decimal cpu, decimal? ram = 50, decimal? disk = 40) =>
            new(now, new SystemMeasurement(cpu, ram, disk));
        MetricAnomaly Cpu(AnomalyReport report) => report.Metrics.Single(m => m.Metric == "cpuPercent");
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("Anomaly test failed: " + name);
        }

        Check(AnomalyDetection.Analyze(null, History(), now).Status == "waiting", "no sample");
        Check(AnomalyDetection.Analyze(Current(20), [], now).Status == "learning", "no history");
        Check(Cpu(AnomalyDetection.Analyze(Current(20), History().Take(29), now)).Status == "learning", "too few samples");
        var burst = Enumerable.Range(1, 60).Select(i => new Sample(now.AddMilliseconds(-i), new SystemMeasurement(20)));
        Check(Cpu(AnomalyDetection.Analyze(Current(20), burst, now)).Status == "learning", "short baseline");
        Check(AnomalyDetection.Analyze(Current(20) with { ReceivedAt = now.AddSeconds(-16) }, History(), now).Status == "stale", "stale sample");
        Check(AnomalyDetection.Analyze(Current(20) with { ReceivedAt = now.AddSeconds(1) }, History(), now).Status == "stale", "future sample");

        var normal = AnomalyDetection.Analyze(Current(22), History(), now);
        Check(normal.Status == "normal" && Cpu(normal).Median == 20 && Cpu(normal).Threshold == 10, "constant baseline and noise floor");
        var spike = AnomalyDetection.Analyze(Current(60), History(), now);
        Check(spike.Status == "anomaly" && Cpu(spike).Direction == "high" && Cpu(spike).Score == 14, "high spike");
        Check(Cpu(AnomalyDetection.Analyze(Current(10), History(), now)).Direction == "low", "low anomaly at boundary");
        Check(Cpu(AnomalyDetection.Analyze(Current(29), History(), now)).Status == "normal", "below threshold");
        var variable = History().Select((s, i) => s with
            { Values = new SystemMeasurement(i % 2 == 0 ? 10 : 30) });
        Check(Cpu(AnomalyDetection.Analyze(Current(50), variable, now)).Status == "normal", "wide natural variability");
        var contaminated = History().Select((s, i) => i < 5 ? s with
            { Values = new SystemMeasurement(100) } : s);
        Check(Cpu(AnomalyDetection.Analyze(Current(60), contaminated, now)).Median == 20, "robust to outliers");

        var missing = AnomalyDetection.Analyze(Current(20, null, 50), History(ram: null), now);
        Check(missing.Metrics[1].Status == "missing" && missing.Metrics[2].Direction == "high", "missing RAM and disk spike");
        Check(AnomalyDetection.Analyze(Current(20, 50), History(ram: null), now).Metrics[1].Status == "learning", "missing RAM history");
        var excluded = History().Concat(Enumerable.Repeat(Current(99), 80))
            .Append(Current(99) with { ReceivedAt = now.AddSeconds(1) })
            .Append(Current(99) with { ReceivedAt = now.AddHours(-2) })
            .Concat(History());
        var clean = Cpu(AnomalyDetection.Analyze(Current(60), excluded, now));
        Check(clean.BaselineSamples == 60 && clean.Median == 20, "exclude current, future, old and duplicate timestamps");

        // Verify the exact persisted baseline used by the endpoint, including restart.
        var folder = Path.Combine(Path.GetTempPath(), "cloudhub-anomalies-" + Guid.NewGuid());
        try
        {
            var path = Path.Combine(folder, "history.db");
            var clock = new FixedClock(now);
            var store = new MetricStore(path, TimeSpan.FromDays(7), clock);
            foreach (var sample in History()) store.Add(sample);
            store.Add(Current(99));
            store.Add(Current(99) with { ReceivedAt = now.AddSeconds(1) });
            store.Add(Current(99) with { ReceivedAt = now.AddHours(-2) });
            var reopened = new MetricStore(path, TimeSpan.FromDays(7), clock);
            var baseline = reopened.AnomalyBaseline(now);
            Check(baseline.Length == 60 && baseline.All(s => s.ReceivedAt < now), "SQLite excludes current/future/old");
            Check(Cpu(AnomalyDetection.Analyze(Current(60), baseline, now)).Status == "anomaly", "persisted baseline");
            for (var i = 1; i <= 800; i++) store.Add(Current(20) with { ReceivedAt = now.AddSeconds(-i) });
            Check(reopened.AnomalyBaseline(now).Length == AnomalyDetection.MaxSamples, "bounded SQL query");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        Console.WriteLine("PASS: adaptive anomaly detection (unit and SQLite baseline tests).");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
