internal sealed record Sample(DateTimeOffset ReceivedAt, SystemMeasurement Values);
internal sealed record MetricWarning(string Metric, decimal Threshold);
internal sealed record ProcessReading(int Pid, string Name, decimal CpuPercent, decimal RamMb);
internal sealed record SystemMeasurement(decimal? CpuPercent, decimal? RamPercent = null, decimal? DiskUsedPercent = null,
    ProcessReading[]? Processes = null, decimal? NetworkInBytesPerSecond = null, decimal? NetworkOutBytesPerSecond = null,
    DriveReading[]? Drives = null);

/// <summary>A fixed local drive as reported by the agent. <see cref="System"/> marks the Windows system drive.</summary>
internal sealed record DriveReading(string Name, long TotalBytes, long FreeBytes, bool System = false)
{
    public decimal UsedPercent => TotalBytes > 0 ? Math.Round(100m * (TotalBytes - FreeBytes) / TotalBytes, 1) : 0;
}
