using System.Globalization;
using LagLens.Core.Models;

namespace LagLens.Core.Gaming;

/// <summary>
/// Parses Intel PresentMon v1 (--v1_metrics: MsBetweenPresents) and v2 (FrameTime) CSV rows
/// emitted to stdout or files without ever fabricating FPS from CPU/GPU utilization.
/// </summary>
public sealed class FrameSampleParser
{
    private string[]? _headers;
    private int _colApp = -1;
    private int _colPid = -1;
    private int _colRuntime = -1;
    private int _colFrameTime = -1;
    private int _colMsBetweenPresents = -1;
    private int _colCpuBusy = -1;
    private int _colCpuWait = -1;
    private int _colGpuBusy = -1;
    private int _colDisplayLatency = -1;

    public bool HasHeader => _headers is not null;

    public void Reset()
    {
        _headers = null;
        _colApp = _colPid = _colRuntime = _colFrameTime = _colMsBetweenPresents =
            _colCpuBusy = _colCpuWait = _colGpuBusy = _colDisplayLatency = -1;
    }

    public bool TryParseLine(string line, DateTime timestampUtc, out string appName, out int pid, out FrameSample? sample)
    {
        appName = string.Empty;
        pid = 0;
        sample = null;

        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var fields = SplitCsvLine(line);
        if (_headers is null)
        {
            if (fields.Any(f => f.Equals("Application", StringComparison.OrdinalIgnoreCase)) &&
                fields.Any(f => f.Equals("ProcessID", StringComparison.OrdinalIgnoreCase)))
            {
                _headers = fields;
                _colApp = IndexOf("Application");
                _colPid = IndexOf("ProcessID");
                _colRuntime = IndexOf("Runtime");
                _colFrameTime = IndexOf("FrameTime");
                _colMsBetweenPresents = IndexOf("MsBetweenPresents");
                _colCpuBusy = IndexOf("CPUBusy");
                _colCpuWait = IndexOf("CPUWait");
                _colGpuBusy = IndexOf("GPUBusy");
                _colDisplayLatency = IndexOf("MsUntilDisplayed");
                if (_colDisplayLatency < 0) _colDisplayLatency = IndexOf("ClickToPhotonLatency");
            }
            return false;
        }

        if (_colApp < 0 || _colApp >= fields.Length)
        {
            return false;
        }

        appName = fields[_colApp].Trim();
        if (_colPid >= 0 && _colPid < fields.Length)
        {
            int.TryParse(fields[_colPid], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
        }

        double? ft = ReadDouble(fields, _colFrameTime) ?? ReadDouble(fields, _colMsBetweenPresents);
        if (ft is null or <= 0 or > 10_000)
        {
            return false;
        }

        sample = new FrameSample
        {
            TimestampUtc = timestampUtc,
            FrameTimeMs = ft.Value,
            CpuBusyMs = ReadDouble(fields, _colCpuBusy),
            CpuWaitMs = ReadDouble(fields, _colCpuWait),
            GpuBusyMs = ReadDouble(fields, _colGpuBusy),
            DisplayLatencyMs = ReadDouble(fields, _colDisplayLatency),
            Runtime = _colRuntime >= 0 && _colRuntime < fields.Length ? fields[_colRuntime].Trim() : null
        };

        return true;
    }

    private int IndexOf(string name)
    {
        if (_headers is null) return -1;
        for (int i = 0; i < _headers.Length; i++)
        {
            if (_headers[i].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static double? ReadDouble(string[] fields, int idx)
    {
        if (idx < 0 || idx >= fields.Length) return null;
        string s = fields[idx].Trim();
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
            double.IsFinite(v))
        {
            return v;
        }
        return null;
    }

    private static string[] SplitCsvLine(string line)
    {
        var result = new List<string>(20);
        int start = 0;
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(line[start..i].Trim('"', ' '));
                start = i + 1;
            }
        }
        result.Add(line[start..].Trim('"', ' '));
        return [.. result];
    }
}

/// <summary>
/// Computes accurate FPS percentiles (Avg, 1% low, 0.1% low when enough samples exist),
/// frame-time consistency, and correlates stutters against real system telemetry.
/// </summary>
public static class GamingMetricsCalculator
{
    public const int MinSamplesForPointOnePercent = 1000;
    public const int MinSamplesForOnePercent = 100;

