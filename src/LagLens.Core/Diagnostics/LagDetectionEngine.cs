using LagLens.Core.Models;

namespace LagLens.Core.Diagnostics;

public sealed record DetectionThresholds
{
    public double CpuSaturationPercent { get; init; } = 90;
    public double SingleCorePercent { get; init; } = 95;
    public double RamPressurePercent { get; init; } = 85;
    public double RamCriticalPercent { get; init; } = 92;
    public double PagesPerSecThreshold { get; init; } = 400;
    public double DiskSaturationPercent { get; init; } = 92;
    public double DiskLatencyWarningMs { get; init; } = 35;
    public double DiskLatencyHighMs { get; init; } = 80;
    public double GpuSaturationPercent { get; init; } = 94;
    public double GpuMemoryPressurePercent { get; init; } = 90;
    public double ThermalWarningCelsius { get; init; } = 92;
    public double SpikeDeltaCpuPercent { get; init; } = 35;
    public int MinSustainedSamples { get; init; } = 2;
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromSeconds(10);

    public static DetectionThresholds ForSensitivity(MonitoringSensitivity sensitivity) => sensitivity switch
    {
        MonitoringSensitivity.Low => new DetectionThresholds
        {
            CpuSaturationPercent = 95,
            SingleCorePercent = 98,
            RamPressurePercent = 90,
            RamCriticalPercent = 95,
            PagesPerSecThreshold = 750,
            DiskSaturationPercent = 96,
            DiskLatencyWarningMs = 60,
            DiskLatencyHighMs = 120,
            GpuSaturationPercent = 97,
            GpuMemoryPressurePercent = 94,
            ThermalWarningCelsius = 96,
            SpikeDeltaCpuPercent = 45,
            MinSustainedSamples = 3,
            Cooldown = TimeSpan.FromSeconds(15)
        },
        MonitoringSensitivity.High => new DetectionThresholds
        {
            CpuSaturationPercent = 80,
            SingleCorePercent = 90,
            RamPressurePercent = 78,
            RamCriticalPercent = 88,
            PagesPerSecThreshold = 200,
            DiskSaturationPercent = 82,
            DiskLatencyWarningMs = 20,
            DiskLatencyHighMs = 50,
            GpuSaturationPercent = 88,
            GpuMemoryPressurePercent = 84,
            ThermalWarningCelsius = 85,
            SpikeDeltaCpuPercent = 25,
            MinSustainedSamples = 2,
            Cooldown = TimeSpan.FromSeconds(6)
        },
        _ => new DetectionThresholds()
    };
}

/// <summary>
/// Offline, explainable anomaly detection engine combining configurable thresholds,
/// rolling median baselines, duration checks, rate-of-change spikes, cooldowns, and incident merging.
/// </summary>
public sealed class LagDetectionEngine
{
    private readonly ExplanationEngine _explainer = new();

    public IReadOnlyList<IncidentRecord> AnalyzeWindow(
        IReadOnlyList<PerformanceSample> samples,
        MonitoringSensitivity sensitivity = MonitoringSensitivity.Balanced,
        IReadOnlyCollection<string>? excludedApps = null)
    {
        if (samples.Count == 0)
        {
            return [];
        }

        var thresholds = DetectionThresholds.ForSensitivity(sensitivity);
        var excluded = new HashSet<string>(excludedApps ?? [], StringComparer.OrdinalIgnoreCase);

        var candidates = new List<CandidateRun>();
        CandidateRun? active = null;

        // Track rolling history excluding gap/extreme frames for baseline computation.
        var cpuHistory = new Queue<double>(30);
        var diskHistory = new Queue<double>(30);

        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];

            if (s.IsGap)
            {
                if (s.ElapsedSincePreviousMs >= 3000)
                {
                    candidates.Add(CreateSingleSampleRun(s, i, IncidentType.SamplingFreeze, IncidentSeverity.High));
                }
                CloseActive(ref active, candidates, thresholds);
                continue;
            }

            double cpuBaseline = ComputeMedian(cpuHistory);
            double diskBaseline = ComputeMedian(diskHistory);

            var trigger = EvaluateSample(s, i, samples, cpuBaseline, diskBaseline, thresholds, excluded);

