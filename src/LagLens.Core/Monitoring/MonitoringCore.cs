using System.Diagnostics;
using LagLens.Core.Buffers;
using LagLens.Core.Diagnostics;
using LagLens.Core.Models;

namespace LagLens.Core.Monitoring;

public interface IMetricsCollector : IDisposable
{
    bool GpuSupported { get; }
    bool ThermalSupported { get; }
    string CollectorStatus { get; }
    PerformanceSample Collect(double elapsedMs, bool enableThermalProbe);
}

/// <summary>
/// Tracks monotonic intervals and detects sleep/resume or severe freeze gaps so LagLens
/// never fabricates missing samples or relies solely on mutable wall-clock time.
/// </summary>
public sealed class SampleGapTracker
{
    private long _lastMonotonicTicks;
    private DateTime _lastWallUtc;
    private bool _hasPrevious;

    public (bool ShouldInsertGap, double ElapsedMs, string? Reason) RecordTick(
        long monotonicTicks,
        DateTime wallUtc,
        int expectedIntervalMs,
        bool systemResumedFlag)
    {
        if (!_hasPrevious)
        {
            _lastMonotonicTicks = monotonicTicks;
            _lastWallUtc = wallUtc;
            _hasPrevious = true;
            return (false, expectedIntervalMs, null);
        }

        double elapsedMonoMs = (monotonicTicks - _lastMonotonicTicks) * 1000.0 / Stopwatch.Frequency;
        double elapsedWallMs = (wallUtc - _lastWallUtc).TotalMilliseconds;

        _lastMonotonicTicks = monotonicTicks;
        _lastWallUtc = wallUtc;

        if (elapsedMonoMs < 0)
        {
            elapsedMonoMs = expectedIntervalMs;
        }

        if (systemResumedFlag)
        {
            return (true, Math.Max(elapsedMonoMs, elapsedWallMs), "System resumed from sleep/hibernate");
        }

        if (Math.Abs(elapsedWallMs - elapsedMonoMs) > 10_000)
        {
            return (true, elapsedMonoMs, "System clock adjustment detected");
        }

        double gapThresholdMs = Math.Max(2200, expectedIntervalMs * 2.2);
        if (elapsedMonoMs >= gapThresholdMs)
        {
            return (true, elapsedMonoMs, $"Delayed sample ({elapsedMonoMs / 1000.0:F1} s gap)");
        }

        return (false, elapsedMonoMs, null);
    }

    public void Reset() => _hasPrevious = false;
}

/// <summary>
/// Background monitoring engine isolating telemetry collection from the WPF UI thread.
/// Maintains a fixed-size RingBuffer and continuously feeds MemoryLeakWatcher and live incidents.
/// </summary>
public sealed class MonitoringEngine : IDisposable
{
    private readonly IMetricsCollector _collector;
    private readonly RingBuffer<PerformanceSample> _buffer;
    private readonly SampleGapTracker _gapTracker = new();
    private readonly LagDetectionEngine _detectionEngine = new();
    private readonly MemoryLeakWatcher _leakWatcher = new();
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private volatile bool _isPaused;
    private volatile bool _systemResumed;
    private int _intervalMs;
    private int _historyDurationSeconds;
    private bool _batterySaverMode;
    private bool _enableThermalProbe;
    private MonitoringSensitivity _sensitivity;
    private List<string> _excludedApps = [];
    private double? _latestFrameTimeMs;
    private double? _latestInstantFps;
    private DateTime _latestFrameUtc;

    public event Action<PerformanceSample>? SampleCollected;
    public event Action<IncidentRecord>? IncidentDetected;

    private DateTime _lastAutoIncidentUtc = DateTime.MinValue;
    private DateTime _lastRollupUtc = DateTime.UtcNow;
    private readonly List<PerformanceSample> _rollupWindow = new(64);
    public event Action<DailyStatsRecord>? AggregateRollupReady;

    public MonitoringEngine(IMetricsCollector collector, AppSettings settings)
    {
        _collector = collector;
        _historyDurationSeconds = NormalizeDuration(settings.HistoryDurationSeconds);
        _intervalMs = NormalizeInterval(settings.SamplingIntervalMs, settings.HighResolutionMode);
        _batterySaverMode = settings.BatterySaverMode;
        _enableThermalProbe = settings.EnableOptionalThermalProbe;
        _sensitivity = settings.Sensitivity;
        _excludedApps = [.. settings.ExcludedApplications];

        _buffer = new RingBuffer<PerformanceSample>(ComputeCapacity(_historyDurationSeconds, _intervalMs));
    }

