// Local linear trend of used disk space; a projection, not a guarantee.
internal sealed record DiskForecastReport(string Status, DateTimeOffset Now, int Buckets,
    double SpanHours, decimal? CurrentPercent, decimal? TrendPercentPerDay, double? RSquared,
    DateTimeOffset? WarningAt, DateTimeOffset? FullAt);

internal static class DiskForecast
{
    internal static readonly TimeSpan Window = TimeSpan.FromDays(7);
    internal static readonly TimeSpan Bucket = TimeSpan.FromMinutes(10);
    internal const int MinBuckets = 6;
    internal static readonly TimeSpan MinSpan = TimeSpan.FromHours(1);
    internal static readonly TimeSpan Horizon = TimeSpan.FromDays(365);
    internal const decimal WarningPercent = 90;
    // Changes below this rate are treated as noise (percentage points per day).
    internal const double MinTrendPerDay = 0.05;

    internal static DiskForecastReport Analyze(IEnumerable<(DateTimeOffset At, decimal Percent)> buckets,
        DateTimeOffset now)
    {
        var points = buckets.Where(p => p.Percent is >= 0 and <= 100 && p.At <= now && p.At >= now - Window)
            .OrderBy(p => p.At).DistinctBy(p => p.At).ToArray();
        if (points.Length == 0)
            return new("waiting", now, 0, 0, null, null, null, null, null);

        var current = Math.Round(points[^1].Percent, 1);
        var span = (points[^1].At - points[0].At).TotalHours;
        if (points.Length < MinBuckets || span < MinSpan.TotalHours)
            return new("learning", now, points.Length, Math.Round(span, 2), current, null, null, null, null);

        // Least squares fit: percent = intercept + slope * days.
        var origin = points[0].At;
        var xs = points.Select(p => (p.At - origin).TotalDays).ToArray();
        var ys = points.Select(p => (double)p.Percent).ToArray();
        double meanX = xs.Average(), meanY = ys.Average(), sxx = 0, sxy = 0, syy = 0;
        for (var i = 0; i < xs.Length; i++)
        {
            sxx += (xs[i] - meanX) * (xs[i] - meanX);
            sxy += (xs[i] - meanX) * (ys[i] - meanY);
            syy += (ys[i] - meanY) * (ys[i] - meanY);
        }
        var slope = sxx > 0 ? sxy / sxx : 0;
        var rSquared = sxx > 0 && syy > 0 ? Math.Clamp(sxy * sxy / (sxx * syy), 0, 1) : 0;
        var trend = Math.Round((decimal)slope, 3);
        var r2 = Math.Round(rSquared, 3);

        if (Math.Abs(slope) < MinTrendPerDay)
            return new("stable", now, points.Length, Math.Round(span, 2), current, trend, r2, null, null);
        if (slope < 0)
            return new("decreasing", now, points.Length, Math.Round(span, 2), current, trend, r2, null, null);

        // Project from the fitted line at "now", so a single noisy sample does not dominate.
        var fittedNow = meanY + slope * ((now - origin).TotalDays - meanX);
        DateTimeOffset? Reach(decimal target)
        {
            var days = ((double)target - fittedNow) / slope;
            if (days <= 0) return now;
            return days > Horizon.TotalDays ? null : now.AddDays(days);
        }
        return new("rising", now, points.Length, Math.Round(span, 2), current, trend, r2,
            current >= WarningPercent ? now : Reach(WarningPercent), Reach(100));
    }
}

internal sealed record DriveForecast(string Drive, DateTimeOffset MeasuredAt, decimal UsedPercent,
    long TotalBytes, long FreeBytes, DiskForecastReport Forecast);

internal static class DiskForecastEndpoints
{
    /// <summary>One forecast per fixed drive reported in the last 7 days (empty with an older agent).</summary>
    internal static void MapDriveForecast(this WebApplication app, MetricStore? store, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        app.MapGet("/api/forecast/drives", IResult () =>
        {
            if (store is null)
                return Results.Json(new { message = "Die Messhistorie ist nicht verfügbar." }, statusCode: 503);
            try
            {
                var now = clock.GetUtcNow();
                var drives = store.LatestDrives(now - DiskForecast.Window).Select(drive => new DriveForecast(
                    drive.Drive, drive.MeasuredAt, drive.UsedPercent, drive.TotalBytes, drive.FreeBytes,
                    DiskForecast.Analyze(store.DriveBuckets(drive.Drive, now - DiskForecast.Window, DiskForecast.Bucket), now)))
                    .ToArray();
                return Results.Ok(new { now, drives });
            }
            catch (Exception error)
            {
                app.Logger.LogWarning(error, "Laufwerks-Prognose konnte nicht erstellt werden.");
                return Results.Json(new { message = "Die Prognose ist derzeit nicht verfügbar." }, statusCode: 503);
            }
        });
    }

    internal static void MapDiskForecast(this WebApplication app, MetricStore? store, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        app.MapGet("/api/forecast/disk", IResult () =>
        {
            if (store is null)
                return Results.Json(new { message = "Die Messhistorie ist nicht verfügbar." }, statusCode: 503);
            try
            {
                var now = clock.GetUtcNow();
                return Results.Ok(DiskForecast.Analyze(store.DiskBuckets(now - DiskForecast.Window, DiskForecast.Bucket), now));
            }
            catch (Exception error)
            {
                app.Logger.LogWarning(error, "Speicherplatz-Prognose konnte nicht erstellt werden.");
                return Results.Json(new { message = "Die Prognose ist derzeit nicht verfügbar." }, statusCode: 503);
            }
        });
    }
}
