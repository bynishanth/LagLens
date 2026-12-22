using LagLens.Core.Models;

namespace LagLens.Core.Diagnostics;

/// <summary>
/// Watches downsampled private-memory series over long monitoring sessions to flag
/// potential memory leaks conservatively using linear regression R² and net growth.
/// </summary>
public sealed class MemoryLeakWatcher
{
    private readonly Dictionary<ProcessKey, (string Name, List<(DateTime Ts, double MemMb)> Points)> _tracks = [];
    private readonly object _gate = new();
    private const int MaxPointsPerProcess = 180; // ~3h at 1 min intervals, or longer if thinned
    private static readonly TimeSpan SampleSpacing = TimeSpan.FromMinutes(1);

    public void Observe(PerformanceSample sample)
    {
        if (sample.IsGap || sample.Processes.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            var seenKeys = new HashSet<ProcessKey>();

            foreach (var p in sample.Processes)
            {
                long? rawBytes = p.PrivateBytes ?? p.WorkingSetBytes;
                if (rawBytes is null or < 50_000_000) // Ignore tiny processes (<50 MB)
                {
                    continue;
                }

                seenKeys.Add(p.Key);
                double mb = rawBytes.Value / 1_048_576.0;

                if (!_tracks.TryGetValue(p.Key, out var entry))
                {
                    entry = (p.Name, new List<(DateTime, double)>(32));
                    _tracks[p.Key] = entry;
                }

                if (entry.Points.Count == 0 || sample.TimestampUtc - entry.Points[^1].Ts >= SampleSpacing)
                {
                    entry.Points.Add((sample.TimestampUtc, mb));
                    if (entry.Points.Count > MaxPointsPerProcess)
                    {
                        // Keep evenly spaced oldest-to-newest points instead of losing start baseline.
                        entry.Points.RemoveAt(1);
                    }
                }
            }

            // Prune processes unseen for over 10 minutes.
            var stale = _tracks
                .Where(kv => !seenKeys.Contains(kv.Key) &&
                             kv.Value.Points.Count > 0 &&
                             sample.TimestampUtc - kv.Value.Points[^1].Ts > TimeSpan.FromMinutes(10))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var key in stale)
            {
                _tracks.Remove(key);
            }
        }
    }

    public IReadOnlyList<MemoryLeakAlert> GetAlerts(
        double minMinutes = 30,
        double minNetGrowthMb = 200,
        double minGrowthPercent = 25,
        double minRSquared = 0.80)
    {
        var alerts = new List<MemoryLeakAlert>();

        lock (_gate)
        {
            foreach (var (key, (name, points)) in _tracks)
            {
                if (points.Count < 8)
                {
                    continue;
                }

                double spanMinutes = (points[^1].Ts - points[0].Ts).TotalMinutes;
                if (spanMinutes < minMinutes)
                {
                    continue;
                }

                double startMb = points.Take(3).Average(p => p.MemMb);
                double currentMb = points.TakeLast(3).Average(p => p.MemMb);
                double netGrowth = currentMb - startMb;
                double pctGrowth = startMb > 0 ? 100.0 * netGrowth / startMb : 0;

                if (netGrowth < minNetGrowthMb || pctGrowth < minGrowthPercent)
                {
                    continue;
                }

                var (slopePerHour, r2) = ComputeLinearFit(points);
                if (slopePerHour <= 0 || r2 < minRSquared)
                {
                    continue;
                }

                alerts.Add(new MemoryLeakAlert
                {
                    Key = key,
                    ProcessName = name,
                    FirstObservedUtc = points[0].Ts,
                    LastObservedUtc = points[^1].Ts,
                    ObservedMinutes = spanMinutes,
                    StartMemoryMb = startMb,
                    CurrentMemoryMb = currentMb,
                    GrowthMbPerHour = slopePerHour,
                    RSquared = r2,
                    Explanation = $"{name} grew steadily from ~{startMb:F0} MB to ~{currentMb:F0} MB over {spanMinutes:F0} min (+{slopePerHour:F0} MB/hr, R²={r2:F2}). This is a potential memory growth issue requiring investigation — normal caching or active workloads can also expand memory."
                });
            }
        }

        return alerts.OrderByDescending(a => a.GrowthMbPerHour).ToList();
    }

    private static (double SlopePerHour, double RSquared) ComputeLinearFit(List<(DateTime Ts, double MemMb)> pts)
    {
        DateTime t0 = pts[0].Ts;
        int n = pts.Count;
        double sumX = 0, sumY = 0, sumXY = 0, sumX2 = 0;

        foreach (var (ts, y) in pts)
        {
            double x = (ts - t0).TotalHours;
            sumX += x;
            sumY += y;
            sumXY += x * y;
            sumX2 += x * x;
        }

        double denom = n * sumX2 - sumX * sumX;
        if (Math.Abs(denom) < 1e-9) return (0, 0);

        double slope = (n * sumXY - sumX * sumY) / denom;
        double intercept = (sumY - slope * sumX) / n;

        double meanY = sumY / n;
        double ssTot = 0, ssRes = 0;
        foreach (var (ts, y) in pts)
        {
            double x = (ts - t0).TotalHours;
            double pred = slope * x + intercept;
            ssTot += (y - meanY) * (y - meanY);
            ssRes += (y - pred) * (y - pred);
        }

        double r2 = ssTot > 1e-9 ? Math.Clamp(1.0 - ssRes / ssTot, 0, 1) : 0;
        return (slope, r2);
    }
}

