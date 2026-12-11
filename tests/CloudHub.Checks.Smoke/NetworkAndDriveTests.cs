using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;

internal static class NetworkAndDriveTests
{
    private const long GiB = 1L << 30;

    internal static async Task Run()
    {
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("Network/drive test failed: " + name);
        }

        // Drive model and alerts.
        var dataDrive = new DriveReading("D:\\", 100 * GiB, 5 * GiB);
        var systemDrive = new DriveReading("C:\\", 100 * GiB, 1 * GiB, System: true);
        Check(dataDrive.UsedPercent == 95m && new DriveReading("E:\\", 3, 2).UsedPercent == 33.3m, "used percent");
        var measurement = new SystemMeasurement(10, 20, 99, Drives: [systemDrive, dataDrive, new DriveReading("E:\\", 100 * GiB, 50 * GiB)]);
        var warnings = AlertThresholds.Default.Evaluate(measurement);
        Check(warnings.Select(w => w.Metric).SequenceEqual(["diskUsedPercent", "drive:D:\\"]), "non-system drive warnings only once");
        var notifier = new AlertNotifier(new Uri("https://example.invalid/hook"), TimeSpan.FromMinutes(15));
        var due = notifier.Track(new Sample(DateTimeOffset.UnixEpoch, measurement), warnings);
        Check(due.Any(a => a.Metric == "drive:D:\\" && a.Value == 95m), "drive alert value");
        Check(JsonSerializer.Serialize(AlertNotifier.Payload(due)).Contains("Laufwerk D:\\\\ bei 95 %"), "drive alert text");

        // Prometheus.
        var metrics = PrometheusMetrics.Render(new Sample(DateTimeOffset.UnixEpoch,
            measurement with { NetworkInBytesPerSecond = 2048, NetworkOutBytesPerSecond = 512 }), DateTimeOffset.UnixEpoch);
        Check(metrics.Contains("cloudhub_network_receive_bytes_per_second 2048\n") &&
              metrics.Contains("cloudhub_network_transmit_bytes_per_second 512\n") &&
              metrics.Contains("cloudhub_drive_used_percent{drive=\"D:\\\\\"} 95\n"), "prometheus network and drive gauges");

        // Network anomaly detection and root cause hypotheses.
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        Sample Net(DateTimeOffset at, decimal download) =>
            new(at, new SystemMeasurement(20, 50, 40, NetworkInBytesPerSecond: download, NetworkOutBytesPerSecond: 10_000));
        var history = Enumerable.Range(1, 60).Select(i => Net(now.AddSeconds(-5 * i), 50_000)).ToArray();
        MetricAnomaly Download(AnomalyReport report) => report.Metrics.Single(m => m.Metric == "networkInBytesPerSecond");
        var quiet = AnomalyDetection.Analyze(Net(now, 1_500_000), history, now);
        Check(Download(quiet).Status == "normal" && Download(quiet).Threshold == AnomalyDetection.NetworkMinimumDelta, "network noise floor");
        var burst = AnomalyDetection.Analyze(Net(now, 20_000_000), history, now);
        Check(burst.Status == "anomaly" && Download(burst).Direction == "high", "network download spike");
        Check(AnomalyDetection.Analyze(new Sample(now, new SystemMeasurement(20)), history, now)
            .Metrics.Single(m => m.Metric == "networkOutBytesPerSecond").Status == "missing", "old agent without network");
        var sustained = history.Select((s, i) => i < 3 ? Net(s.ReceivedAt, 20_000_000) : s);
        var rca = RootCauseAnalysis.Analyze(Net(now, 20_000_000), sustained, now);
        var diagnosis = rca.Diagnoses.Single(d => d.Metric == "networkInBytesPerSecond");
        Check(diagnosis.Pattern == "sustained" && diagnosis.Hypothesis.Contains("Download"), "network root cause");