    public bool IsRunning => _workerTask is { IsCompleted: false };
    public bool IsPaused => _isPaused;
    public int BufferCount => _buffer.Count;
    public int BufferCapacity => _buffer.Capacity;
    public int EffectiveIntervalMs => _intervalMs;
    public int HistoryDurationSeconds => _historyDurationSeconds;

    public void ApplySettings(AppSettings settings)
    {
        lock (_stateLock)
        {
            _historyDurationSeconds = NormalizeDuration(settings.HistoryDurationSeconds);
            _intervalMs = NormalizeInterval(settings.SamplingIntervalMs, settings.HighResolutionMode);
            _batterySaverMode = settings.BatterySaverMode;
            _enableThermalProbe = settings.EnableOptionalThermalProbe;
            _sensitivity = settings.Sensitivity;
            _excludedApps = [.. settings.ExcludedApplications];
            _buffer.Resize(ComputeCapacity(_historyDurationSeconds, _intervalMs));
        }
    }

    public void Start()
    {
        if (IsRunning) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _workerTask = Task.Factory.StartNew(
            () => RunLoopAsync(token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        if (!paused)
        {
            _gapTracker.Reset();
        }
    }

    public void NotifySystemResumed() => _systemResumed = true;

    public void PushLiveFrameMetric(double frameTimeMs, DateTime timestampUtc)
    {
        if (frameTimeMs > 0 && double.IsFinite(frameTimeMs))
        {
            lock (_stateLock)
            {
                _latestFrameTimeMs = frameTimeMs;
                _latestInstantFps = 1000.0 / frameTimeMs;
                _latestFrameUtc = timestampUtc;
            }
        }
    }

    /// <summary>
    /// Returns an immutable snapshot copy of the rolling buffer without halting monitoring.
    /// </summary>
    public PerformanceSample[] CaptureSnapshot() => _buffer.Snapshot();

    public PerformanceSample? GetLatestSample() =>
        _buffer.TryGetLatest(out var latest) ? latest : null;

    public IncidentRecord? AnalyzeRecentSnapshot(PerformanceSample[] snapshot) =>
        _detectionEngine.FindMostRelevantIncident(snapshot, _sensitivity, _excludedApps);

    public IReadOnlyList<IncidentRecord> AnalyzeAllIncidents(PerformanceSample[] snapshot) =>
        _detectionEngine.AnalyzeWindow(snapshot, _sensitivity, _excludedApps);

    public IReadOnlyList<MemoryLeakAlert> GetMemoryLeakAlerts() => _leakWatcher.GetAlerts();

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // Warm-up tick initializes delta counters (CPU/Disk/Net) without alerting.
        try
        {
            _collector.Collect(1000, false);
        }
        catch
        {
            // Collector handles transient counter init failures internally.
        }

        while (!ct.IsCancellationRequested)
        {
            int targetInterval = _intervalMs;
            try
            {
                await Task.Delay(targetInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_isPaused)
            {
                continue;
            }

            try
            {
                long monoTicks = Stopwatch.GetTimestamp();
                DateTime wallUtc = DateTime.UtcNow;
                bool resumed = _systemResumed;
                _systemResumed = false;

                var (insertGap, elapsedMs, gapReason) =
                    _gapTracker.RecordTick(monoTicks, wallUtc, targetInterval, resumed);

                if (insertGap && gapReason is not null)
                {
                    var gap = PerformanceSample.CreateGap(wallUtc, monoTicks, elapsedMs, gapReason);
                    _buffer.Push(gap);
                    SampleCollected?.Invoke(gap);
                }

                // Battery saver: stretch interval slightly when running on battery (2x up to 2000ms).
                var sw = Stopwatch.StartNew();
                var sample = _collector.Collect(Math.Max(100, elapsedMs), _enableThermalProbe);
                sw.Stop();

                // Attach real PresentMon frame metric if fresh (<2s old).
                double? ft = null, fps = null;
                lock (_stateLock)
                {
                    if (_latestFrameTimeMs.HasValue && (wallUtc - _latestFrameUtc).TotalSeconds <= 2.0)
                    {
                        ft = _latestFrameTimeMs;
                        fps = _latestInstantFps;
                    }
                }

                var enriched = sample with
                {
                    TimestampUtc = wallUtc,
                    MonotonicTimestampTicks = monoTicks,
                    ElapsedSincePreviousMs = elapsedMs,
                    FrameTimeMs = ft ?? sample.FrameTimeMs,
                    InstantFps = fps ?? sample.InstantFps,
                    Self = sample.Self is not null
                        ? sample.Self with
                        {
                            LastCollectionDurationMs = sw.Elapsed.TotalMilliseconds,
                            SamplingOverheadPercent = Math.Min(100, sw.Elapsed.TotalMilliseconds / Math.Max(100, targetInterval) * 100.0)
                        }
                        : null
                };

                _buffer.Push(enriched);
                _leakWatcher.Observe(enriched);
                SampleCollected?.Invoke(enriched);

                // Periodic 60s lightweight aggregate rollup.
                _rollupWindow.Add(enriched);
                if ((wallUtc - _lastRollupUtc).TotalSeconds >= 60 && _rollupWindow.Count > 0)
                {
                    EmitRollup(wallUtc);
                }

                // Automatic anomaly scan every tick with cooldown to avoid spam.
                if ((wallUtc - _lastAutoIncidentUtc).TotalSeconds >= 12)
                {
                    var tail = _buffer.Snapshot();
                    if (tail.Length >= 4)
                    {
                        var recentSlice = tail.Length > 35 ? tail[^35..] : tail;
                        var detected = _detectionEngine.FindMostRelevantIncident(recentSlice, _sensitivity, _excludedApps);
                        if (detected is not null &&
                            detected.Severity >= IncidentSeverity.Medium &&
                            (wallUtc - detected.EndedUtc).TotalSeconds <= 6 &&
                            detected.StartedUtc > _lastAutoIncidentUtc)
                        {
                            _lastAutoIncidentUtc = detected.EndedUtc;
                            IncidentDetected?.Invoke(detected);
                        }
                    }
                }

                // Battery saver adaptive extra sleep when on battery.
                if (_batterySaverMode && enriched.IsOnAcPower == false && targetInterval < 2000)
                {
                    try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep monitoring alive on transient OS counter hiccups.
            }
        }
    }

    private void EmitRollup(DateTime nowUtc)
    {
        var valid = _rollupWindow.Where(s => !s.IsGap).ToList();
        double elapsedSec = (nowUtc - _lastRollupUtc).TotalSeconds;
        _lastRollupUtc = nowUtc;
        _rollupWindow.Clear();

        if (valid.Count == 0)
        {
            return;
        }

        var rollup = new DailyStatsRecord
        {
            DayUtc = nowUtc.ToString("yyyy-MM-dd"),
            MonitoredSeconds = Math.Clamp(elapsedSec, 0, 120),
            SampleCount = valid.Count,
            AvgCpuPercent = valid.Where(s => s.TotalCpuPercent.HasValue).Select(s => s.TotalCpuPercent!.Value).DefaultIfEmpty(0).Average(),
            PeakCpuPercent = valid.Where(s => s.TotalCpuPercent.HasValue).Select(s => s.TotalCpuPercent!.Value).DefaultIfEmpty(0).Max(),
            AvgRamPercent = valid.Where(s => s.RamUsedPercent.HasValue).Select(s => s.RamUsedPercent!.Value).DefaultIfEmpty(0).Average(),
            PeakRamPercent = valid.Where(s => s.RamUsedPercent.HasValue).Select(s => s.RamUsedPercent!.Value).DefaultIfEmpty(0).Max(),
            AvgDiskActivePercent = valid.Where(s => s.DiskActivePercent.HasValue).Select(s => s.DiskActivePercent!.Value).DefaultIfEmpty(0).Average(),
            PeakDiskLatencyMs = valid.Where(s => s.DiskLatencyMs.HasValue).Select(s => s.DiskLatencyMs!.Value).DefaultIfEmpty(0).Max(),
            AvgGpuPercent = valid.Where(s => s.GpuTotalPercent.HasValue).Select(s => s.GpuTotalPercent!.Value).DefaultIfEmpty(0).Average(),
            PeakGpuPercent = valid.Where(s => s.GpuTotalPercent.HasValue).Select(s => s.GpuTotalPercent!.Value).DefaultIfEmpty(0).Max()
        };

        AggregateRollupReady?.Invoke(rollup);
    }

    public static int NormalizeDuration(int seconds) => seconds switch
    {
        <= 30 => 30,
        <= 60 => 60,
        <= 120 => 120,
        _ => 300
    };

    public static int NormalizeInterval(int intervalMs, bool highRes)
    {
        if (highRes)
        {
            return Math.Clamp(intervalMs, 250, 500);
        }
        return Math.Clamp(intervalMs, 500, 2000);
    }

    private static int ComputeCapacity(int durationSeconds, int intervalMs) =>
        Math.Clamp((int)Math.Ceiling(durationSeconds * 1000.0 / Math.Max(250, intervalMs)) + 5, 30, 1500);

    public void Dispose()
    {
        try
        {
            _cts?.Cancel();
            _workerTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore cancellation/wait exceptions during shutdown.
        }
        finally
        {
            _cts?.Dispose();
            _collector.Dispose();
        }
    }
}
