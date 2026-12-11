// Evidence-backed hypotheses, not a causal model. All analysis stays local.
internal sealed record CauseEvidence(decimal Current, decimal Median, decimal DeviationPoints,
    decimal Threshold, decimal Score, int BaselineSamples, int ConsecutiveSamples, double SpanSeconds);
internal sealed record CauseHypothesis(string Metric, string Direction, string Hypothesis,
    string Pattern, CauseEvidence Evidence, string NextCheck);
internal sealed record RootCauseReport(string Status, DateTimeOffset? ReceivedAt,
    CauseHypothesis[] Diagnoses, bool MultipleResources);

internal static class RootCauseAnalysis
{
    internal static RootCauseReport Analyze(Sample? latest, IEnumerable<Sample> history, DateTimeOffset now)
    {
        if (latest is null || !AnomalyDetection.IsFresh(latest, now))
        {
            var unavailable = AnomalyDetection.Analyze(latest, [], now);
            return new(unavailable.Status, unavailable.ReceivedAt, [], false);
        }

        // Match anomaly detector's bounded, distinct, strictly prior baseline.
        var prior = history.Where(s => s.ReceivedAt < latest.ReceivedAt &&
                                      s.ReceivedAt >= latest.ReceivedAt - AnomalyDetection.Window)
            .OrderByDescending(s => s.ReceivedAt).DistinctBy(s => s.ReceivedAt)
            .Take(AnomalyDetection.MaxSamples).ToArray();
        var report = AnomalyDetection.Analyze(latest, prior, now);
        var diagnoses = new List<CauseHypothesis>();
        foreach (var m in report.Metrics.Where(m => m.Status == "anomaly"))
        {
            if (m.Current is not decimal current || m.Median is not decimal median ||
                m.Threshold is not decimal threshold || m.Score is not decimal score ||
                m.Direction is not ("high" or "low")) continue;
            var high = m.Direction == "high";
            var last = latest.ReceivedAt;
            var count = 1;
            // Current sample is known anomalous. Older samples only corroborate
            // persistence relative to the CURRENT (rounded) baseline.
            foreach (var s in prior)
            {
                if (latest.ReceivedAt - s.ReceivedAt > TimeSpan.FromSeconds(30) ||
                    last - s.ReceivedAt > AnomalyDetection.MaxAge) break;
                var value = AnomalyDetection.Value(s.Values, m.Metric);
                if (!AnomalyDetection.Valid(m.Metric, value)) break;
                var deviation = high ? value.Value - median : median - value.Value;
                if (deviation < threshold) break;
                count++;
                last = s.ReceivedAt;
            }
            var span = (latest.ReceivedAt - last).TotalSeconds;
            var pattern = count >= 3 && span >= 10 ? "sustained" : "shortOrUnconfirmed";
            var (hypothesis, nextCheck) = (m.Metric, high) switch
            {
                ("cpuPercent", true) => ("Erhöhte Rechenlast als mögliche Ursache einer Verlangsamung",
                    "Aktuelle CPU-intensive Prozesse und laufende Aufgaben prüfen."),
                ("ramPercent", true) => ("Erhöhter Speicherbedarf oder Speicherdruck möglich",
                    "RAM-intensive Prozesse, verfügbaren Speicher und Auslagerung prüfen."),
                ("diskUsedPercent", true) => ("Zunahme des belegten Speicherplatzes",
                    "Freien Speicher und zuletzt gewachsene Dateien prüfen; keine Aussage über I/O-Last."),
                ("cpuPercent", false) => ("Ungewöhnlicher Rückgang der Rechenlast",
                    "Prüfen, ob Aufgaben planmäßig beendet wurden oder unerwartet ausgefallen sind."),
                ("ramPercent", false) => ("Ungewöhnlicher Rückgang der RAM-Belegung",
                    "Prüfen, ob Programme beendet oder Speicher planmäßig freigegeben wurde."),
                ("networkInBytesPerSecond", true) => ("Ungewöhnlich hoher Download, z. B. Update, Synchronisation oder Streaming",
                    "Laufende Downloads, Cloud-Synchronisation und Updates prüfen (Ressourcenmonitor → Netzwerk)."),
                ("networkOutBytesPerSecond", true) => ("Ungewöhnlich hoher Upload, z. B. Backup, Synchronisation oder Freigabe",
                    "Backups, Cloud-Synchronisation und Programme mit Upload prüfen (Ressourcenmonitor → Netzwerk)."),
                ("networkInBytesPerSecond", false) or ("networkOutBytesPerSecond", false) =>
                    ("Ungewöhnlicher Rückgang des Netzwerkverkehrs",
                    "Prüfen, ob eine Übertragung planmäßig beendet wurde oder die Verbindung unterbrochen ist."),
                _ => ("Ungewöhnlicher Rückgang des belegten Speicherplatzes",
                    "Prüfen, ob Dateien verschoben oder bereinigt wurden.")
            };
            diagnoses.Add(new(m.Metric, m.Direction!, hypothesis, pattern,
                new(current, median, current - median, threshold, score, m.BaselineSamples, count, span),
                nextCheck));
        }
        // Co-occurrence is descriptive; it never implies a dependency or causal ordering.
        return new(report.Status, report.ReceivedAt, diagnoses.ToArray(), diagnoses.Count > 1);
    }
}