    public static GamingSessionRecord BuildSessionSummary(
        string processName,
        DateTime startedUtc,
        DateTime endedUtc,
        string captureSource,
        IReadOnlyList<FrameSample> frames,
        IReadOnlyList<PerformanceSample> systemSamples)
    {
        if (frames.Count == 0)
        {
            return new GamingSessionRecord
            {
                ProcessName = processName,
                StartedUtc = startedUtc,
                EndedUtc = endedUtc,
                CaptureSource = captureSource,
                Summary = "No frame-time samples were captured during this session."
            };
        }

        double totalMs = frames.Sum(f => f.FrameTimeMs);
        double avgFrameMs = totalMs / frames.Count;
        double avgFps = avgFrameMs > 0 ? 1000.0 / avgFrameMs : 0;

        var sortedDesc = frames.Select(f => f.FrameTimeMs).OrderByDescending(x => x).ToArray();
        double? onePctLowFps = frames.Count >= MinSamplesForOnePercent
            ? ComputePercentileLowFps(sortedDesc, 0.01)
            : null;
        double? pointOneLowFps = frames.Count >= MinSamplesForPointOnePercent
            ? ComputePercentileLowFps(sortedDesc, 0.001)
            : null;

        double variance = frames.Sum(f => Math.Pow(f.FrameTimeMs - avgFrameMs, 2)) / frames.Count;
        double stdDev = Math.Sqrt(variance);
        double consistency = avgFrameMs > 0 ? Math.Clamp(100.0 - (stdDev / avgFrameMs * 100.0), 0, 100) : 0;

        // Detect microstutters (> 2x rolling baseline & >= 25ms) and major stutters (> 3.5x & >= 60ms)
        var stutters = CorrelateStutters(frames, systemSamples, processName);
        int micro = stutters.Count(s => !s.IsMajor);
        int major = stutters.Count(s => s.IsMajor);

        var sessionSys = systemSamples.Where(s => !s.IsGap && s.TimestampUtc >= startedUtc && s.TimestampUtc <= endedUtc).ToList();

        double? avgCpu = AvgNullable(sessionSys.Select(s => s.TotalCpuPercent));
        double? avgGpu = AvgNullable(sessionSys.Select(s => s.GpuTotalPercent));
        double? avgRam = AvgNullable(sessionSys.Select(s => s.RamUsedPercent));
        double? avgSharedMb = AvgNullable(sessionSys.Select(s => s.GpuSharedUsedBytes.HasValue ? s.GpuSharedUsedBytes.Value / 1_048_576.0 : (double?)null));

        string summary = $"{processName}: {avgFps:F1} FPS avg" +
                         (onePctLowFps.HasValue ? $", {onePctLowFps:F1} FPS 1% low" : " (1% low needs ≥100 frames)") +
                         (pointOneLowFps.HasValue ? $", {pointOneLowFps:F1} FPS 0.1% low" : string.Empty) +
                         $". {micro} microstutter(s), {major} major stutter(s).";

        // Downsample stored frames if very large (> 6000) to keep SQLite small while retaining spikes.
        var storedFrames = frames.Count <= 6000 ? frames.ToList() : DownsampleKeepPeaks(frames, 6000);

        return new GamingSessionRecord
        {
            ProcessName = processName,
            StartedUtc = startedUtc,
            EndedUtc = endedUtc,
            CaptureSource = captureSource,
            FrameCount = frames.Count,
            AverageFps = avgFps,
            OnePercentLowFps = onePctLowFps,
            PointOnePercentLowFps = pointOneLowFps,
            FrameTimeStdDevMs = stdDev,
            FrameTimeConsistencyPercent = consistency,
            MicrostutterCount = micro,
            MajorStutterCount = major,
            AvgCpuPercent = avgCpu,
            AvgGpuPercent = avgGpu,
            AvgRamPercent = avgRam,
            AvgSharedGpuMemMb = avgSharedMb,
            Summary = summary,
            Stutters = stutters,
            FrameSamples = storedFrames
        };
    }

