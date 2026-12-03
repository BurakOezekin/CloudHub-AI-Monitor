internal static class RootCauseAnalysisTests
{
    internal static void Run()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        Sample At(int seconds, decimal? cpu = 20, decimal? ram = 50, decimal? disk = 40) =>
            new(now.AddSeconds(seconds), new SystemMeasurement(cpu, ram, disk));
        var history = Enumerable.Range(1, 60).Select(i => At(-5 * i)).ToArray();
        RootCauseReport Analyze(Sample? sample, IEnumerable<Sample>? baseline = null) =>
            RootCauseAnalysis.Analyze(sample, baseline ?? history, now);
        CauseHypothesis Cpu(RootCauseReport report) => report.Diagnoses.Single(d => d.Metric == "cpuPercent");
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("RCA test failed: " + name);
        }
        Sample[] Recent(decimal? first, decimal? second) => history.Select(s =>
            s.ReceivedAt == now.AddSeconds(-5) ? At(-5, first) :
            s.ReceivedAt == now.AddSeconds(-10) ? At(-10, second) : s).ToArray();

        Check(Analyze(null).Status == "waiting", "no sample");
        Check(Analyze(At(-16, 95)).Status == "stale" && Analyze(At(-16, 95)).Diagnoses.Length == 0, "stale");
        Check(Analyze(At(1, 95)).Status == "stale", "future sample");
        Check(Analyze(At(0, 95), []).Status == "learning", "no baseline");
        Check(Analyze(At(0, 22)).Diagnoses.Length == 0, "normal");
        var spike = Cpu(Analyze(At(0, 80)));
        Check(spike.Direction == "high" && spike.Pattern == "shortOrUnconfirmed", "isolated spike");
        Check(spike.Evidence.Current == 80 && spike.Evidence.Median == 20 &&
            spike.Evidence.DeviationPoints == 60 && spike.Evidence.Threshold == 10 &&
            spike.Evidence.Score == 21 && spike.Evidence.BaselineSamples == 60, "numeric evidence");
        var sustained = Cpu(Analyze(At(0, 80), Recent(70, 65)));
        Check(sustained.Pattern == "sustained" && sustained.Evidence.ConsecutiveSamples == 3 &&
            sustained.Evidence.SpanSeconds == 10, "persistent pattern");
        Check(Cpu(Analyze(At(0, 80), Recent(null, 65))).Pattern == "shortOrUnconfirmed", "missing breaks pattern");
        Check(Cpu(Analyze(At(0, 80), Recent(20, 65))).Evidence.ConsecutiveSamples == 1, "normal breaks pattern");
        var gap = history.Where(s => s.ReceivedAt <= now.AddSeconds(-20)).Select(s =>
            s.ReceivedAt >= now.AddSeconds(-30) ? s with { Values = new SystemMeasurement(80) } : s);
        Check(Cpu(Analyze(At(0, 80), gap)).Evidence.ConsecutiveSamples == 1, "time gap breaks pattern");
        var multiple = Analyze(At(0, 80, 90, 60));
        Check(multiple.MultipleResources && multiple.Diagnoses.Length == 3, "co-occurring resource changes");
        Check(Analyze(At(0, 20, null, 60)).Diagnoses.Single().Metric == "diskUsedPercent", "missing RAM not zero");
        Check(Cpu(Analyze(At(0, 5))).Direction == "low", "low anomaly");
        var polluted = history.Concat(history).Append(At(0, 100)).Append(At(1, 100));
        Check(Cpu(Analyze(At(0, 80), polluted)).Evidence.BaselineSamples == 60 &&
            Cpu(Analyze(At(0, 80), polluted)).Evidence.ConsecutiveSamples == 1, "duplicates/current/future excluded");

        var folder = Path.Combine(Path.GetTempPath(), "cloudhub-rca-" + Guid.NewGuid());
        try
        {
            var store = new MetricStore(Path.Combine(folder, "history.db"), TimeSpan.FromDays(7), new FixedClock(now));
            foreach (var sample in Recent(70, 65)) store.Add(sample);
            store.Add(At(0, 100));
            store.Add(At(1, 100));
            var persisted = Cpu(Analyze(At(0, 80), store.AnomalyBaseline(now)));
            Check(persisted.Pattern == "sustained" && persisted.Evidence.BaselineSamples == 60, "SQLite baseline");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        Console.WriteLine("PASS: root cause analysis (unit and SQLite tests).");
    }
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
