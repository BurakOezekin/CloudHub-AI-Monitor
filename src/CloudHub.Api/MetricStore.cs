using Microsoft.Data.Sqlite;

/// <summary>
/// Speichert System-Messwerte (CPU, RAM, Speicherplatz, Netzwerk, Laufwerke) dauerhaft in einer lokalen SQLite-Datei.
/// Prozessnamen und PIDs werden bewusst nicht gespeichert.
/// </summary>
internal sealed class MetricStore
{
    private readonly string connectionString;
    private readonly TimeSpan retention;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private DateTimeOffset lastPrune = DateTimeOffset.MinValue;

    internal static readonly IReadOnlyDictionary<string, TimeSpan> Ranges = new Dictionary<string, TimeSpan>
    {
        ["1h"] = TimeSpan.FromHours(1),
        ["24h"] = TimeSpan.FromHours(24),
        ["7d"] = TimeSpan.FromDays(7)
    };

    internal string DatabasePath { get; }

    internal MetricStore(string databasePath, TimeSpan retention, TimeProvider? timeProvider = null)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = true }.ToString();
        this.retention = retention;
        clock = timeProvider ?? TimeProvider.System;

        using var connection = Open();
        Execute(connection, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS samples (
                received_at INTEGER NOT NULL,
                cpu_percent REAL,
                ram_percent REAL,
                disk_used_percent REAL
            );
            CREATE INDEX IF NOT EXISTS ix_samples_received_at ON samples (received_at);
            CREATE TABLE IF NOT EXISTS drive_samples (
                received_at INTEGER NOT NULL,
                drive TEXT NOT NULL,
                used_percent REAL NOT NULL,
                total_bytes INTEGER NOT NULL,
                free_bytes INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_drive_samples_drive_received_at ON drive_samples (drive, received_at);
            CREATE INDEX IF NOT EXISTS ix_drive_samples_received_at ON drive_samples (received_at);
            """);
        // Databases created before network measurements get the new nullable columns in place.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(samples)";
            using var reader = info.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        foreach (var column in new[] { "net_in_bps", "net_out_bps" })
            if (!columns.Contains(column)) Execute(connection, $"ALTER TABLE samples ADD COLUMN {column} REAL");
        Prune(connection);
    }

    internal static MetricStore FromConfiguration(IConfiguration configuration)
    {
        var path = configuration["Storage:DatabasePath"];
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create), "CloudHub", "cloudhub.db");
        var days = configuration.GetValue("Storage:RetentionDays", 7);
        return new MetricStore(path, TimeSpan.FromDays(Math.Clamp(days, 1, 365)));
    }

    internal void Add(Sample sample)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var at = sample.ReceivedAt.ToUnixTimeMilliseconds();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO samples (received_at, cpu_percent, ram_percent, disk_used_percent, net_in_bps, net_out_bps)
                    VALUES ($at, $cpu, $ram, $disk, $in, $out)
                    """;
                command.Parameters.AddWithValue("$at", at);
                command.Parameters.AddWithValue("$cpu", (object?)sample.Values.CpuPercent ?? DBNull.Value);
                command.Parameters.AddWithValue("$ram", (object?)sample.Values.RamPercent ?? DBNull.Value);
                command.Parameters.AddWithValue("$disk", (object?)sample.Values.DiskUsedPercent ?? DBNull.Value);
                command.Parameters.AddWithValue("$in", (object?)sample.Values.NetworkInBytesPerSecond ?? DBNull.Value);
                command.Parameters.AddWithValue("$out", (object?)sample.Values.NetworkOutBytesPerSecond ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
            foreach (var drive in sample.Values.Drives ?? [])
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO drive_samples VALUES ($at, $drive, $used, $total, $free)";
                command.Parameters.AddWithValue("$at", at);
                command.Parameters.AddWithValue("$drive", drive.Name);
                command.Parameters.AddWithValue("$used", drive.UsedPercent);
                command.Parameters.AddWithValue("$total", drive.TotalBytes);
                command.Parameters.AddWithValue("$free", drive.FreeBytes);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            if (clock.GetUtcNow() - lastPrune > TimeSpan.FromHours(1)) Prune(connection);
        }
    }

    /// <summary>Liefert die Rohmessungen ab einem Zeitpunkt, z. B. um den Live-Verlauf nach einem Neustart zu füllen.</summary>
    internal Sample[] Since(DateTimeOffset from)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT received_at, cpu_percent, ram_percent, disk_used_percent, net_in_bps, net_out_bps
                FROM samples WHERE received_at >= $from ORDER BY received_at
                """;
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
            using var reader = command.ExecuteReader();
            var result = new List<Sample>();
            while (reader.Read())
                result.Add(ReadSample(reader));
            return result.ToArray();
        }
    }

    // Bounded raw baseline, exclusive of the current sample (SQLite uses millisecond timestamps).
    internal Sample[] AnomalyBaseline(DateTimeOffset before)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT received_at, cpu_percent, ram_percent, disk_used_percent, net_in_bps, net_out_bps
                FROM samples WHERE received_at >= $from AND received_at < $before
                ORDER BY received_at DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$from", (before - AnomalyDetection.Window).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$before", before.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$limit", AnomalyDetection.MaxSamples);
            using var reader = command.ExecuteReader();
            var result = new List<Sample>();
            while (reader.Read())
                result.Add(ReadSample(reader));
            return result.ToArray();
        }
    }

    /// <summary>Fasst einen Zeitraum in höchstens <paramref name="maxPoints"/> Durchschnittswerte zusammen.</summary>
    internal HistoryPoint[] History(TimeSpan range, int maxPoints = 240)
    {
        var to = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var from = to - (long)range.TotalMilliseconds;
        var bucket = Math.Max(5000, (long)range.TotalMilliseconds / maxPoints);
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT (received_at - $from) / $bucket AS slot,
                       AVG(cpu_percent), AVG(ram_percent), AVG(disk_used_percent),
                       MAX(cpu_percent), MAX(ram_percent), COUNT(*),
                       AVG(net_in_bps), AVG(net_out_bps)
                FROM samples
                WHERE received_at >= $from AND received_at <= $to
                GROUP BY slot ORDER BY slot
                """;
            command.Parameters.AddWithValue("$from", from);
            command.Parameters.AddWithValue("$to", to);
            command.Parameters.AddWithValue("$bucket", bucket);
            using var reader = command.ExecuteReader();
            var result = new List<HistoryPoint>();
            while (reader.Read())
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(from + reader.GetInt64(0) * bucket + bucket / 2);
                result.Add(new HistoryPoint(at, Round(reader, 1), Round(reader, 2), Round(reader, 3),
                    Round(reader, 4), Round(reader, 5), reader.GetInt32(6), Round(reader, 7, 0), Round(reader, 8, 0)));
            }
            return result.ToArray();
        }
    }

    /// <summary>Durchschnittlich belegter Speicherplatz je Zeitfenster (Zeitpunkt = mittlere Messzeit im Fenster).</summary>
    internal (DateTimeOffset At, decimal Percent)[] DiskBuckets(DateTimeOffset from, TimeSpan bucket)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT CAST(AVG(received_at) AS INTEGER), AVG(disk_used_percent)
                FROM samples
                WHERE received_at >= $from AND disk_used_percent IS NOT NULL
                GROUP BY (received_at - $from) / $bucket ORDER BY 1
                """;
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$bucket", Math.Max(1000L, (long)bucket.TotalMilliseconds));
            using var reader = command.ExecuteReader();
            var result = new List<(DateTimeOffset, decimal)>();
            while (reader.Read())
                result.Add((DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)), (decimal)reader.GetDouble(1)));
            return result.ToArray();
        }
    }

    /// <summary>Durchschnittlich belegter Speicherplatz eines Laufwerks je Zeitfenster.</summary>
    internal (DateTimeOffset At, decimal Percent)[] DriveBuckets(string drive, DateTimeOffset from, TimeSpan bucket)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT CAST(AVG(received_at) AS INTEGER), AVG(used_percent)
                FROM drive_samples
                WHERE drive = $drive AND received_at >= $from
                GROUP BY (received_at - $from) / $bucket ORDER BY 1
                """;
            command.Parameters.AddWithValue("$drive", drive);
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$bucket", Math.Max(1000L, (long)bucket.TotalMilliseconds));
            using var reader = command.ExecuteReader();
            var result = new List<(DateTimeOffset, decimal)>();
            while (reader.Read())
                result.Add((DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)), (decimal)reader.GetDouble(1)));
            return result.ToArray();
        }
    }

    /// <summary>Letzter bekannter Stand jedes Laufwerks, das seit <paramref name="from"/> gemeldet wurde.</summary>
    internal DriveStatus[] LatestDrives(DateTimeOffset from)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT d.drive, d.received_at, d.used_percent, d.total_bytes, d.free_bytes
                FROM drive_samples d
                JOIN (SELECT drive, MAX(received_at) AS last FROM drive_samples
                      WHERE received_at >= $from GROUP BY drive) latest
                  ON latest.drive = d.drive AND latest.last = d.received_at
                ORDER BY d.drive
                """;
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
            using var reader = command.ExecuteReader();
            var result = new List<DriveStatus>();
            while (reader.Read())
                result.Add(new DriveStatus(reader.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                    Math.Round((decimal)reader.GetDouble(2), 1), reader.GetInt64(3), reader.GetInt64(4)));
            return result.DistinctBy(drive => drive.Drive).ToArray();
        }
    }

    private void Prune(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM samples WHERE received_at < $limit; DELETE FROM drive_samples WHERE received_at < $limit";
        command.Parameters.AddWithValue("$limit", (clock.GetUtcNow() - retention).ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        lastPrune = clock.GetUtcNow();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static decimal? Read(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : (decimal)reader.GetDouble(index);

    private static decimal? Round(SqliteDataReader reader, int index, int decimals = 1) =>
        reader.IsDBNull(index) ? null : Math.Round((decimal)reader.GetDouble(index), decimals);

    private static Sample ReadSample(SqliteDataReader reader) =>
        new(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
            new SystemMeasurement(Read(reader, 1), Read(reader, 2), Read(reader, 3),
                NetworkInBytesPerSecond: Read(reader, 4), NetworkOutBytesPerSecond: Read(reader, 5)));
}

internal sealed record HistoryPoint(DateTimeOffset At, decimal? CpuPercent, decimal? RamPercent,
    decimal? DiskUsedPercent, decimal? CpuMaxPercent, decimal? RamMaxPercent, int Samples,
    decimal? NetworkInBytesPerSecond = null, decimal? NetworkOutBytesPerSecond = null);

internal sealed record DriveStatus(string Drive, DateTimeOffset MeasuredAt, decimal UsedPercent, long TotalBytes, long FreeBytes);
