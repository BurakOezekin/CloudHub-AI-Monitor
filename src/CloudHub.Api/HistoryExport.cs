using System.Globalization;
using System.Text;

internal static class HistoryExport
{
    internal static void MapHistoryExport(this WebApplication app, MetricStore? store)
    {
        app.MapGet("/api/history/export", IResult (string? range) =>
        {
            var key = range ?? "1h";
            if (!MetricStore.Ranges.TryGetValue(key, out var span))
                return Results.BadRequest(new { message = "range muss 1h, 24h oder 7d sein." });
            if (store is null)
                return Results.Json(new { message = "Die Messhistorie ist nicht verfügbar." }, statusCode: 503);
            try
            {
                return Results.File(Encoding.UTF8.GetBytes(Render(store.History(span))),
                    "text/csv; charset=utf-8", $"cloudhub-history-{key}.csv");
            }
            catch (Exception error)
            {
                app.Logger.LogWarning(error, "CSV-Export konnte nicht erstellt werden.");
                return Results.Json(new { message = "Der Export ist derzeit nicht verfügbar." }, statusCode: 503);
            }
        });
    }

    internal static string Render(IEnumerable<HistoryPoint> points)
    {
        var csv = new StringBuilder("timestamp_utc,cpu_percent,ram_percent,disk_used_percent,cpu_max_percent,ram_max_percent,samples,net_in_bytes_per_second,net_out_bytes_per_second\r\n");
        foreach (var point in points)
        {
            csv.Append(point.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)).Append(',')
                .Append(Number(point.CpuPercent)).Append(',')
                .Append(Number(point.RamPercent)).Append(',')
                .Append(Number(point.DiskUsedPercent)).Append(',')
                .Append(Number(point.CpuMaxPercent)).Append(',')
                .Append(Number(point.RamMaxPercent)).Append(',')
                .Append(point.Samples.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Number(point.NetworkInBytesPerSecond)).Append(',')
                .Append(Number(point.NetworkOutBytesPerSecond)).Append("\r\n");
        }
        return csv.ToString();
    }

    private static string Number(decimal? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? "";
}
