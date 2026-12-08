using System.Net;
using System.Text.Json;

internal static class AlertTests
{
    internal static async Task Run()
    {
        var empty = new ConfigurationBuilder().Build();
        if (AlertThresholds.FromConfiguration(empty) != AlertThresholds.Default)
            throw new Exception("Default thresholds changed.");

        var custom = AlertThresholds.FromConfiguration(Config(new()
        {
            ["Alerts:CpuPercent"] = "75.5", ["Alerts:RamPercent"] = "80", ["Alerts:DiskUsedPercent"] = "95"
        }));
        if (custom != new AlertThresholds(75.5m, 80, 95))
            throw new Exception("Configured thresholds not applied.");
        var warnings = custom.Evaluate(new SystemMeasurement(75.5m, 79.9m, null));
        if (warnings.Count != 1 || warnings[0] != new MetricWarning("cpuPercent", 75.5m))
            throw new Exception("Threshold evaluation incorrect.");
        if (custom.Evaluate(null).Count != 0)
            throw new Exception("Missing measurement must not warn.");

        foreach (var invalid in new[] { "0", "101", "abc" })
            ExpectInvalid(new() { ["Alerts:RamPercent"] = invalid });
        foreach (var invalid in new[] { "ftp://example.test/hook", "not a url", "https://user:pw@example.test/hook" })
            ExpectInvalid(new() { ["Alerts:WebhookUrl"] = invalid });
        ExpectInvalid(new() { ["Alerts:CooldownMinutes"] = "0" });

        var disabled = AlertNotifier.FromConfiguration(empty);
        if (disabled.Enabled || disabled.Cooldown != TimeSpan.FromMinutes(15))
            throw new Exception("Notifier must be disabled without webhook URL.");

        // State machine: notify on entering warning, not while it persists, and respect the cooldown.
        var notifier = new AlertNotifier(new Uri("https://hooks.example.test/x"), TimeSpan.FromMinutes(15));
        var thresholds = AlertThresholds.Default;
        var t0 = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        int Step(int minutes, decimal cpu)
        {
            var sample = new Sample(t0.AddMinutes(minutes), new SystemMeasurement(cpu, 50, 50));
            return notifier.Track(sample, thresholds.Evaluate(sample.Values)).Count;
        }
        if (Step(0, 95) != 1) throw new Exception("First warning must notify.");
        if (Step(1, 96) != 0) throw new Exception("Ongoing warning must not notify again.");
        if (Step(2, 10) != 0) throw new Exception("Normal value must not notify.");
        if (Step(3, 95) != 0) throw new Exception("Re-entry within cooldown must not notify.");
        if (Step(16, 10) != 0 || Step(17, 97) != 1)
            throw new Exception("Re-entry after cooldown must notify.");

        var payload = JsonSerializer.Serialize(AlertNotifier.Payload(
            [new AlertNotification("ramPercent", 91.25m, 85, t0)]));
        if (!payload.Contains("Arbeitsspeicher bei 91.3 %") || !payload.Contains("\"content\"") ||
            !payload.Contains("\"metric\":\"ramPercent\""))
            throw new Exception("Webhook payload incorrect: " + payload);

        // Sending: success, HTTP error and network error must not throw.
        var handler = new WebhookHandler();
        var clients = new SingleClientFactory(new HttpClient(handler));
        var sender = new AlertNotifier(new Uri("https://hooks.example.test/x"), TimeSpan.FromMinutes(1), clients);
        var alert = new[] { new AlertNotification("cpuPercent", 99, 90, t0) };
        if (!await sender.SendAsync(alert) || handler.Calls != 1 || !handler.Body!.Contains("CPU bei 99 %"))
            throw new Exception("Webhook was not sent.");
        handler.Status = HttpStatusCode.InternalServerError;
        if (await sender.SendAsync(alert)) throw new Exception("HTTP error must report failure.");
        handler.Fail = true;
        if (await sender.SendAsync(alert)) throw new Exception("Network error must report failure.");

        Console.WriteLine("PASS: configurable thresholds and webhook alerts (unit tests).");
    }

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static void ExpectInvalid(Dictionary<string, string?> values)
    {
        var configuration = Config(values);
        try
        {
            AlertThresholds.FromConfiguration(configuration);
            AlertNotifier.FromConfiguration(configuration);
        }
        catch (InvalidOperationException) { return; }
        throw new Exception("Invalid alert configuration accepted: " + string.Join(", ", values));
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class WebhookHandler : HttpMessageHandler
    {
        internal int Calls;
        internal string? Body;
        internal bool Fail;
        internal HttpStatusCode Status = HttpStatusCode.NoContent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Fail) throw new HttpRequestException("simulated");
            if (request.Method != HttpMethod.Post || request.RequestUri?.Host != "hooks.example.test")
                throw new Exception("Wrong webhook target.");
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(Status);
        }
    }
}
