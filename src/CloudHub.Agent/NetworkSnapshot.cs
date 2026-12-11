using System.Diagnostics;
using System.Net.NetworkInformation;

/// <summary>Measures received and sent bytes per second across active physical and wireless interfaces.</summary>
internal sealed class NetworkSnapshot
{
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly Dictionary<string, (long Received, long Sent)> baseline = Read();

    internal (decimal? In, decimal? Out) Finish()
    {
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var current = Read();
        if (seconds <= 0 || current.Count == 0) return (null, null);
        long received = 0, sent = 0;
        foreach (var (id, end) in current)
        {
            // Interfaces that appeared during the window or whose counters reset are skipped.
            if (!baseline.TryGetValue(id, out var start)) continue;
            if (end.Received >= start.Received) received += end.Received - start.Received;
            if (end.Sent >= start.Sent) sent += end.Sent - start.Sent;
        }
        return (Math.Round((decimal)(received / seconds), 0), Math.Round((decimal)(sent / seconds), 0));
    }

    private static Dictionary<string, (long Received, long Sent)> Read()
    {
        var result = new Dictionary<string, (long Received, long Sent)>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            try
            {
                var stats = adapter.GetIPStatistics();
                result[adapter.Id] = (stats.BytesReceived, stats.BytesSent);
            }
            catch (NetworkInformationException)
            {
                // Adapter disappeared or does not expose counters.
            }
        }
        return result;
    }
}
