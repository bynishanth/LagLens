using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LagLens.Core.Models;
using LagLens.Core.Storage;
using Microsoft.Data.Sqlite;

namespace LagLens.Windows.Infrastructure;

/// <summary>
/// Local SQLite repository under %LOCALAPPDATA%\LagLens\laglens.db (WAL mode).
/// Only saved incidents, lightweight daily rollups, bookmarks, gaming sessions, and comparisons
/// are persisted; raw rolling samples stay strictly in RAM.
/// </summary>
public sealed class SqliteIncidentRepository : IIncidentRepository
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public SqliteIncidentRepository(string? customPath = null)
    {
        _dbPath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LagLens", "laglens.db");

        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public string DatabasePath => _dbPath;

    public void Initialize()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL);

            CREATE TABLE IF NOT EXISTS incidents (
                id TEXT PRIMARY KEY,
                started_utc TEXT NOT NULL,
                ended_utc TEXT NOT NULL,
                peak_utc TEXT NOT NULL,
                severity INTEGER NOT NULL,
                incident_type INTEGER NOT NULL,
                confidence INTEGER NOT NULL,
                title TEXT NOT NULL,
                summary TEXT NOT NULL,
                what_happened TEXT NOT NULL,
                possible_cause TEXT NOT NULL,
                recommended_action TEXT NOT NULL,
                affected_resources_json TEXT NOT NULL,
                evidence_json TEXT NOT NULL,
                active_processes_json TEXT NOT NULL,
                peak_cpu REAL,
                peak_max_core REAL,
                peak_ram_pct REAL,
                peak_pages_sec REAL,
                peak_disk_pct REAL,
                peak_disk_latency_ms REAL,
                peak_gpu_pct REAL,
                peak_net_mbps REAL,
                peak_frame_time_ms REAL,
                fingerprint_key TEXT NOT NULL,
                is_user_saved INTEGER NOT NULL DEFAULT 0,
                samples_gz BLOB
            );

            CREATE INDEX IF NOT EXISTS idx_incidents_started ON incidents(started_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_incidents_severity ON incidents(severity);
            CREATE INDEX IF NOT EXISTS idx_incidents_type ON incidents(incident_type);

            CREATE TABLE IF NOT EXISTS daily_stats (
                day_utc TEXT PRIMARY KEY,
                monitored_seconds REAL NOT NULL DEFAULT 0,
                sample_count INTEGER NOT NULL DEFAULT 0,
                incident_count INTEGER NOT NULL DEFAULT 0,
                avg_cpu REAL NOT NULL DEFAULT 0,
                peak_cpu REAL NOT NULL DEFAULT 0,
                avg_ram_pct REAL NOT NULL DEFAULT 0,
                peak_ram_pct REAL NOT NULL DEFAULT 0,
                avg_disk_pct REAL NOT NULL DEFAULT 0,
                peak_disk_latency_ms REAL NOT NULL DEFAULT 0,
                avg_gpu_pct REAL NOT NULL DEFAULT 0,
                peak_gpu_pct REAL NOT NULL DEFAULT 0,
                top_bottleneck TEXT NOT NULL DEFAULT 'None',
                app_incident_counts_json TEXT NOT NULL DEFAULT '{}'
            );

            CREATE TABLE IF NOT EXISTS bookmarks (
                id TEXT PRIMARY KEY,
                timestamp_utc TEXT NOT NULL,
                label TEXT NOT NULL,
                category TEXT NOT NULL,
                notes TEXT NOT NULL,
                cpu_pct REAL,
                ram_pct REAL,
                disk_pct REAL,
                gpu_pct REAL
            );

            CREATE TABLE IF NOT EXISTS gaming_sessions (
                id TEXT PRIMARY KEY,
                process_name TEXT NOT NULL,
                started_utc TEXT NOT NULL,
                ended_utc TEXT NOT NULL,
                capture_source TEXT NOT NULL,
                frame_count INTEGER NOT NULL,
                avg_fps REAL,
                low_1_fps REAL,
                low_01_fps REAL,
                stddev_ms REAL,
                consistency_pct REAL,
                microstutters INTEGER NOT NULL,
                major_stutters INTEGER NOT NULL,
                avg_cpu REAL,
                avg_gpu REAL,
                avg_ram_pct REAL,
                avg_shared_gpu_mb REAL,
                summary TEXT NOT NULL,
                stutters_json TEXT NOT NULL,
                frames_gz BLOB
            );

            CREATE TABLE IF NOT EXISTS comparison_sessions (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                tag TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                duration_sec REAL NOT NULL,
                power_state TEXT NOT NULL,
                meta_json TEXT NOT NULL,
                samples_gz BLOB
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task SaveIncidentAsync(IncidentRecord i, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO incidents (
                    id, started_utc, ended_utc, peak_utc, severity, incident_type, confidence,
                    title, summary, what_happened, possible_cause, recommended_action,
                    affected_resources_json, evidence_json, active_processes_json,
                    peak_cpu, peak_max_core, peak_ram_pct, peak_pages_sec,
                    peak_disk_pct, peak_disk_latency_ms, peak_gpu_pct, peak_net_mbps, peak_frame_time_ms,
                    fingerprint_key, is_user_saved, samples_gz
                ) VALUES (
                    $id, $start, $end, $peak, $sev, $type, $conf,
                    $title, $sum, $what, $cause, $act,
                    $res, $ev, $procs,
                    $pCpu, $pCore, $pRam, $pPages,
                    $pDisk, $pLat, $pGpu, $pNet, $pFt,
                    $fp, $saved, $blob
                );
                """;
            cmd.Parameters.AddWithValue("$id", i.Id);
            cmd.Parameters.AddWithValue("$start", i.StartedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$end", i.EndedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$peak", i.PeakUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$sev", (int)i.Severity);
            cmd.Parameters.AddWithValue("$type", (int)i.Type);
            cmd.Parameters.AddWithValue("$conf", (int)i.Confidence);
            cmd.Parameters.AddWithValue("$title", i.Title);
            cmd.Parameters.AddWithValue("$sum", i.Summary);
            cmd.Parameters.AddWithValue("$what", i.WhatHappened);
            cmd.Parameters.AddWithValue("$cause", i.PossibleCause);
            cmd.Parameters.AddWithValue("$act", i.RecommendedAction);
            cmd.Parameters.AddWithValue("$res", JsonSerializer.Serialize(i.AffectedResources, JsonOpts));
            cmd.Parameters.AddWithValue("$ev", JsonSerializer.Serialize(i.SupportingEvidence, JsonOpts));
            cmd.Parameters.AddWithValue("$procs", JsonSerializer.Serialize(i.ActiveProcesses, JsonOpts));
            AddNullable(cmd, "$pCpu", i.PeakCpuPercent);
            AddNullable(cmd, "$pCore", i.PeakMaxCorePercent);
            AddNullable(cmd, "$pRam", i.PeakRamPercent);
            AddNullable(cmd, "$pPages", i.PeakPagesPerSec);
            AddNullable(cmd, "$pDisk", i.PeakDiskActivePercent);
            AddNullable(cmd, "$pLat", i.PeakDiskLatencyMs);
            AddNullable(cmd, "$pGpu", i.PeakGpuPercent);
            AddNullable(cmd, "$pNet", i.PeakNetworkMbps);
            AddNullable(cmd, "$pFt", i.PeakFrameTimeMs);
            cmd.Parameters.AddWithValue("$fp", i.FingerprintKey);
            cmd.Parameters.AddWithValue("$saved", i.IsUserSaved ? 1 : 0);
            cmd.Parameters.AddWithValue("$blob", i.ReplaySamples.Count > 0 ? CompressJson(i.ReplaySamples) : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<IncidentRecord>> GetIncidentsAsync(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        IncidentSeverity? minSeverity = null,
        IncidentType? type = null,
        string? processFilter = null,
        int limit = 200,
        CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var where = new List<string>();
        if (fromUtc.HasValue) { where.Add("started_utc >= $from"); cmd.Parameters.AddWithValue("$from", fromUtc.Value.ToString("O")); }
        if (toUtc.HasValue) { where.Add("started_utc <= $to"); cmd.Parameters.AddWithValue("$to", toUtc.Value.ToString("O")); }
        if (minSeverity.HasValue) { where.Add("severity >= $sev"); cmd.Parameters.AddWithValue("$sev", (int)minSeverity.Value); }
        if (type.HasValue) { where.Add("incident_type = $type"); cmd.Parameters.AddWithValue("$type", (int)type.Value); }
        if (!string.IsNullOrWhiteSpace(processFilter))
        {
            where.Add("(active_processes_json LIKE $proc OR title LIKE $proc)");
            cmd.Parameters.AddWithValue("$proc", $"%{processFilter.Trim()}%");
        }

        string whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
        cmd.CommandText = $"""
            SELECT id, started_utc, ended_utc, peak_utc, severity, incident_type, confidence,
                   title, summary, what_happened, possible_cause, recommended_action,
                   affected_resources_json, evidence_json, active_processes_json,
                   peak_cpu, peak_max_core, peak_ram_pct, peak_pages_sec,
                   peak_disk_pct, peak_disk_latency_ms, peak_gpu_pct, peak_net_mbps, peak_frame_time_ms,
                   fingerprint_key, is_user_saved
            FROM incidents
            {whereSql}
            ORDER BY started_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<IncidentRecord>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadIncidentRow(r, includeSamples: false));
        }
        return list;
    }

    public async Task<IncidentRecord?> GetIncidentByIdAsync(string id, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, started_utc, ended_utc, peak_utc, severity, incident_type, confidence,
                   title, summary, what_happened, possible_cause, recommended_action,
                   affected_resources_json, evidence_json, active_processes_json,
                   peak_cpu, peak_max_core, peak_ram_pct, peak_pages_sec,
                   peak_disk_pct, peak_disk_latency_ms, peak_gpu_pct, peak_net_mbps, peak_frame_time_ms,
                   fingerprint_key, is_user_saved, samples_gz
            FROM incidents WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadIncidentRow(r, includeSamples: true) : null;
    }

    public async Task DeleteIncidentAsync(string id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM incidents WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task RecordDailyRollupAsync(DailyStatsRecord rollup, int newIncidents = 0, string? topBottleneck = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            DailyStatsRecord? existing = null;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT monitored_seconds, sample_count, incident_count, avg_cpu, peak_cpu, avg_ram_pct, peak_ram_pct, avg_disk_pct, peak_disk_latency_ms, avg_gpu_pct, peak_gpu_pct, top_bottleneck FROM daily_stats WHERE day_utc = $d;";
                sel.Parameters.AddWithValue("$d", rollup.DayUtc);
                using var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    existing = new DailyStatsRecord
                    {
                        DayUtc = rollup.DayUtc,
                        MonitoredSeconds = r.GetDouble(0),
                        SampleCount = r.GetInt64(1),
                        IncidentCount = r.GetInt32(2),
                        AvgCpuPercent = r.GetDouble(3),
                        PeakCpuPercent = r.GetDouble(4),
                        AvgRamPercent = r.GetDouble(5),
                        PeakRamPercent = r.GetDouble(6),
                        AvgDiskActivePercent = r.GetDouble(7),
                        PeakDiskLatencyMs = r.GetDouble(8),
                        AvgGpuPercent = r.GetDouble(9),
                        PeakGpuPercent = r.GetDouble(10),
                        TopBottleneck = r.GetString(11)
                    };
                }
            }

            double monSec = (existing?.MonitoredSeconds ?? 0) + rollup.MonitoredSeconds;
            long prevN = existing?.SampleCount ?? 0;
            long totalN = prevN + rollup.SampleCount;

            double WAvg(double oldAvg, double newAvg) =>
                totalN > 0 ? (oldAvg * prevN + newAvg * rollup.SampleCount) / totalN : 0;

            using var up = conn.CreateCommand();
            up.CommandText = """
                INSERT OR REPLACE INTO daily_stats (
                    day_utc, monitored_seconds, sample_count, incident_count,
                    avg_cpu, peak_cpu, avg_ram_pct, peak_ram_pct,
                    avg_disk_pct, peak_disk_latency_ms, avg_gpu_pct, peak_gpu_pct, top_bottleneck
                ) VALUES ($d, $ms, $sc, $ic, $ac, $pc, $ar, $pr, $ad, $pl, $ag, $pg, $tb);
                """;
            up.Parameters.AddWithValue("$d", rollup.DayUtc);
            up.Parameters.AddWithValue("$ms", monSec);
            up.Parameters.AddWithValue("$sc", totalN);
            up.Parameters.AddWithValue("$ic", (existing?.IncidentCount ?? 0) + newIncidents);
            up.Parameters.AddWithValue("$ac", WAvg(existing?.AvgCpuPercent ?? 0, rollup.AvgCpuPercent));
            up.Parameters.AddWithValue("$pc", Math.Max(existing?.PeakCpuPercent ?? 0, rollup.PeakCpuPercent));
            up.Parameters.AddWithValue("$ar", WAvg(existing?.AvgRamPercent ?? 0, rollup.AvgRamPercent));
            up.Parameters.AddWithValue("$pr", Math.Max(existing?.PeakRamPercent ?? 0, rollup.PeakRamPercent));
            up.Parameters.AddWithValue("$ad", WAvg(existing?.AvgDiskActivePercent ?? 0, rollup.AvgDiskActivePercent));
            up.Parameters.AddWithValue("$pl", Math.Max(existing?.PeakDiskLatencyMs ?? 0, rollup.PeakDiskLatencyMs));
            up.Parameters.AddWithValue("$ag", WAvg(existing?.AvgGpuPercent ?? 0, rollup.AvgGpuPercent));
            up.Parameters.AddWithValue("$pg", Math.Max(existing?.PeakGpuPercent ?? 0, rollup.PeakGpuPercent));
            up.Parameters.AddWithValue("$tb", !string.IsNullOrEmpty(topBottleneck) ? topBottleneck : (existing?.TopBottleneck ?? "None"));
            await up.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<IReadOnlyList<DailyStatsRecord>> GetDailyStatsAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT day_utc, monitored_seconds, sample_count, incident_count,
                   avg_cpu, peak_cpu, avg_ram_pct, peak_ram_pct,
                   avg_disk_pct, peak_disk_latency_ms, avg_gpu_pct, peak_gpu_pct, top_bottleneck
            FROM daily_stats
            WHERE day_utc >= $from AND day_utc <= $to
            ORDER BY day_utc ASC;
            """;
        cmd.Parameters.AddWithValue("$from", fromUtc.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$to", toUtc.ToString("yyyy-MM-dd"));
        var list = new List<DailyStatsRecord>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DailyStatsRecord
            {
                DayUtc = r.GetString(0),
                MonitoredSeconds = r.GetDouble(1),
                SampleCount = r.GetInt64(2),
                IncidentCount = r.GetInt32(3),
                AvgCpuPercent = r.GetDouble(4),
                PeakCpuPercent = r.GetDouble(5),
                AvgRamPercent = r.GetDouble(6),
                PeakRamPercent = r.GetDouble(7),
                AvgDiskActivePercent = r.GetDouble(8),
                PeakDiskLatencyMs = r.GetDouble(9),
                AvgGpuPercent = r.GetDouble(10),
                PeakGpuPercent = r.GetDouble(11),
                TopBottleneck = r.GetString(12)
            });
        }
        return list;
    }

    public async Task SaveBookmarkAsync(BookmarkRecord b, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO bookmarks (id, timestamp_utc, label, category, notes, cpu_pct, ram_pct, disk_pct, gpu_pct) VALUES ($id,$ts,$lbl,$cat,$notes,$cpu,$ram,$disk,$gpu);";
            cmd.Parameters.AddWithValue("$id", b.Id);
            cmd.Parameters.AddWithValue("$ts", b.TimestampUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$lbl", b.Label);
            cmd.Parameters.AddWithValue("$cat", b.Category);
            cmd.Parameters.AddWithValue("$notes", b.Notes);
            AddNullable(cmd, "$cpu", b.CpuPercent);
            AddNullable(cmd, "$ram", b.RamPercent);
            AddNullable(cmd, "$disk", b.DiskActivePercent);
            AddNullable(cmd, "$gpu", b.GpuPercent);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<IReadOnlyList<BookmarkRecord>> GetBookmarksAsync(int limit = 200, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, timestamp_utc, label, category, notes, cpu_pct, ram_pct, disk_pct, gpu_pct FROM bookmarks ORDER BY timestamp_utc DESC LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<BookmarkRecord>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new BookmarkRecord
            {
                Id = r.GetString(0),
                TimestampUtc = DateTime.Parse(r.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
                Label = r.GetString(2),
                Category = r.GetString(3),
                Notes = r.GetString(4),
                CpuPercent = ReadNullableDouble(r, 5),
                RamPercent = ReadNullableDouble(r, 6),
                DiskActivePercent = ReadNullableDouble(r, 7),
                GpuPercent = ReadNullableDouble(r, 8)
            });
        }
        return list;
    }

    public async Task DeleteBookmarkAsync(string id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM bookmarks WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task SaveGamingSessionAsync(GamingSessionRecord g, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO gaming_sessions (
                    id, process_name, started_utc, ended_utc, capture_source, frame_count,
                    avg_fps, low_1_fps, low_01_fps, stddev_ms, consistency_pct,
                    microstutters, major_stutters, avg_cpu, avg_gpu, avg_ram_pct, avg_shared_gpu_mb,
                    summary, stutters_json, frames_gz
                ) VALUES ($id,$proc,$start,$end,$src,$fc,$avg,$l1,$l01,$sd,$con,$mic,$maj,$cpu,$gpu,$ram,$sh,$sum,$st,$fr);
                """;
            cmd.Parameters.AddWithValue("$id", g.Id);
            cmd.Parameters.AddWithValue("$proc", g.ProcessName);
            cmd.Parameters.AddWithValue("$start", g.StartedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$end", g.EndedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$src", g.CaptureSource);
            cmd.Parameters.AddWithValue("$fc", g.FrameCount);
            AddNullable(cmd, "$avg", g.AverageFps);
            AddNullable(cmd, "$l1", g.OnePercentLowFps);
            AddNullable(cmd, "$l01", g.PointOnePercentLowFps);
            AddNullable(cmd, "$sd", g.FrameTimeStdDevMs);
            AddNullable(cmd, "$con", g.FrameTimeConsistencyPercent);
            cmd.Parameters.AddWithValue("$mic", g.MicrostutterCount);
            cmd.Parameters.AddWithValue("$maj", g.MajorStutterCount);
            AddNullable(cmd, "$cpu", g.AvgCpuPercent);
            AddNullable(cmd, "$gpu", g.AvgGpuPercent);
            AddNullable(cmd, "$ram", g.AvgRamPercent);
            AddNullable(cmd, "$sh", g.AvgSharedGpuMemMb);
            cmd.Parameters.AddWithValue("$sum", g.Summary);
            cmd.Parameters.AddWithValue("$st", JsonSerializer.Serialize(g.Stutters, JsonOpts));
            cmd.Parameters.AddWithValue("$fr", g.FrameSamples.Count > 0 ? CompressJson(g.FrameSamples) : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<IReadOnlyList<GamingSessionRecord>> GetGamingSessionsAsync(int limit = 100, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, process_name, started_utc, ended_utc, capture_source, frame_count,
                   avg_fps, low_1_fps, low_01_fps, stddev_ms, consistency_pct,
                   microstutters, major_stutters, avg_cpu, avg_gpu, avg_ram_pct, avg_shared_gpu_mb,
                   summary, stutters_json, frames_gz
            FROM gaming_sessions ORDER BY started_utc DESC LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<GamingSessionRecord>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new GamingSessionRecord
            {
                Id = r.GetString(0),
                ProcessName = r.GetString(1),
                StartedUtc = DateTime.Parse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind),
                EndedUtc = DateTime.Parse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                CaptureSource = r.GetString(4),
                FrameCount = r.GetInt32(5),
                AverageFps = ReadNullableDouble(r, 6),
                OnePercentLowFps = ReadNullableDouble(r, 7),
                PointOnePercentLowFps = ReadNullableDouble(r, 8),
                FrameTimeStdDevMs = ReadNullableDouble(r, 9),
                FrameTimeConsistencyPercent = ReadNullableDouble(r, 10),
                MicrostutterCount = r.GetInt32(11),
                MajorStutterCount = r.GetInt32(12),
                AvgCpuPercent = ReadNullableDouble(r, 13),
                AvgGpuPercent = ReadNullableDouble(r, 14),
                AvgRamPercent = ReadNullableDouble(r, 15),
                AvgSharedGpuMemMb = ReadNullableDouble(r, 16),
                Summary = r.GetString(17),
                Stutters = JsonSerializer.Deserialize<List<StutterEvent>>(r.GetString(18), JsonOpts) ?? [],
                FrameSamples = r.IsDBNull(19) ? [] : DecompressJson<List<FrameSample>>((byte[])r[19]) ?? []
            });
        }
        return list;
    }

    public async Task SaveComparisonSessionAsync(ComparisonSession s, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var meta = s with { Samples = [] };
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO comparison_sessions (id, name, tag, created_utc, duration_sec, power_state, meta_json, samples_gz) VALUES ($id,$n,$t,$c,$d,$p,$m,$b);";
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.Parameters.AddWithValue("$n", s.Name);
            cmd.Parameters.AddWithValue("$t", s.Tag);
            cmd.Parameters.AddWithValue("$c", s.CreatedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$d", s.DurationSeconds);
            cmd.Parameters.AddWithValue("$p", s.PowerState);
            cmd.Parameters.AddWithValue("$m", JsonSerializer.Serialize(meta, JsonOpts));
            cmd.Parameters.AddWithValue("$b", s.Samples.Count > 0 ? CompressJson(s.Samples) : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<IReadOnlyList<ComparisonSession>> GetComparisonSessionsAsync(int limit = 50, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT meta_json, samples_gz FROM comparison_sessions ORDER BY created_utc DESC LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<ComparisonSession>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var s = JsonSerializer.Deserialize<ComparisonSession>(r.GetString(0), JsonOpts);
            if (s is not null)
            {
                var samples = r.IsDBNull(1) ? [] : DecompressJson<List<PerformanceSample>>((byte[])r[1]) ?? [];
                list.Add(s with { Samples = samples });
            }
        }
        return list;
    }

    public async Task DeleteComparisonSessionAsync(string id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM comparison_sessions WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task EnforceRetentionAsync(int retentionDays, CancellationToken ct = default)
    {
        if (retentionDays <= 0) return;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM incidents WHERE is_user_saved = 0 AND started_utc < $cut;
                DELETE FROM daily_stats WHERE day_utc < $cutDay;
                DELETE FROM gaming_sessions WHERE started_utc < $cut;
                """;
            cmd.Parameters.AddWithValue("$cut", cutoff.ToString("O"));
            cmd.Parameters.AddWithValue("$cutDay", cutoff.ToString("yyyy-MM-dd"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task ClearAllHistoryAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM incidents;
                DELETE FROM daily_stats;
                DELETE FROM bookmarks;
                DELETE FROM gaming_sessions;
                DELETE FROM comparison_sessions;
                VACUUM;
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static IncidentRecord ReadIncidentRow(SqliteDataReader r, bool includeSamples)
    {
        var samples = includeSamples && !r.IsDBNull(26)
            ? DecompressJson<List<PerformanceSample>>((byte[])r[26]) ?? []
            : [];

        return new IncidentRecord
        {
            Id = r.GetString(0),
            StartedUtc = DateTime.Parse(r.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
            EndedUtc = DateTime.Parse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind),
            PeakUtc = DateTime.Parse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
            Severity = (IncidentSeverity)r.GetInt32(4),
            Type = (IncidentType)r.GetInt32(5),
            Confidence = (ConfidenceLevel)r.GetInt32(6),
            Title = r.GetString(7),
            Summary = r.GetString(8),
            WhatHappened = r.GetString(9),
            PossibleCause = r.GetString(10),
            RecommendedAction = r.GetString(11),
            AffectedResources = JsonSerializer.Deserialize<List<string>>(r.GetString(12), JsonOpts) ?? [],
            SupportingEvidence = JsonSerializer.Deserialize<List<string>>(r.GetString(13), JsonOpts) ?? [],
            ActiveProcesses = JsonSerializer.Deserialize<List<ActiveProcessEvidence>>(r.GetString(14), JsonOpts) ?? [],
            PeakCpuPercent = ReadNullableDouble(r, 15),
            PeakMaxCorePercent = ReadNullableDouble(r, 16),
            PeakRamPercent = ReadNullableDouble(r, 17),
            PeakPagesPerSec = ReadNullableDouble(r, 18),
            PeakDiskActivePercent = ReadNullableDouble(r, 19),
            PeakDiskLatencyMs = ReadNullableDouble(r, 20),
            PeakGpuPercent = ReadNullableDouble(r, 21),
            PeakNetworkMbps = ReadNullableDouble(r, 22),
            PeakFrameTimeMs = ReadNullableDouble(r, 23),
            FingerprintKey = r.GetString(24),
            IsUserSaved = r.GetInt32(25) != 0,
            ReplaySamples = samples
        };
    }

    private static void AddNullable(SqliteCommand cmd, string name, double? val) =>
        cmd.Parameters.AddWithValue(name, val.HasValue && double.IsFinite(val.Value) ? val.Value : DBNull.Value);

    private static double? ReadNullableDouble(SqliteDataReader r, int idx) =>
        r.IsDBNull(idx) ? null : r.GetDouble(idx);

    private static byte[] CompressJson<T>(T value)
    {
        byte[] raw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOpts));
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    private static T? DecompressJson<T>(byte[] gzBytes)
    {
        using var input = new MemoryStream(gzBytes);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<T>(gz, JsonOpts);
    }

    public void Dispose() => _writeLock.Dispose();
}
