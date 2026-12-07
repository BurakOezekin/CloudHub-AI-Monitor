using System.Net;
using System.Text.Json;

internal static class DiskForecastTests
{
    internal static async Task Run()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        (DateTimeOffset, decimal)[] Line(int hours, decimal start, decimal perDay) =>
            Enumerable.Range(0, hours + 1).Select(h => (now.AddHours(h - hours), start + perDay * h / 24m)).ToArray();

        var empty = DiskForecast.Analyze([], now);
        if (empty.Status != "waiting" || empty.CurrentPercent is not null)
            throw new Exception("Empty disk history must be waiting.");

        var shortHistory = DiskForecast.Analyze(Line(3, 50, 1).Take(3), now);
        if (shortHistory.Status != "learning" || shortHistory.TrendPercentPerDay is not null)
            throw new Exception("Short disk history must be learning.");

        var flat = DiskForecast.Analyze(Line(48, 60, 0), now);
        if (flat.Status != "stable" || flat.FullAt is not null)
            throw new Exception("Flat disk history must be stable.");

        var falling = DiskForecast.Analyze(Line(48, 60, -2), now);
        if (falling.Status != "decreasing" || falling.FullAt is not null)
            throw new Exception("Falling disk usage must not project a full disk.");

        // 70 % -> +2 PP/day over 2 days: now at 74 %, 90 % in 8 days, 100 % in 13 days.
        var rising = DiskForecast.Analyze(Line(48, 70, 2), now);
        if (rising.Status != "rising" || rising.TrendPercentPerDay != 2m || rising.RSquared != 1 ||
            rising.CurrentPercent != 74m ||
            Math.Abs((rising.WarningAt!.Value - now.AddDays(8)).TotalMinutes) > 1 ||
            Math.Abs((rising.FullAt!.Value - now.AddDays(13)).TotalMinutes) > 1)
            throw new Exception("Rising disk forecast incorrect.");

        var slow = DiskForecast.Analyze(Line(48, 10, 0.1m), now);
        if (slow.Status != "rising" || slow.FullAt is not null)
            throw new Exception("Projections beyond one year must be omitted.");

        var nearlyFull = DiskForecast.Analyze(Line(48, 89, 1), now);
        if (nearlyFull.WarningAt != now || nearlyFull.FullAt is null)
            throw new Exception("Already exceeded warning threshold must report now.");

        var invalid = DiskForecast.Analyze([(now, 150m), (now.AddHours(1), 50m)], now);
        if (invalid.Status != "waiting")
            throw new Exception("Invalid or future disk values must be ignored.");

        var folder = Path.Combine(Path.GetTempPath(), "cloudhub-forecast-" + Guid.NewGuid());
        try
        {
            var clock = new TestClock();
            var store = new MetricStore(Path.Combine(folder, "history.db"), TimeSpan.FromDays(7), clock);
            var start = clock.GetUtcNow().AddHours(-6);
            for (var minute = 0; minute <= 6 * 60; minute += 5)
                store.Add(new Sample(start.AddMinutes(minute),
                    new SystemMeasurement(10, 20, minute % 10 == 0 ? 50 + minute / 60m : null)));

            var buckets = store.DiskBuckets(clock.GetUtcNow() - DiskForecast.Window, DiskForecast.Bucket);
            if (buckets.Length < 30 || buckets.Any(b => b.Percent is < 50 or > 56))
                throw new Exception("SQLite disk buckets incorrect or missing values treated as zero.");

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var app = builder.Build();
            app.MapDiskForecast(store, clock);
            await app.StartAsync();
            try
            {
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                    { BaseAddress = new Uri(app.Urls.Single()) };
                using var response = await client.GetAsync("/api/forecast/disk");
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new Exception("Disk forecast endpoint failed.");
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = json.RootElement;
                // +1 PP per hour = +24 PP per day.
                if (root.GetProperty("status").GetString() != "rising" ||
                    Math.Abs(root.GetProperty("trendPercentPerDay").GetDecimal() - 24m) > 0.5m ||
                    root.GetProperty("fullAt").ValueKind != JsonValueKind.String)
                    throw new Exception("Disk forecast endpoint result incorrect.");
            }
            finally { await app.StopAsync(); }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        var noStoreBuilder = WebApplication.CreateBuilder();
        noStoreBuilder.Logging.ClearProviders();
        noStoreBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var noStoreApp = noStoreBuilder.Build();
        noStoreApp.MapDiskForecast(null);
        await noStoreApp.StartAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri(noStoreApp.Urls.Single()) };
            using var response = await client.GetAsync("/api/forecast/disk");
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                throw new Exception("Missing history must return 503.");
        }
        finally { await noStoreApp.StopAsync(); }

        Console.WriteLine("PASS: disk space forecast (unit, SQLite and endpoint tests).");
    }
}