            if (trigger is not null)
            {
                if (active is not null && CanMerge(active, trigger.Value, s.TimestampUtc, thresholds.Cooldown))
                {
                    active.Extend(s, i, trigger.Value.Type, trigger.Value.Severity, trigger.Value.Reasons);
                }
                else
                {
                    CloseActive(ref active, candidates, thresholds);
                    active = new CandidateRun(s, i, trigger.Value.Type, trigger.Value.Severity, trigger.Value.Reasons);
                }
            }
            else
            {
                // Allow a 1-sample breather inside cooldown only if still elevated? Better: close cleanly after normal sample.
                CloseActive(ref active, candidates, thresholds);

                if (s.TotalCpuPercent.HasValue) PushRolling(cpuHistory, s.TotalCpuPercent.Value, 30);
                if (s.DiskActivePercent.HasValue) PushRolling(diskHistory, s.DiskActivePercent.Value, 30);
            }
        }

        CloseActive(ref active, candidates, thresholds);

        // Merge neighboring incidents within cooldown window.
        var merged = MergeNearbyRuns(candidates, thresholds.Cooldown);

        var results = new List<IncidentRecord>(merged.Count);
        foreach (var run in merged)
        {
            results.Add(BuildIncident(run, samples, excluded));
        }

        return results;
    }

    /// <summary>
    /// Selects the single most relevant recent anomaly for the Instant Replay overlay.
    /// Prefers higher severity and recency within the replay buffer.
    /// </summary>
    public IncidentRecord? FindMostRelevantIncident(
        IReadOnlyList<PerformanceSample> samples,
        MonitoringSensitivity sensitivity = MonitoringSensitivity.Balanced,
        IReadOnlyCollection<string>? excludedApps = null)
    {
        var incidents = AnalyzeWindow(samples, sensitivity, excludedApps);
        if (incidents.Count == 0)
        {
            return null;
        }

        var latestTs = samples[^1].TimestampUtc;
        return incidents
            .OrderByDescending(i =>
            {
                double agePenalty = Math.Max(0, (latestTs - i.PeakUtc).TotalSeconds) * 0.04;
                return (int)i.Severity * 10.0 - agePenalty;
            })
            .First();
    }

    private static (IncidentType Type, IncidentSeverity Severity, List<string> Reasons)? EvaluateSample(
        PerformanceSample s,
        int index,
        IReadOnlyList<PerformanceSample> allSamples,
        double cpuBaseline,
        double diskBaseline,
        DetectionThresholds t,
        HashSet<string> excluded)
    {
        var hits = new List<(IncidentType Type, IncidentSeverity Severity, string Reason)>();

        // 1. Disk saturation vs benign fast NVMe transfer
        bool diskBusy = s.DiskActivePercent is double diskPct && diskPct >= t.DiskSaturationPercent;
        bool diskLatencyHigh = s.DiskLatencyMs is double lat && lat >= t.DiskLatencyHighMs;
        bool diskLatencyWarn = s.DiskLatencyMs is double latW && latW >= t.DiskLatencyWarningMs;

        if (diskBusy && diskLatencyHigh)
        {
            hits.Add((IncidentType.DiskSaturation, IncidentSeverity.Critical,
                $"Disk active at {s.DiskActivePercent:F0}% with high latency ({s.DiskLatencyMs:F1} ms)."));
        }
        else if (diskBusy && diskLatencyWarn)
        {
            hits.Add((IncidentType.DiskSaturation, IncidentSeverity.High,
                $"Disk active at {s.DiskActivePercent:F0}% with elevated latency ({s.DiskLatencyMs:F1} ms)."));
        }
        else if (diskLatencyHigh)
        {
            hits.Add((IncidentType.HighDiskLatency, IncidentSeverity.High,
                $"Average disk transfer latency spiked to {s.DiskLatencyMs:F1} ms."));
        }
        else if (diskBusy)
        {
            // High disk active % with low latency (< warn threshold) is less severe — differentiate!
            var sev = (s.DiskQueueLength ?? 0) >= 4 ? IncidentSeverity.Medium : IncidentSeverity.Low;
            hits.Add((IncidentType.DiskSaturation, sev,
                $"Disk busy at {s.DiskActivePercent:F0}%" +
                (s.DiskLatencyMs.HasValue ? $" (latency {s.DiskLatencyMs:F1} ms)." : " (latency unavailable).")));
        }
        else if (s.DiskActivePercent is double dp && dp >= t.DiskSaturationPercent - 12 &&
                 diskBaseline > 0 && dp - diskBaseline >= 50 && diskLatencyWarn)
        {
            hits.Add((IncidentType.DiskSaturation, IncidentSeverity.Medium,
                $"Disk jumped from ~{diskBaseline:F0}% baseline to {dp:F0}% ({s.DiskLatencyMs:F1} ms latency)."));
        }

        // 2. CPU saturation & sudden spike
        if (s.TotalCpuPercent is double cpu)
        {
            if (cpu >= t.CpuSaturationPercent)
            {
                bool severe = cpu >= 96 || (s.DiskActivePercent ?? 0) >= 85;
                hits.Add((IncidentType.CpuSaturation, severe ? IncidentSeverity.High : IncidentSeverity.Medium,
                    $"Total CPU reached {cpu:F0}% (baseline ~{cpuBaseline:F0}%)."));
            }
            else if (index > 0 && !allSamples[index - 1].IsGap &&
                     allSamples[index - 1].TotalCpuPercent is double prevCpu &&
                     cpu >= 70 && cpu - Math.Max(prevCpu, cpuBaseline) >= t.SpikeDeltaCpuPercent)
            {
                hits.Add((IncidentType.SuddenProcessSpike, IncidentSeverity.Medium,
                    $"CPU surged from {prevCpu:F0}% to {cpu:F0}% in one interval."));
            }
        }

        // 3. Single-core bottleneck (high single core while total CPU stays moderate)
        if (s.MaxCoreCpuPercent is double maxCore &&
            maxCore >= t.SingleCorePercent &&
            s.TotalCpuPercent is double totalCpu &&
            totalCpu < t.CpuSaturationPercent - 10 &&
            s.LogicalProcessorCount >= 4)
        {
            hits.Add((IncidentType.SingleCoreBottleneck, IncidentSeverity.Medium,
                $"One logical core hit {maxCore:F0}% while total CPU was only {totalCpu:F0}%."));
        }

        // 4. Memory pressure vs excessive paging
        bool heavyPaging = s.PagesPerSec is double pages && pages >= t.PagesPerSecThreshold;
        bool ramHigh = s.RamUsedPercent is double ram && ram >= t.RamPressurePercent;
        bool ramCritical = s.RamUsedPercent is double ramC && ramC >= t.RamCriticalPercent;

        if (ramHigh && heavyPaging)
        {
            hits.Add((IncidentType.ExcessivePaging, ramCritical ? IncidentSeverity.Critical : IncidentSeverity.High,
                $"RAM at {s.RamUsedPercent:F0}% with heavy paging ({s.PagesPerSec:F0} pages/s)."));
        }
        else if (heavyPaging && (s.RamUsedPercent ?? 0) >= 70)
        {
            hits.Add((IncidentType.ExcessivePaging, IncidentSeverity.High,
                $"Active paging ({s.PagesPerSec:F0} pages/s) while RAM was {s.RamUsedPercent:F0}%."));
        }
        else if (ramCritical)
        {
            hits.Add((IncidentType.MemoryPressure, IncidentSeverity.Medium,
                $"Physical RAM reached {s.RamUsedPercent:F0}%" +
                (s.PagesPerSec.HasValue ? $" ({s.PagesPerSec:F0} pages/s paging)." : ".")));
        }
        else if (s.CommitUsedPercent is double commit && commit >= 92)
        {
            hits.Add((IncidentType.MemoryPressure, IncidentSeverity.Medium,
                $"Memory commit charge reached {commit:F0}% of limit."));
        }

        // 5. GPU saturation & GPU memory pressure
        if (s.GpuAvailable)
        {
            if (s.GpuTotalPercent is double gpu && gpu >= t.GpuSaturationPercent)
            {
                hits.Add((IncidentType.GpuSaturation, gpu >= 98 ? IncidentSeverity.High : IncidentSeverity.Medium,
                    $"GPU utilization reached {gpu:F0}%."));
            }

            if (s.GpuDedicatedUsedBytes is long dedUsed && s.GpuDedicatedLimitBytes is long dedLim && dedLim > 0)
            {
                double dedPct = 100.0 * dedUsed / dedLim;
                if (dedPct >= t.GpuMemoryPressurePercent)
                {
                    hits.Add((IncidentType.GpuMemoryPressure, IncidentSeverity.High,
                        $"Dedicated GPU memory reached {dedPct:F0}% ({dedUsed / 1_048_576.0:F0} MB)."));
                }
            }
            else if (s.GpuSharedUsedBytes is long shUsed && s.GpuSharedLimitBytes is long shLim && shLim > 0)
            {
                double shPct = 100.0 * shUsed / shLim;
                if (shPct >= t.GpuMemoryPressurePercent)
                {
                    hits.Add((IncidentType.GpuMemoryPressure, IncidentSeverity.Medium,
                        $"Shared GPU memory reached {shPct:F0}% ({shUsed / 1_048_576.0:F0} MB)."));
                }
            }
        }

        // 6. Optional thermal throttling signal (only when sensor data is genuinely present)
        if (s.CpuTemperatureCelsius is double temp && temp >= t.ThermalWarningCelsius)
        {
            hits.Add((IncidentType.PossibleThermalThrottling,
                temp >= t.ThermalWarningCelsius + 4 ? IncidentSeverity.High : IncidentSeverity.Medium,
                $"CPU temperature sensor reported {temp:F0} °C."));
        }

        // 7. Unresponsive foreground/visible process reported
        if (s.Processes.Any(p => !p.IsResponding && !excluded.Contains(p.Name)))
        {
            var nr = s.Processes.First(p => !p.IsResponding && !excluded.Contains(p.Name));
            hits.Add((IncidentType.AppUnresponsiveness, IncidentSeverity.High,
                $"{nr.Name} (PID {nr.Key.Pid}) was marked not responding."));
        }

        // 8. Gaming frame-time spike (only when PresentMon data present)
        if (s.FrameTimeMs is double ft && ft >= 80)
        {
            hits.Add((IncidentType.GamingFrameSpike, ft >= 120 ? IncidentSeverity.High : IncidentSeverity.Medium,
                $"Frame time spiked to {ft:F1} ms ({1000.0 / Math.Max(ft, 0.1):F0} FPS instant)."));
        }

        if (hits.Count == 0)
        {
            return null;
        }

        // Combine multiple simultaneous high-severity hits into MultiResourceContention.
        var maxSeverity = hits.Max(h => h.Severity);
        var distinctTypes = hits.Select(h => h.Type).Distinct().ToList();
        var primaryType = distinctTypes.Count >= 2 && hits.Count(h => h.Severity >= IncidentSeverity.Medium) >= 2
            ? IncidentType.MultiResourceContention
            : hits.OrderByDescending(h => h.Severity).First().Type;

        return (primaryType, maxSeverity, hits.Select(h => h.Reason).ToList());
    }

    private static bool CanMerge(CandidateRun active, (IncidentType Type, IncidentSeverity Severity, List<string> Reasons) next, DateTime ts, TimeSpan cooldown)
    {
        if (ts - active.LastTimestampUtc > cooldown)
        {
            return false;
        }

        return active.PrimaryType == next.Type ||
               active.PrimaryType == IncidentType.MultiResourceContention ||
               next.Type == IncidentType.MultiResourceContention ||
               (ts - active.LastTimestampUtc) <= TimeSpan.FromSeconds(3);
    }

    private static void CloseActive(ref CandidateRun? active, List<CandidateRun> candidates, DetectionThresholds t)
    {
        if (active is null)
        {
            return;
        }

        bool qualifies = active.Samples.Count >= t.MinSustainedSamples ||
                         active.MaxSeverity >= IncidentSeverity.High ||
                         active.PrimaryType is IncidentType.SuddenProcessSpike or IncidentType.SamplingFreeze or IncidentType.GamingFrameSpike;

        if (qualifies)
        {
            candidates.Add(active);
        }

        active = null;
    }

    private static CandidateRun CreateSingleSampleRun(PerformanceSample s, int index, IncidentType type, IncidentSeverity severity) =>
        new(s, index, type, severity, [s.GapReason ?? $"Sampling paused for {s.ElapsedSincePreviousMs / 1000.0:F1} s."]);

    private static List<CandidateRun> MergeNearbyRuns(List<CandidateRun> runs, TimeSpan cooldown)
    {
        if (runs.Count <= 1)
        {
            return runs;
        }

        var sorted = runs.OrderBy(r => r.StartTimestampUtc).ToList();
        var merged = new List<CandidateRun> { sorted[0] };

        for (int i = 1; i < sorted.Count; i++)
        {
            var prev = merged[^1];
            var cur = sorted[i];

            if (cur.StartTimestampUtc - prev.LastTimestampUtc <= cooldown)
            {
                prev.MergeFrom(cur);
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }

    private IncidentRecord BuildIncident(CandidateRun run, IReadOnlyList<PerformanceSample> fullWindow, HashSet<string> excluded)
    {
        var startUtc = run.StartTimestampUtc;
        var endUtc = run.LastTimestampUtc;
        // Pad minimum visual duration to 1 second if single sample.
        if (endUtc <= startUtc && run.Samples.Count > 0)
        {
            endUtc = startUtc.AddSeconds(Math.Max(1.0, run.Samples[0].ElapsedSincePreviousMs / 1000.0));
        }

        // Peak sample scored by weighted resource strain.
        var peakSample = run.Samples
            .Where(s => !s.IsGap)
            .OrderByDescending(ScoreSample)
            .FirstOrDefault() ?? run.Samples[0];

        // Aggregate processes by composite ProcessKey (PID + CreationTime).
        var latestKeys = fullWindow.Count > 0 && !fullWindow[^1].IsGap
            ? new HashSet<ProcessKey>(fullWindow[^1].Processes.Select(p => p.Key))
            : [];

        var procStats = new Dictionary<ProcessKey, ProcessAgg>();
        foreach (var s in run.Samples.Where(s => !s.IsGap))
        {
            foreach (var p in s.Processes)
            {
                if (excluded.Contains(p.Name))
                {
                    continue;
                }

                if (!procStats.TryGetValue(p.Key, out var agg))
                {
                    agg = new ProcessAgg(p.Key, p.Name, p.IsProtected);
                    procStats[p.Key] = agg;
                }

                agg.Add(p);
            }
        }

        var activeProcs = procStats.Values
            .Select(a => new ActiveProcessEvidence
            {
                Key = a.Key,
                Name = a.Name,
                PeakCpuPercent = a.PeakCpu,
                AvgCpuPercent = a.AvgCpu,
                PeakMemoryBytes = a.PeakMem,
                PeakIoBytesPerSec = a.PeakIo,
                PeakGpuPercent = a.PeakGpu,
                ExitedBeforeReplay = latestKeys.Count > 0 && !latestKeys.Contains(a.Key),
                IsProtected = a.IsProtected
            })
            .OrderByDescending(p => (p.PeakCpuPercent ?? 0) * 1.5 + (p.PeakIoBytesPerSec ?? 0) / 10_000_000.0 * 10.0 + (p.PeakGpuPercent ?? 0) * 1.2)
            .Take(8)
            .ToList();

        var affected = DetermineAffectedResources(run);
        var confidence = EvaluateConfidence(run, activeProcs, affected);

        // Extract replay context slice: 20s before start to 15s after end.
        var ctxStart = startUtc.AddSeconds(-20);
        var ctxEnd = endUtc.AddSeconds(15);
        var contextSlice = fullWindow.Where(s => s.TimestampUtc >= ctxStart && s.TimestampUtc <= ctxEnd).ToList();
        if (contextSlice.Count < 10)
        {
            contextSlice = fullWindow.ToList();
        }

        double? peakNetMbps = run.Samples
            .Where(s => !s.IsGap && (s.NetworkDownloadBytesPerSec.HasValue || s.NetworkUploadBytesPerSec.HasValue))
            .Select(s => ((s.NetworkDownloadBytesPerSec ?? 0) + (s.NetworkUploadBytesPerSec ?? 0)) * 8.0 / 1_000_000.0)
            .DefaultIfEmpty()
            .Max();
        if (peakNetMbps == 0 && !run.Samples.Any(s => s.NetworkDownloadBytesPerSec.HasValue))
        {
            peakNetMbps = null;
        }

        var draft = new IncidentRecord
        {
            StartedUtc = startUtc,
            EndedUtc = endUtc,
            PeakUtc = peakSample.TimestampUtc,
            Severity = run.MaxSeverity,
            Type = run.PrimaryType,
            Confidence = confidence,
            Title = "",
            Summary = "",
            WhatHappened = "",
            PossibleCause = "",
            RecommendedAction = "",
            AffectedResources = affected,
            SupportingEvidence = run.Reasons.Distinct().Take(6).ToList(),
            ActiveProcesses = activeProcs,
            PeakCpuPercent = MaxNullable(run.Samples.Select(s => s.TotalCpuPercent)),
            PeakMaxCorePercent = MaxNullable(run.Samples.Select(s => s.MaxCoreCpuPercent)),
            PeakRamPercent = MaxNullable(run.Samples.Select(s => s.RamUsedPercent)),
            PeakPagesPerSec = MaxNullable(run.Samples.Select(s => s.PagesPerSec)),
            PeakDiskActivePercent = MaxNullable(run.Samples.Select(s => s.DiskActivePercent)),
            PeakDiskLatencyMs = MaxNullable(run.Samples.Select(s => s.DiskLatencyMs)),
            PeakGpuPercent = MaxNullable(run.Samples.Select(s => s.GpuTotalPercent)),
            PeakNetworkMbps = peakNetMbps,
            PeakFrameTimeMs = MaxNullable(run.Samples.Select(s => s.FrameTimeMs)),
            FingerprintKey = BuildFingerprintKey(run.PrimaryType, activeProcs.FirstOrDefault()?.Name),
            ReplaySamples = contextSlice
        };

        return _explainer.Enrich(draft);
    }

    private static ConfidenceLevel EvaluateConfidence(
        CandidateRun run,
        IReadOnlyList<ActiveProcessEvidence> procs,
        IReadOnlyList<string> affected)
    {
        if (run.PrimaryType == IncidentType.SamplingFreeze)
        {
            return ConfidenceLevel.Low;
        }

        var top = procs.FirstOrDefault();
        bool hasClearCpuCulprit = top?.PeakCpuPercent is double c && c >= 40;
        bool hasClearIoCulprit = top?.PeakIoBytesPerSec is double io && io >= 15_000_000;
        bool hasDiskLatencyEvidence = run.Samples.Any(s => s.DiskLatencyMs is >= 35);
        bool hasMultipleSignals = affected.Count >= 2 || run.Samples.Count >= 3;

        if (run.PrimaryType == IncidentType.CpuSaturation && hasClearCpuCulprit && run.Samples.Count >= 2)
        {
            return ConfidenceLevel.High;
        }

        if (run.PrimaryType == IncidentType.DiskSaturation && hasDiskLatencyEvidence && hasClearIoCulprit)
        {
            // Remember: process I/O includes cached I/O, so require substantial IO + latency.
            return ConfidenceLevel.High;
        }

        if (run.PrimaryType == IncidentType.ExcessivePaging && run.Samples.Any(s => (s.PagesPerSec ?? 0) >= 400))
        {
            return ConfidenceLevel.High;
        }

        if (run.PrimaryType == IncidentType.GamingFrameSpike && hasMultipleSignals)
        {
            return ConfidenceLevel.Medium;
        }

        if (top is null || top.IsProtected || run.Samples.Count == 1)
        {
            return ConfidenceLevel.Low;
        }

        return hasMultipleSignals || hasClearCpuCulprit || hasClearIoCulprit
            ? ConfidenceLevel.Medium
            : ConfidenceLevel.Low;
    }

    private static List<string> DetermineAffectedResources(CandidateRun run)
    {
        var list = new List<string>();
        if (run.Samples.Any(s => (s.TotalCpuPercent ?? 0) >= 80 || (s.MaxCoreCpuPercent ?? 0) >= 92))
            list.Add("CPU");
        if (run.Samples.Any(s => (s.RamUsedPercent ?? 0) >= 82 || (s.PagesPerSec ?? 0) >= 300))
            list.Add("Memory");
        if (run.Samples.Any(s => (s.DiskActivePercent ?? 0) >= 80 || (s.DiskLatencyMs ?? 0) >= 30))
            list.Add("Disk");
        if (run.Samples.Any(s => (s.GpuTotalPercent ?? 0) >= 85))
            list.Add("GPU");
        if (run.Samples.Any(s => (s.FrameTimeMs ?? 0) >= 60))
            list.Add("Frame Time");
        if (run.Samples.Any(s => (s.CpuTemperatureCelsius ?? 0) >= 85))
            list.Add("Thermal");
        if (list.Count == 0 && run.PrimaryType == IncidentType.SamplingFreeze)
            list.Add("System Responsiveness");
        return list;
    }

    private static string BuildFingerprintKey(IncidentType type, string? primaryProcess)
    {
        string normalizedProc = string.IsNullOrWhiteSpace(primaryProcess)
            ? "unknown"
            : primaryProcess.Trim().ToLowerInvariant();
        return $"{type}:{normalizedProc}";
    }

    private static double ScoreSample(PerformanceSample s)
    {
        double cpu = s.TotalCpuPercent ?? 0;
        double ram = s.RamUsedPercent ?? 0;
        double disk = s.DiskActivePercent ?? 0;
        double latBoost = Math.Min(50, (s.DiskLatencyMs ?? 0) * 0.5);
        double gpu = s.GpuTotalPercent ?? 0;
        double ftBoost = s.FrameTimeMs is double ft && ft > 40 ? Math.Min(80, ft * 0.4) : 0;
        return cpu * 0.9 + disk * 1.1 + latBoost + ram * 0.4 + gpu * 0.6 + ftBoost;
    }

    private static double? MaxNullable(IEnumerable<double?> values)
    {
        double? max = null;
        foreach (var v in values)
        {
            if (v.HasValue && (!max.HasValue || v.Value > max.Value))
            {
                max = v.Value;
            }
        }
        return max;
    }

    private static void PushRolling(Queue<double> q, double val, int max)
    {
        if (q.Count >= max) q.Dequeue();
        q.Enqueue(val);
    }

    private static double ComputeMedian(Queue<double> values)
    {
        if (values.Count == 0) return 0;
        var arr = values.ToArray();
        Array.Sort(arr);
        int mid = arr.Length / 2;
        return arr.Length % 2 == 0 ? (arr[mid - 1] + arr[mid]) / 2.0 : arr[mid];
    }

    private sealed class CandidateRun
    {
        public DateTime StartTimestampUtc { get; private set; }
        public DateTime LastTimestampUtc { get; private set; }
        public IncidentType PrimaryType { get; private set; }
        public IncidentSeverity MaxSeverity { get; private set; }
        public List<PerformanceSample> Samples { get; } = [];
        public List<string> Reasons { get; } = [];

        public CandidateRun(PerformanceSample first, int _, IncidentType type, IncidentSeverity sev, IEnumerable<string> reasons)
        {
            StartTimestampUtc = first.TimestampUtc;
            LastTimestampUtc = first.TimestampUtc;
            PrimaryType = type;
            MaxSeverity = sev;
            Samples.Add(first);
            Reasons.AddRange(reasons);
        }

        public void Extend(PerformanceSample s, int _, IncidentType type, IncidentSeverity sev, IEnumerable<string> reasons)
        {
            LastTimestampUtc = s.TimestampUtc;
            if (sev > MaxSeverity) MaxSeverity = sev;
            if (type != PrimaryType && PrimaryType != IncidentType.MultiResourceContention && type != IncidentType.Unknown)
            {
                PrimaryType = IncidentType.MultiResourceContention;
            }
            Samples.Add(s);
            Reasons.AddRange(reasons);
        }

        public void MergeFrom(CandidateRun other)
        {
            if (other.StartTimestampUtc < StartTimestampUtc) StartTimestampUtc = other.StartTimestampUtc;
            if (other.LastTimestampUtc > LastTimestampUtc) LastTimestampUtc = other.LastTimestampUtc;
            if (other.MaxSeverity > MaxSeverity) MaxSeverity = other.MaxSeverity;
            if (other.PrimaryType != PrimaryType) PrimaryType = IncidentType.MultiResourceContention;
            Samples.AddRange(other.Samples);
            Reasons.AddRange(other.Reasons);
        }
    }

    private sealed class ProcessAgg(ProcessKey key, string name, bool isProtected)
    {
        public ProcessKey Key { get; } = key;
        public string Name { get; } = name;
        public bool IsProtected { get; } = isProtected;
        private double _cpuSum;
        private int _cpuCount;
        public double? PeakCpu { get; private set; }
        public double? AvgCpu => _cpuCount > 0 ? _cpuSum / _cpuCount : null;
        public long? PeakMem { get; private set; }
        public double? PeakIo { get; private set; }
        public double? PeakGpu { get; private set; }

        public void Add(ProcessSnapshot p)
        {
            if (p.CpuPercent is double c)
            {
                _cpuSum += c;
                _cpuCount++;
                if (!PeakCpu.HasValue || c > PeakCpu.Value) PeakCpu = c;
            }

            long? mem = p.WorkingSetBytes ?? p.PrivateBytes;
            if (mem.HasValue && (!PeakMem.HasValue || mem.Value > PeakMem.Value)) PeakMem = mem.Value;

            if (p.TotalIoBytesPerSec is double io && (!PeakIo.HasValue || io > PeakIo.Value)) PeakIo = io;
            if (p.GpuPercent is double g && (!PeakGpu.HasValue || g > PeakGpu.Value)) PeakGpu = g;
        }
    }
}
