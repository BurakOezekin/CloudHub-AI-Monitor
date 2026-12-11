using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 65536);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true).AddEnvironmentVariables();
builder.Services.AddHttpClient("OpenRouter", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient(AlertNotifier.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RemoveAllLoggers(); // the default request log would write the secret webhook URL
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

var thresholds = AlertThresholds.FromConfiguration(app.Configuration);
var notifier = AlertNotifier.FromConfiguration(app.Configuration,
    app.Services.GetRequiredService<IHttpClientFactory>(), app.Logger);
if (notifier.Enabled)
    app.Logger.LogInformation("Webhook-Benachrichtigungen aktiv (Pause {Minutes} min je Messwert).", notifier.Cooldown.TotalMinutes);

var samples = new Queue<Sample>();
var sync = new object();

MetricStore? store = null;
try
{
    store = MetricStore.FromConfiguration(app.Configuration);
    foreach (var sample in store.Since(DateTimeOffset.UtcNow.AddMinutes(-2)).TakeLast(120))
        samples.Enqueue(sample);
    app.Logger.LogInformation("Messhistorie wird gespeichert in {Path}", store.DatabasePath);
}
catch (Exception error)
{
    app.Logger.LogWarning(error, "Messhistorie kann nicht gespeichert werden. Die API läuft ohne Speicherung weiter.");
}

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]") &&
        !(app.Configuration.GetValue<bool>("Monitoring:PrometheusEnabled") &&
          HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/metrics" &&
          context.Request.Host.Host == "cloudhub"))
    {
        context.Response.StatusCode = 400;
        return;
    }
    if (HttpMethods.IsPost(context.Request.Method))
    {
        var origin = context.Request.Headers.Origin.ToString();
        var fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite == "cross-site" || (origin.Length > 0 &&
            origin != $"{context.Request.Scheme}://{context.Request.Host}"))
        {
            context.Response.StatusCode = 403;
            return;
        }
    }
    await next();
});

app.MapPcChecks(() => { lock (sync) return samples.ToArray(); });
app.MapInfrastructure();
app.MapHistoryExport(store);
app.MapRootCauses(() => { lock (sync) return samples.LastOrDefault(); }, store);
app.MapDiskForecast(store);
app.MapDriveForecast(store);

if (app.Configuration.GetValue<bool>("Monitoring:PrometheusEnabled"))
    app.MapGet("/metrics", () =>
    {
        Sample? latest;
        lock (sync) latest = samples.LastOrDefault();
        return Results.Text(PrometheusMetrics.Render(latest, DateTimeOffset.UtcNow),
            "text/plain; version=0.0.4; charset=utf-8");
    });

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/api/metrics", IResult (SystemMeasurement measurement) =>
{
    if (measurement.CpuPercent is null or < 0 or > 100)
    {
        return Results.BadRequest(new { message = "cpuPercent muss zwischen 0 und 100 liegen." });
    }

    if (measurement.RamPercent is < 0 or > 100 || measurement.DiskUsedPercent is < 0 or > 100)
    {
        return Results.BadRequest(new { message = "ramPercent und diskUsedPercent müssen zwischen 0 und 100 liegen." });
    }

    if (measurement.Processes is { } processes &&
        (processes.Length > 10 || processes.Any(process => process is null ||
         process.Pid <= 0 || string.IsNullOrWhiteSpace(process.Name) || process.Name.Length > 128 ||
         process.CpuPercent is < 0 or > 100 || process.RamMb is < 0 or > 10000000)))
        return Results.BadRequest(new { message = "Ungültige Prozessmessung." });

    // 1e12 bytes/s (8 Tbit/s) is far above any local link and rejects garbage values.
    if (measurement.NetworkInBytesPerSecond is < 0 or > 1_000_000_000_000m ||
        measurement.NetworkOutBytesPerSecond is < 0 or > 1_000_000_000_000m)
        return Results.BadRequest(new { message = "Netzwerkwerte müssen zwischen 0 und 10¹² Byte/s liegen." });

    if (measurement.Drives is { } drives &&
        (drives.Length > 26 || drives.Count(drive => drive?.System == true) > 1 ||
         drives.Any(drive => drive is null || string.IsNullOrWhiteSpace(drive.Name) || drive.Name.Length > 64 ||
             drive.Name.Any(char.IsControl) || drive.TotalBytes <= 0 || drive.FreeBytes < 0 ||
             drive.FreeBytes > drive.TotalBytes) ||
         drives.Select(drive => drive.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != drives.Length))
        return Results.BadRequest(new { message = "Ungültige Laufwerksmessung." });

    var sample = new Sample(DateTimeOffset.UtcNow, measurement);
    lock (sync)
    {
        samples.Enqueue(sample);
        while (samples.Count > 120 || samples.Peek().ReceivedAt < sample.ReceivedAt.AddMinutes(-2))
            samples.Dequeue();
    }
    notifier.Observe(sample, thresholds.Evaluate(sample.Values));
    try { store?.Add(sample); }
    catch (Exception error) { app.Logger.LogWarning(error, "Messwert konnte nicht gespeichert werden."); }
    return Results.Ok(measurement);
});

app.MapGet("/api/metrics/latest", IResult () =>
{
    SystemMeasurement? measurement;
    lock (sync) measurement = samples.LastOrDefault()?.Values;
    return measurement is null
        ? Results.NotFound(new { message = "Es liegt noch kein Messwert vor." })
        : Results.Ok(measurement);
});

app.MapGet("/api/dashboard", () =>
{
    lock (sync)
    {
        var now = DateTimeOffset.UtcNow;
        var latest = samples.LastOrDefault();
        var history = samples.Where(sample => sample.ReceivedAt >= now.AddMinutes(-2)).ToArray();
        return Results.Ok(new { now, latest, history, warnings = thresholds.Evaluate(latest?.Values), thresholds });
    }
});

app.MapGet("/api/alerts", () => Results.Ok(new
{
    thresholds,
    webhookEnabled = notifier.Enabled,
    cooldownMinutes = notifier.Cooldown.TotalMinutes
}));

app.MapGet("/api/anomalies", IResult () =>
{
    Sample? latest;
    lock (sync) latest = samples.LastOrDefault();
    var now = DateTimeOffset.UtcNow;
    if (latest is null || !AnomalyDetection.IsFresh(latest, now))
        return Results.Ok(AnomalyDetection.Analyze(latest, [], now));
    if (store is null)
        return Results.Json(new { message = "Die Messhistorie ist nicht verfügbar." }, statusCode: 503);
    try
    {
        var baseline = store.AnomalyBaseline(latest.ReceivedAt);
        return Results.Ok(AnomalyDetection.Analyze(latest, baseline, DateTimeOffset.UtcNow));
    }
    catch (Exception error)
    {
        app.Logger.LogWarning(error, "Anomalie-Baseline konnte nicht geladen werden.");
        return Results.Json(new { message = "Die Anomalieerkennung ist derzeit nicht verfügbar." }, statusCode: 503);
    }
});

app.MapGet("/api/history", IResult (string? range) =>
{
    if (store is null)
        return Results.Json(new { message = "Die Messhistorie ist nicht verfügbar." }, statusCode: 503);
    if (!MetricStore.Ranges.TryGetValue(range ?? "1h", out var span))
        return Results.BadRequest(new { message = "range muss 1h, 24h oder 7d sein." });
    return Results.Ok(new { now = DateTimeOffset.UtcNow, range = range ?? "1h", points = store.History(span) });
});

app.Run();