    public static IReadOnlyList<StutterEvent> CorrelateStutters(
        IReadOnlyList<FrameSample> frames,
        IReadOnlyList<PerformanceSample> systemSamples,
        string gameProcessName)
    {
        var results = new List<StutterEvent>();
        if (frames.Count < 10)
        {
            return results;
        }

        var rolling = new Queue<double>(60);
        DateTime lastStutterUtc = DateTime.MinValue;

        foreach (var f in frames)
        {
            if (rolling.Count >= 10)
            {
                double baseline = Median(rolling);
                bool isMajor = f.FrameTimeMs >= Math.Max(60.0, baseline * 3.5);
                bool isMicro = !isMajor && f.FrameTimeMs >= Math.Max(28.0, baseline * 2.1);

                if ((isMajor || isMicro) && (f.TimestampUtc - lastStutterUtc).TotalMilliseconds >= 500)
                {
                    lastStutterUtc = f.TimestampUtc;
                    var nearest = FindNearestSystemSample(systemSamples, f.TimestampUtc);

                    string? bgProc = nearest?.Processes
                        .Where(p => !p.Name.Equals(gameProcessName, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(p => (p.TotalIoBytesPerSec ?? 0) / 10_000_000.0 + (p.CpuPercent ?? 0))
                        .FirstOrDefault()?.Name;

                    string explanation = $"Your frame time increased from {baseline:F0} ms to {f.FrameTimeMs:F0} ms.";
                    var clues = new List<string>();
                    if (nearest?.DiskActivePercent is >= 85) clues.Add($"disk activity reached {nearest.DiskActivePercent:F0}%");
                    if (nearest?.DiskLatencyMs is >= 30) clues.Add($"disk latency hit {nearest.DiskLatencyMs:F0} ms");
                    if (nearest?.TotalCpuPercent is >= 90) clues.Add($"CPU load reached {nearest.TotalCpuPercent:F0}%");
                    if (nearest?.GpuTotalPercent is >= 96) clues.Add($"GPU load hit {nearest.GpuTotalPercent:F0}%");
                    if (bgProc is not null && (nearest?.Processes.FirstOrDefault(p => p.Name == bgProc)?.TotalIoBytesPerSec >= 10_000_000 ||
                                               nearest?.Processes.FirstOrDefault(p => p.Name == bgProc)?.CpuPercent >= 15))
                    {
                        clues.Add($"{bgProc} was active in the background");
                    }

                    if (clues.Count > 0)
                    {
                        explanation += " During the same interval, " + string.Join(" and ", clues) + ".";
                    }
                    else
                    {
                        explanation += " No obvious background CPU/disk spike overlapped — this may be in-game shader compilation, engine loading, or GPU/CPU pacing.";
                    }

                    results.Add(new StutterEvent
                    {
                        TimestampUtc = f.TimestampUtc,
                        BaselineFrameTimeMs = baseline,
                        SpikeFrameTimeMs = f.FrameTimeMs,
                        IsMajor = isMajor,
                        SystemCpuPercent = nearest?.TotalCpuPercent,
                        SystemGpuPercent = nearest?.GpuTotalPercent,
                        SystemDiskPercent = nearest?.DiskActivePercent,
                        SystemDiskLatencyMs = nearest?.DiskLatencyMs,
                        CorrelatedProcess = bgProc,
                        Explanation = explanation
                    });
                }
            }

            if (rolling.Count >= 60) rolling.Dequeue();
            rolling.Enqueue(f.FrameTimeMs);
        }

        return results;
    }

    private static double ComputePercentileLowFps(double[] sortedDescMs, double fraction)
    {
        int worstCount = Math.Max(1, (int)Math.Ceiling(sortedDescMs.Length * fraction));
        double avgWorstMs = sortedDescMs.Take(worstCount).Average();
        return avgWorstMs > 0 ? 1000.0 / avgWorstMs : 0;
    }

    private static PerformanceSample? FindNearestSystemSample(IReadOnlyList<PerformanceSample> samples, DateTime ts)
    {
        PerformanceSample? best = null;
        double bestDiff = 2.0; // Within 2 seconds
        foreach (var s in samples)
        {
            if (s.IsGap) continue;
            double diff = Math.Abs((s.TimestampUtc - ts).TotalSeconds);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = s;
            }
        }
        return best;
    }

    private static double Median(Queue<double> q)
    {
        var arr = q.ToArray();
        Array.Sort(arr);
        int mid = arr.Length / 2;
        return arr.Length % 2 == 0 ? (arr[mid - 1] + arr[mid]) / 2.0 : arr[mid];
    }

    private static double? AvgNullable(IEnumerable<double?> values)
    {
        double sum = 0;
        int n = 0;
        foreach (var v in values) { if (v.HasValue) { sum += v.Value; n++; } }
        return n > 0 ? sum / n : null;
    }

    private static List<FrameSample> DownsampleKeepPeaks(IReadOnlyList<FrameSample> frames, int target)
    {
        int bucketSize = Math.Max(1, frames.Count / target);
        var outList = new List<FrameSample>(target + 1);
        for (int i = 0; i < frames.Count; i += bucketSize)
        {
            int end = Math.Min(frames.Count, i + bucketSize);
            var peak = frames[i];
            for (int j = i + 1; j < end; j++)
            {
                if (frames[j].FrameTimeMs > peak.FrameTimeMs)
                {
                    peak = frames[j];
                }
            }
            outList.Add(peak);
        }
        return outList;
    }
}