/// <summary>
/// Groups recurring incidents into Lag Fingerprints so users recognize repeated patterns.
/// </summary>
public sealed class LagFingerprintAnalyzer
{
    public IReadOnlyList<LagFingerprint> ComputeFingerprints(IReadOnlyList<IncidentRecord> incidents)
    {
        if (incidents.Count == 0)
        {
            return [];
        }

        return incidents
            .GroupBy(i => string.IsNullOrWhiteSpace(i.FingerprintKey)
                ? $"{i.Type}:{i.ActiveProcesses.FirstOrDefault()?.Name?.ToLowerInvariant() ?? "unknown"}"
                : i.FingerprintKey)
            .Select(g =>
            {
                var ordered = g.OrderBy(i => i.StartedUtc).ToList();
                var sample = ordered[0];
                string proc = sample.ActiveProcesses.FirstOrDefault()?.Name ?? "unattributed activity";
                string typeLabel = FormatType(sample.Type);
                return new LagFingerprint
                {
                    Key = g.Key,
                    Type = sample.Type,
                    PrimaryProcess = proc,
                    Occurrences = ordered.Count,
                    FirstSeenUtc = ordered[0].StartedUtc,
                    LastSeenUtc = ordered[^1].EndedUtc,
                    MaxSeverity = ordered.Max(i => i.Severity),
                    Description = ordered.Count == 1
                        ? $"{typeLabel} observed once alongside {proc}."
                        : $"Similar {typeLabel.ToLowerInvariant()} occurred {ordered.Count} times alongside {proc}."
                };
            })
            .OrderByDescending(f => f.Occurrences)
            .ThenByDescending(f => f.LastSeenUtc)
            .ToList();
    }

    public static string FormatType(IncidentType type) => type switch
    {
        IncidentType.CpuSaturation => "CPU saturation",
        IncidentType.SingleCoreBottleneck => "Single-core bottleneck",
        IncidentType.MemoryPressure => "Memory pressure",
        IncidentType.ExcessivePaging => "Excessive paging",
        IncidentType.DiskSaturation => "Disk saturation",
        IncidentType.HighDiskLatency => "High disk latency",
        IncidentType.GpuSaturation => "GPU saturation",
        IncidentType.GpuMemoryPressure => "GPU memory pressure",
        IncidentType.SuddenProcessSpike => "Sudden process spike",
        IncidentType.AppUnresponsiveness => "Application hang",
        IncidentType.GamingFrameSpike => "Gaming frame-time spike",
        IncidentType.PossibleThermalThrottling => "High temperature warning",
        IncidentType.MultiResourceContention => "Multi-resource contention",
        IncidentType.SamplingFreeze => "System pause/gap",
        _ => "Performance anomaly"
    };
}