        // SQLite: migration of an old database, network history and per-drive forecast.
        var folder = Path.Combine(Path.GetTempPath(), "cloudhub-network-" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "history.db");
            var clock = new TestClock();
            var start = clock.GetUtcNow().AddHours(-6);
            using (var legacy = new SqliteConnection("Data Source=" + path))
            {
                legacy.Open();
                using var command = legacy.CreateCommand();
                command.CommandText = """
                    CREATE TABLE samples (received_at INTEGER NOT NULL, cpu_percent REAL, ram_percent REAL, disk_used_percent REAL);
                    INSERT INTO samples VALUES ($at, 5, 6, 7);
                    """;
                command.Parameters.AddWithValue("$at", start.AddMinutes(-1).ToUnixTimeMilliseconds());
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            var store = new MetricStore(path, TimeSpan.FromDays(7), clock);
            var legacyRow = store.Since(start.AddMinutes(-2)).Single();
            Check(legacyRow.Values.CpuPercent == 5 && legacyRow.Values.NetworkInBytesPerSecond is null, "legacy rows survive migration");
            for (var minute = 0; minute <= 6 * 60; minute += 5)
                store.Add(new Sample(start.AddMinutes(minute), new SystemMeasurement(10, 20, 50,
                    NetworkInBytesPerSecond: 1000, NetworkOutBytesPerSecond: 3000,
                    Drives: [new DriveReading("C:\\", 100 * GiB, 50 * GiB, true),
                             new DriveReading("D:\\", 100 * GiB, (100 - 40 - minute / 60) * GiB)])));
            // A drive that disappears (e.g. an unplugged disk) stays listed with its last value for 7 days.
            store.Add(new Sample(start, new SystemMeasurement(10, Drives: [new DriveReading("F:\\", 10 * GiB, 9 * GiB)])));

            var reopened = new MetricStore(path, TimeSpan.FromDays(7), clock);
            var last = reopened.Since(clock.GetUtcNow().AddMinutes(-6)).Last();
            Check(last.Values.NetworkInBytesPerSecond == 1000 && last.Values.NetworkOutBytesPerSecond == 3000, "network persisted");
            var point = reopened.History(TimeSpan.FromHours(1)).Last();
            Check(point.NetworkInBytesPerSecond == 1000 && point.NetworkOutBytesPerSecond == 3000, "network history average");
            var drives = reopened.LatestDrives(clock.GetUtcNow() - DiskForecast.Window);
            Check(drives.Select(d => d.Drive).SequenceEqual(["C:\\", "D:\\", "F:\\"]) &&
                  drives[1].UsedPercent == 46m && drives[1].FreeBytes == 54 * GiB, "latest drive status");

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var app = builder.Build();
            app.MapDriveForecast(reopened, clock);
            await app.StartAsync();
            try
            {
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                    { BaseAddress = new Uri(app.Urls.Single()) };
                using var json = JsonDocument.Parse(await client.GetStringAsync("/api/forecast/drives"));
                var list = json.RootElement.GetProperty("drives").EnumerateArray().ToArray();
                Check(list.Length == 3, "drive forecast count");
                Check(list[0].GetProperty("forecast").GetProperty("status").GetString() == "stable", "system drive stable");
                var d = list[1];
                Check(d.GetProperty("drive").GetString() == "D:\\" &&
                      d.GetProperty("forecast").GetProperty("status").GetString() == "rising" &&
                      Math.Abs(d.GetProperty("forecast").GetProperty("trendPercentPerDay").GetDecimal() - 24m) < 1m &&
                      d.GetProperty("forecast").GetProperty("fullAt").ValueKind == JsonValueKind.String, "data drive rising");
                Check(list[2].GetProperty("forecast").GetProperty("status").GetString() == "learning", "single sample learning");
            }
            finally { await app.StopAsync(); }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        var noStoreBuilder = WebApplication.CreateBuilder();
        noStoreBuilder.Logging.ClearProviders();
        noStoreBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var noStoreApp = noStoreBuilder.Build();
        noStoreApp.MapDriveForecast(null);
        await noStoreApp.StartAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri(noStoreApp.Urls.Single()) };
            using var response = await client.GetAsync("/api/forecast/drives");
            Check(response.StatusCode == HttpStatusCode.ServiceUnavailable, "missing history returns 503");
        }
        finally { await noStoreApp.StopAsync(); }

        Console.WriteLine("PASS: network rates and multi-drive monitoring (unit, migration, SQLite and endpoint tests).");
    }
}
