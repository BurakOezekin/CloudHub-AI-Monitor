using System.Globalization;
using System.Text;
using System.Text.Json;

internal sealed record AlertThresholds(decimal CpuPercent, decimal RamPercent, decimal DiskUsedPercent)
{
    internal const string DrivePrefix = "drive:";

    internal static readonly AlertThresholds Default = new(90, 85, 90);

    internal static AlertThresholds FromConfiguration(IConfiguration configuration) => new(
        Read(configuration, "Alerts:CpuPercent", Default.CpuPercent),
        Read(configuration, "Alerts:RamPercent", Default.RamPercent),
        Read(configuration, "Alerts:DiskUsedPercent", Default.DiskUsedPercent));

    private static decimal Read(IConfiguration configuration, string key, decimal fallback)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ||
            value is < 1 or > 100)
            throw new InvalidOperationException($"{key} muss eine Zahl zwischen 1 und 100 sein.");
        return value;
    }

    internal List<MetricWarning> Evaluate(SystemMeasurement? values)
    {
        var warnings = new List<MetricWarning>();
        AddIfHigh("cpuPercent", values?.CpuPercent, CpuPercent);
        AddIfHigh("ramPercent", values?.RamPercent, RamPercent);
        AddIfHigh("diskUsedPercent", values?.DiskUsedPercent, DiskUsedPercent);
        // The system drive is already covered by diskUsedPercent.
        foreach (var drive in values?.Drives ?? [])
            if (!drive.System) AddIfHigh(DrivePrefix + drive.Name, drive.UsedPercent, DiskUsedPercent);
        return warnings;

        void AddIfHigh(string metric, decimal? value, decimal threshold)
        {
            if (value >= threshold)
                warnings.Add(new MetricWarning(metric, threshold));
        }
    }
}

internal sealed record AlertNotification(string Metric, decimal Value, decimal Threshold, DateTimeOffset MeasuredAt);

/// <summary>
/// Sends a webhook message when a metric enters its warning state. A metric is reported
/// again only after it was normal in between and the cooldown has elapsed, so a value
/// hovering around the threshold does not flood the channel.
/// </summary>
internal sealed class AlertNotifier
{
    internal const string HttpClientName = "AlertWebhook";
    private static readonly Dictionary<string, string> Names = new()
    {
        ["cpuPercent"] = "CPU",
        ["ramPercent"] = "Arbeitsspeicher",
        ["diskUsedPercent"] = "Systemlaufwerk"
    };

    private readonly object sync = new();
    private readonly HashSet<string> active = [];
    private readonly Dictionary<string, DateTimeOffset> lastSent = [];
    private readonly IHttpClientFactory? clients;
    private readonly ILogger? logger;

    internal AlertNotifier(Uri? webhookUrl, TimeSpan cooldown, IHttpClientFactory? clients = null, ILogger? logger = null)
    {
        WebhookUrl = webhookUrl;
        Cooldown = cooldown;
        this.clients = clients;
        this.logger = logger;
    }

    internal Uri? WebhookUrl { get; }
    internal TimeSpan Cooldown { get; }
    internal bool Enabled => WebhookUrl is not null;