/// <summary>
/// Ranks applications transparently by observed resource consumption + incident associations.
/// </summary>
public sealed class BackgroundImpactAnalyzer
{
    public IReadOnlyList<BackgroundAppImpactItem> Rank(
        IReadOnlyList<PerformanceSample> liveSamples,
        IReadOnlyList<IncidentRecord> incidents,
        IReadOnlyCollection<string>? excludedApps = null)
    {
        var excluded = new HashSet<string>(excludedApps ?? [], StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, AppRollup>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in liveSamples.Where(s => !s.IsGap))
        {
            foreach (var p in s.Processes)
            {
                if (excluded.Contains(p.Name) || p.Name.Equals("Idle", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!map.TryGetValue(p.Name, out var r))
                {
                    r = new AppRollup(p.Name);
                    map[p.Name] = r;
                }
                r.AddSample(p);
            }
        }

        foreach (var inc in incidents)
        {
            var seenInIncident = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in inc.ActiveProcesses.Take(3))
            {
                if (excluded.Contains(p.Name) || !seenInIncident.Add(p.Name))
                {
                    continue;
                }

                if (!map.TryGetValue(p.Name, out var r))
                {
                    r = new AppRollup(p.Name);
                    map[p.Name] = r;
                }
                r.IncidentCount++;
            }
        }

        return map.Values
            .Select(r =>
            {
                double avgCpu = r.AvgCpu;
                double avgMemMb = r.AvgMemMb;
                double avgIoMb = r.AvgIoMb;

                // Transparent additive scoring capped at 100:
                // CPU component (0-40): 1 pt per 1.5% avg CPU
                // Memory component (0-25): 1 pt per 160 MB avg RAM
                // I/O component (0-15): 1 pt per 2 MB/s avg logical I/O
                // Incident association (0-20): 5 pts per associated incident (up to 4)
                double cpuPts = Math.Min(40, avgCpu / 1.5);
                double memPts = Math.Min(25, avgMemMb / 160.0);
                double ioPts = Math.Min(15, avgIoMb / 2.0);
                double incPts = Math.Min(20, r.IncidentCount * 5.0);
                double total = Math.Clamp(cpuPts + memPts + ioPts + incPts, 0, 100);

                return new BackgroundAppImpactItem
                {
                    ProcessName = r.Name,
                    ImpactScore = total,
                    IncidentAssociations = r.IncidentCount,
                    AvgCpuPercent = avgCpu,
                    AvgMemoryMb = avgMemMb,
                    AvgIoMbPerSec = avgIoMb,
                    CalculationBreakdown = $"CPU {cpuPts:F1}/40 + RAM {memPts:F1}/25 + I/O {ioPts:F1}/15 + Incidents {incPts:F1}/20"
                };
            })
            .OrderByDescending(i => i.ImpactScore)
            .Take(12)
            .ToList();
    }

    private sealed class AppRollup(string name)
    {
        public string Name { get; } = name;
        public int IncidentCount { get; set; }
        private double _cpuSum, _memMbSum, _ioMbSum;
        private int _cpuN, _memN, _ioN;

        public void AddSample(ProcessSnapshot p)
        {
            if (p.CpuPercent is double c) { _cpuSum += c; _cpuN++; }
            if ((p.WorkingSetBytes ?? p.PrivateBytes) is long b) { _memMbSum += b / 1_048_576.0; _memN++; }
            if (p.TotalIoBytesPerSec is double io) { _ioMbSum += io / 1_048_576.0; _ioN++; }
        }

        public double AvgCpu => _cpuN > 0 ? _cpuSum / _cpuN : 0;
        public double AvgMemMb => _memN > 0 ? _memMbSum / _memN : 0;
        public double AvgIoMb => _ioN > 0 ? _ioMbSum / _ioN : 0;
    }
}

