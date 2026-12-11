using System.Globalization;
using System.Text;

internal static class PrometheusMetrics
{
    public static string Render(Sample? sample, DateTimeOffset now)
    {
        var output = new StringBuilder();
        void Gauge(string name, string help, decimal? value)
        {
            output.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
            output.Append("# TYPE ").Append(name).Append(" gauge\n");
            if (value.HasValue)
                output.Append(name).Append(' ').Append(value.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        var fresh = sample is not null && now - sample.ReceivedAt <= TimeSpan.FromSeconds(120);
        Gauge("cloudhub_sample_fresh", "Whether a recent PC sample is available.", fresh ? 1 : 0);
        Gauge("cloudhub_cpu_percent", "PC CPU utilization in percent.", fresh ? sample!.Values.CpuPercent : null);
        Gauge("cloudhub_ram_percent", "PC RAM utilization in percent.", fresh ? sample!.Values.RamPercent : null);
        Gauge("cloudhub_disk_used_percent", "PC disk utilization in percent.", fresh ? sample!.Values.DiskUsedPercent : null);
        Gauge("cloudhub_network_receive_bytes_per_second", "PC network download rate in bytes per second.",
            fresh ? sample!.Values.NetworkInBytesPerSecond : null);
        Gauge("cloudhub_network_transmit_bytes_per_second", "PC network upload rate in bytes per second.",
            fresh ? sample!.Values.NetworkOutBytesPerSecond : null);
        output.Append("# HELP cloudhub_drive_used_percent Used space per fixed drive in percent.\n");
        output.Append("# TYPE cloudhub_drive_used_percent gauge\n");
        if (fresh)
            foreach (var drive in sample!.Values.Drives ?? [])
                output.Append("cloudhub_drive_used_percent{drive=\"").Append(Label(drive.Name)).Append("\"} ")
                    .Append(drive.UsedPercent.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return output.ToString();
    }

    // Prometheus label values escape backslash, double quote and line feed.
    private static string Label(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