    internal static AlertNotifier FromConfiguration(IConfiguration configuration, IHttpClientFactory? clients = null, ILogger? logger = null)
    {
        Uri? url = null;
        var raw = configuration["Alerts:WebhookUrl"];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out url) ||
                url.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(url.UserInfo))
                throw new InvalidOperationException("Alerts:WebhookUrl muss eine absolute http- oder https-Adresse ohne Zugangsdaten sein.");
        }
        var minutes = configuration.GetValue("Alerts:CooldownMinutes", 15);
        if (minutes is < 1 or > 1440)
            throw new InvalidOperationException("Alerts:CooldownMinutes muss zwischen 1 und 1440 liegen.");
        return new AlertNotifier(url, TimeSpan.FromMinutes(minutes), clients, logger);
    }

    /// <summary>Returns the warnings that should be sent now and updates the internal state.</summary>
    internal List<AlertNotification> Track(Sample sample, IReadOnlyCollection<MetricWarning> warnings)
    {
        var due = new List<AlertNotification>();
        lock (sync)
        {
            var current = warnings.Select(warning => warning.Metric).ToHashSet();
            active.RemoveWhere(metric => !current.Contains(metric));
            foreach (var warning in warnings)
            {
                if (!active.Add(warning.Metric)) continue;
                if (lastSent.TryGetValue(warning.Metric, out var sent) && sample.ReceivedAt - sent < Cooldown) continue;
                var value = Value(sample.Values, warning.Metric);
                if (value is null) continue;
                lastSent[warning.Metric] = sample.ReceivedAt;
                due.Add(new AlertNotification(warning.Metric, value.Value, warning.Threshold, sample.ReceivedAt));
            }
        }
        return due;
    }

    internal static object Payload(IReadOnlyList<AlertNotification> alerts)
    {
        var lines = alerts.Select(alert =>
            $"⚠️ CloudHub: {Name(alert.Metric)} bei " +
            $"{alert.Value.ToString("0.#", CultureInfo.InvariantCulture)} % " +
            $"(Schwelle {alert.Threshold.ToString("0.#", CultureInfo.InvariantCulture)} %)");
        var text = string.Join("\n", lines);
        // "text" is read by Slack/Teams/Mattermost, "content" by Discord; structured fields for custom receivers.
        return new
        {
            text,
            content = text,
            alerts = alerts.Select(alert => new
            {
                metric = alert.Metric,
                value = alert.Value,
                threshold = alert.Threshold,
                measuredAt = alert.MeasuredAt
            })
        };
    }

    /// <summary>Evaluates a sample and sends due alerts in the background without blocking the caller.</summary>
    internal void Observe(Sample sample, IReadOnlyCollection<MetricWarning> warnings)
    {
        if (!Enabled || clients is null) return;
        var due = Track(sample, warnings);
        if (due.Count == 0) return;
        _ = Task.Run(() => SendAsync(due));
    }

    internal async Task<bool> SendAsync(IReadOnlyList<AlertNotification> alerts, CancellationToken cancellationToken = default)
    {
        if (WebhookUrl is null || clients is null) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            // Buffered content sends a Content-Length header; several webhook services reject chunked bodies.
            using var content = new StringContent(JsonSerializer.Serialize(Payload(alerts)), Encoding.UTF8, "application/json");
            using var response = await clients.CreateClient(HttpClientName)
                .PostAsync(WebhookUrl, content, timeout.Token);
            if (response.IsSuccessStatusCode) return true;
            // The URL usually contains a secret token, so it is never logged.
            logger?.LogWarning("Webhook-Benachrichtigung abgelehnt: HTTP {Status}", (int)response.StatusCode);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            logger?.LogWarning("Webhook-Benachrichtigung fehlgeschlagen: {Error}", error.GetType().Name);
        }
        return false;
    }

    private static string Name(string metric) =>
        metric.StartsWith(AlertThresholds.DrivePrefix, StringComparison.Ordinal)
            ? "Laufwerk " + metric[AlertThresholds.DrivePrefix.Length..]
            : Names.GetValueOrDefault(metric, metric);

    private static decimal? Value(SystemMeasurement values, string metric) => metric switch
    {
        "cpuPercent" => values.CpuPercent,
        "ramPercent" => values.RamPercent,
        "diskUsedPercent" => values.DiskUsedPercent,
        _ when metric.StartsWith(AlertThresholds.DrivePrefix, StringComparison.Ordinal) =>
            values.Drives?.FirstOrDefault(drive => drive.Name == metric[AlertThresholds.DrivePrefix.Length..])?.UsedPercent,
        _ => null
    };
}