/// <summary>
/// Generates strictly evidence-backed recommendations — avoids generic optimization clichés.
/// </summary>
public sealed class RecommendationEngine
{
    public IReadOnlyList<SmartRecommendation> Generate(
        IReadOnlyList<IncidentRecord> incidents,
        IReadOnlyList<LagFingerprint> fingerprints,
        IReadOnlyList<MemoryLeakAlert> leakAlerts,
        double? avgRamPercent)
    {
        var recs = new List<SmartRecommendation>();

        foreach (var alert in leakAlerts.Take(2))
        {
            recs.Add(new SmartRecommendation
            {
                Title = $"Investigate memory growth in {alert.ProcessName}",
                Category = "Memory Leak Watch",
                Confidence = alert.RSquared >= 0.9 ? ConfidenceLevel.High : ConfidenceLevel.Medium,
                Evidence = $"Grew from {alert.StartMemoryMb:F0} MB to {alert.CurrentMemoryMb:F0} MB over {alert.ObservedMinutes:F0} min (R²={alert.RSquared:F2}).",
                Action = $"Restart {alert.ProcessName} after saving work and check for extensions, plugins, or app updates if steady growth continues."
            });
        }

        foreach (var fp in fingerprints.Where(f => f.Occurrences >= 2).Take(3))
        {
            string action = fp.Type switch
            {
                IncidentType.DiskSaturation or IncidentType.HighDiskLatency =>
                    $"Check whether {fp.PrimaryProcess} runs scheduled indexing, sync, or updates during your active hours.",
                IncidentType.CpuSaturation or IncidentType.SingleCoreBottleneck =>
                    $"Review background tasks or settings inside {fp.PrimaryProcess} when it repeatedly peaks CPU.",
                IncidentType.ExcessivePaging or IncidentType.MemoryPressure =>
                    $"Keep extra memory headroom while running {fp.PrimaryProcess} (close unused tabs or secondary apps).",
                _ => $"Inspect saved incidents for {fp.PrimaryProcess} to verify whether the recurring spike is expected."
            };

            recs.Add(new SmartRecommendation
            {
                Title = $"Recurring pattern: {LagFingerprintAnalyzer.FormatType(fp.Type)}",
                Category = "Lag Fingerprint",
                Confidence = fp.Occurrences >= 4 ? ConfidenceLevel.High : ConfidenceLevel.Medium,
                Evidence = $"Observed {fp.Occurrences} times between {fp.FirstSeenUtc.ToLocalTime():MMM d} and {fp.LastSeenUtc.ToLocalTime():MMM d} alongside {fp.PrimaryProcess}.",
                Action = action
            });
        }

        int pagingCount = incidents.Count(i => i.Type == IncidentType.ExcessivePaging);
        if (pagingCount >= 2 || (avgRamPercent is >= 85 && incidents.Count > 0))
        {
            recs.Add(new SmartRecommendation
            {
                Title = "Reduce sustained RAM pressure",
                Category = "Memory",
                Confidence = ConfidenceLevel.Medium,
                Evidence = $"{pagingCount} paging incident(s) recorded" +
                           (avgRamPercent.HasValue ? $"; average RAM usage was {avgRamPercent:F0}%." : "."),
                Action = "Identify top RAM consumers in Weekly Reports before considering hardware upgrades."
            });
        }

        if (recs.Count == 0 && incidents.Count == 0)
        {
            recs.Add(new SmartRecommendation
            {
                Title = "No actionable bottlenecks observed yet",
                Category = "Baseline",
                Confidence = ConfidenceLevel.Low,
                Evidence = "Insufficient incident history to recommend specific changes.",
                Action = "Keep LagLens running silently in the tray; recommendations appear automatically once measured evidence accumulates."
            });
        }

        return recs;
    }
}

