internal static class RootCauseEndpoints
{
    internal static void MapRootCauses(this WebApplication app, Func<Sample?> latestSample,
        MetricStore? store, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        app.MapGet("/api/root-causes", IResult () =>
        {
            var latest = latestSample();
            var now = clock.GetUtcNow();
            if (latest is null || !AnomalyDetection.IsFresh(latest, now))
                return Results.Ok(RootCauseAnalysis.Analyze(latest, [], now));
            if (store is null)
                return Results.Json(new { message = "Die Messhistorie ist nicht verfügbar." }, statusCode: 503);
            try
            {
                var history = store.AnomalyBaseline(latest.ReceivedAt);
                return Results.Ok(RootCauseAnalysis.Analyze(latest, history, clock.GetUtcNow()));
            }
            catch (Exception error)
            {
                app.Logger.LogWarning(error, "Ursachenanalyse konnte nicht erstellt werden.");
                return Results.Json(new { message = "Die Ursachenanalyse ist derzeit nicht verfügbar." }, statusCode: 503);
            }
        });
    }
}
