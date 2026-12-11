using System.Globalization;
using System.Net;
using System.Text.Json;

internal static class HistoryExportTests
{
    internal static async Task Run()
    {
        var at = new DateTimeOffset(2026, 12, 5, 1, 0, 0, TimeSpan.FromHours(1));
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var csv = HistoryExport.Render([new HistoryPoint(at, 12.5m, null, 0, 20, null, 2, 1048576, null)]);
            var rows = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (rows.Length != 2 || rows[1] != "2026-12-05T00:00:00.0000000Z,12.5,,0,20,,2,1048576,")
                throw new Exception("CSV timestamp, invariant numbers or missing fields incorrect.");
            if (HistoryExport.Render([]) != rows[0] + "\r\n")
                throw new Exception("An empty export must contain only the header.");
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }

        var folder = Path.Combine(Path.GetTempPath(), "cloudhub-export-" + Guid.NewGuid());
        try
        {
            var clock = new TestClock();
            var store = new MetricStore(Path.Combine(folder, "history.db"), TimeSpan.FromDays(7), clock);
            store.Add(new Sample(clock.GetUtcNow().AddMinutes(-5), new SystemMeasurement(12.5m, 50, null,
                [new ProcessReading(9999, "PRIVATE-CSV-PROCESS", 1, 1)])));
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var app = builder.Build();
            app.MapHistoryExport(store);
            await app.StartAsync();
            try
            {
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                    { BaseAddress = new Uri(app.Urls.Single()) };
                foreach (var range in new[] { "1h", "24h", "7d" })
                {
                    using var response = await client.GetAsync("/api/history/export?range=" + range);
                    response.EnsureSuccessStatusCode();
                    var body = await response.Content.ReadAsStringAsync();
                    if (response.Content.Headers.ContentType?.MediaType != "text/csv" ||
                        response.Content.Headers.ContentDisposition?.ToString().Contains("cloudhub-history-" + range + ".csv") != true ||
                        !body.Contains(",12.5,50,,12.5,50,1,,\r\n") || body.Contains("PRIVATE-CSV-PROCESS"))
                        throw new Exception("CSV download headers, history or privacy incorrect.");
                }
                using var invalid = await client.GetAsync("/api/history/export?range=invalid");
                if (invalid.StatusCode != HttpStatusCode.BadRequest)
                    throw new Exception("Invalid CSV range accepted.");
            }
            finally { await app.StopAsync(); }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