/// <summary>
/// Compares two saved ComparisonSessions and warns if conditions make comparison misleading.
/// </summary>
public sealed class SessionComparator
{
    public ComparisonResult Compare(ComparisonSession before, ComparisonSession after)
    {
        var warnings = new List<string>();

        double durDiffRatio = before.DurationSeconds > 0 && after.DurationSeconds > 0
            ? Math.Abs(before.DurationSeconds - after.DurationSeconds) / Math.Max(before.DurationSeconds, after.DurationSeconds)
            : 0;
        if (durDiffRatio > 0.45)
        {
            warnings.Add($"Session durations differ substantially ({before.DurationSeconds:F0}s vs {after.DurationSeconds:F0}s). Averages may not reflect comparable workloads.");
        }

        if (!string.Equals(before.PowerState, after.PowerState, StringComparison.OrdinalIgnoreCase) &&
            before.PowerState != "Unknown" && after.PowerState != "Unknown")
        {
            warnings.Add($"Power source changed ({before.PowerState} vs {after.PowerState}). Windows CPU boost and GPU power limits differ between AC and battery.");
        }

        if (before.Samples.Count > 0 && after.Samples.Count > 0)
        {
            double bCpu = before.AvgCpuPercent ?? 0;
            double aCpu = after.AvgCpuPercent ?? 0;
            if (Math.Abs(bCpu - aCpu) > 45)
            {
                warnings.Add("Average CPU load differed by more than 45 percentage points — verify both sessions ran similar tasks.");
            }
        }

        var deltas = new List<ComparisonDelta>
        {
            MakeDelta("Avg CPU", "%", before.AvgCpuPercent, after.AvgCpuPercent, lowerIsBetter: true),
            MakeDelta("Peak CPU", "%", before.PeakCpuPercent, after.PeakCpuPercent, lowerIsBetter: true),
            MakeDelta("Avg RAM", "%", before.AvgRamPercent, after.AvgRamPercent, lowerIsBetter: true),
            MakeDelta("Peak RAM", "MB", before.PeakRamMb, after.PeakRamMb, lowerIsBetter: true),
            MakeDelta("Avg Disk Active", "%", before.AvgDiskActivePercent, after.AvgDiskActivePercent, lowerIsBetter: true),
            MakeDelta("Avg Disk Latency", "ms", before.AvgDiskLatencyMs, after.AvgDiskLatencyMs, lowerIsBetter: true),
            MakeDelta("Peak Disk Latency", "ms", before.PeakDiskLatencyMs, after.PeakDiskLatencyMs, lowerIsBetter: true),
            MakeDelta("Avg GPU", "%", before.AvgGpuPercent, after.AvgGpuPercent, lowerIsBetter: false),
            MakeDelta("Incidents", "", before.IncidentCount, after.IncidentCount, lowerIsBetter: true)
        };

        if (before.AvgFps.HasValue || after.AvgFps.HasValue)
        {
            deltas.Add(MakeDelta("Average FPS", "fps", before.AvgFps, after.AvgFps, lowerIsBetter: false));
            deltas.Add(MakeDelta("1% Low FPS", "fps", before.OnePercentLowFps, after.OnePercentLowFps, lowerIsBetter: false));
            deltas.Add(MakeDelta("Stutters", "", before.StutterCount, after.StutterCount, lowerIsBetter: true));
        }

        int improved = deltas.Count(d => d.IsImprovement == true);
        int regressed = deltas.Count(d => d.IsImprovement == false);
        string summary = warnings.Count > 0
            ? $"{improved} improved, {regressed} regressed ({warnings.Count} comparability warning(s))."
            : $"{improved} metric(s) improved, {regressed} regressed between '{before.Name}' and '{after.Name}'.";

        return new ComparisonResult
        {
            Before = before,
            After = after,
            Deltas = deltas,
            Warnings = warnings,
            Summary = summary
        };
    }

    public static ComparisonSession FromSamples(string name, string tag, IReadOnlyList<PerformanceSample> samples, int incidentCount)
    {
        var valid = samples.Where(s => !s.IsGap).ToList();
        double duration = valid.Count >= 2 ? (valid[^1].TimestampUtc - valid[0].TimestampUtc).TotalSeconds : valid.Count;
        string power = valid.LastOrDefault()?.IsOnAcPower switch
        {
            true => "AC Power",
            false => "Battery",
            _ => "Unknown"
        };

        return new ComparisonSession
        {
            Name = name,
            Tag = tag,
            CreatedUtc = valid.LastOrDefault()?.TimestampUtc ?? DateTime.UtcNow,
            DurationSeconds = Math.Max(0, duration),
            PowerState = power,
            AvgCpuPercent = AvgNullable(valid.Select(s => s.TotalCpuPercent)),
            PeakCpuPercent = MaxNullable(valid.Select(s => s.TotalCpuPercent)),
            AvgRamPercent = AvgNullable(valid.Select(s => s.RamUsedPercent)),
            PeakRamMb = MaxNullable(valid.Select(s => s.RamUsedBytes.HasValue ? s.RamUsedBytes.Value / 1_048_576.0 : (double?)null)),
            AvgDiskActivePercent = AvgNullable(valid.Select(s => s.DiskActivePercent)),
            AvgDiskLatencyMs = AvgNullable(valid.Select(s => s.DiskLatencyMs)),
            PeakDiskLatencyMs = MaxNullable(valid.Select(s => s.DiskLatencyMs)),
            AvgGpuPercent = AvgNullable(valid.Select(s => s.GpuTotalPercent)),
            IncidentCount = incidentCount,
            Samples = samples.ToList()
        };
    }

    private static ComparisonDelta MakeDelta(string name, string unit, double? before, double? after, bool lowerIsBetter)
    {
        double? pct = null;
        if (before.HasValue && after.HasValue && Math.Abs(before.Value) > 0.001)
        {
            pct = (after.Value - before.Value) / Math.Abs(before.Value) * 100.0;
        }
        else if (before is 0 && after is 0)
        {
            pct = 0;
        }

        return new ComparisonDelta
        {
            MetricName = name,
            Unit = unit,
            BeforeValue = before,
            AfterValue = after,
            PercentChange = pct,
            LowerIsBetter = lowerIsBetter
        };
    }

    private static double? AvgNullable(IEnumerable<double?> values)
    {
        double sum = 0;
        int n = 0;
        foreach (var v in values) { if (v.HasValue) { sum += v.Value; n++; } }
        return n > 0 ? sum / n : null;
    }

    private static double? MaxNullable(IEnumerable<double?> values)
    {
        double? max = null;
        foreach (var v in values) { if (v.HasValue && (!max.HasValue || v.Value > max.Value)) max = v.Value; }
        return max;
    }
}

/// <summary>
/// Builds local daily/weekly performance reports from aggregated stats and saved incidents.
/// </summary>
public sealed class ReportGenerator
{
    private readonly LagFingerprintAnalyzer _fingerprintAnalyzer = new();
    private readonly BackgroundImpactAnalyzer _impactAnalyzer = new();
    private readonly RecommendationEngine _recommendationEngine = new();

    public WeeklyReport BuildReport(
        DateTime periodStartUtc,
        DateTime periodEndUtc,
        IReadOnlyList<DailyStatsRecord> dailyStats,
        IReadOnlyList<IncidentRecord> incidents,
        IReadOnlyList<GamingSessionRecord> gamingSessions,
        IReadOnlyList<MemoryLeakAlert> leakAlerts,
        IReadOnlyList<PerformanceSample> recentSamples)
    {
        double monitoredHours = dailyStats.Sum(d => d.MonitoredSeconds) / 3600.0;
        var fingerprints = _fingerprintAnalyzer.ComputeFingerprints(incidents);
        var topApps = _impactAnalyzer.Rank(recentSamples, incidents);

        var bottleneck = incidents
            .GroupBy(i => i.Type)
            .OrderByDescending(g => g.Count())
            .Select(g => LagFingerprintAnalyzer.FormatType(g.Key))
            .FirstOrDefault() ?? "None recorded";

        double? avgRam = dailyStats.Count > 0 && dailyStats.Any(d => d.SampleCount > 0)
            ? dailyStats.Where(d => d.SampleCount > 0).Average(d => d.AvgRamPercent)
            : null;
        double? peakRam = dailyStats.Count > 0 ? dailyStats.Max(d => d.PeakRamPercent) : null;

        var recs = _recommendationEngine.Generate(incidents, fingerprints, leakAlerts, avgRam);

        string trend = BuildTrendSummary(dailyStats, incidents.Count);

        return new WeeklyReport
        {
            PeriodStartUtc = periodStartUtc,
            PeriodEndUtc = periodEndUtc,
            TotalMonitoredHours = monitoredHours,
            TotalIncidents = incidents.Count,
            MostFrequentBottleneck = bottleneck,
            AvgRamPercent = avgRam,
            PeakRamPercent = peakRam,
            DailyBreakdown = dailyStats.OrderBy(d => d.DayUtc).ToList(),
            Fingerprints = fingerprints,
            TopApps = topApps,
            GamingSessions = gamingSessions.OrderByDescending(g => g.StartedUtc).ToList(),
            Recommendations = recs,
            TrendSummary = trend
        };
    }

    private static string BuildTrendSummary(IReadOnlyList<DailyStatsRecord> daily, int totalIncidents)
    {
        if (daily.Count < 2)
        {
            return $"Logged {totalIncidents} incident(s) so far. Multi-day trends appear after at least 2 days of monitoring.";
        }

        var ordered = daily.OrderBy(d => d.DayUtc).ToList();
        int half = ordered.Count / 2;
        int early = ordered.Take(half).Sum(d => d.IncidentCount);
        int late = ordered.Skip(half).Sum(d => d.IncidentCount);

        if (early == 0 && late == 0)
        {
            return "System performance stayed smooth across the reporting period with zero recorded incidents.";
        }

        if (late < early)
        {
            return $"Improving trend: incidents decreased from {early} in the earlier half to {late} more recently.";
        }

        if (late > early)
        {
            return $"Rising trend: incidents increased from {early} in the earlier half to {late} more recently.";
        }

        return $"Steady trend: {early} incident(s) in both halves of the reporting window.";
    }
}
