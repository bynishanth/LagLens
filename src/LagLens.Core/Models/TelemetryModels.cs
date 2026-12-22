namespace LagLens.Core.Models;

/// <summary>
/// Stable composite identity preventing PID reuse from corrupting historical process attribution.
/// </summary>
public readonly record struct ProcessKey(int Pid, long CreationTimeFileTime)
{
    public bool HasCreationTime => CreationTimeFileTime > 0;

    public override string ToString() =>
        HasCreationTime ? $"{Pid}:{CreationTimeFileTime}" : $"{Pid}:unknown";
}

/// <summary>
/// Immutable per-process metrics captured at a single sampling tick.
/// Unavailable values remain null (never coerced to zero).
/// </summary>
public sealed record ProcessSnapshot
{
    public required ProcessKey Key { get; init; }
    public required string Name { get; init; }
    public string? ExecutableName { get; init; }
    public double? CpuPercent { get; init; }
    public long? WorkingSetBytes { get; init; }
    public long? PrivateBytes { get; init; }
    public double? ReadBytesPerSec { get; init; }
    public double? WriteBytesPerSec { get; init; }
    public double? TotalIoBytesPerSec { get; init; }
    public double? GpuPercent { get; init; }
    public long? GpuDedicatedBytes { get; init; }
    public long? GpuSharedBytes { get; init; }
    public bool IsProtected { get; init; }
    public bool IsExitedLater { get; init; }
    public bool IsResponding { get; init; } = true;
}

/// <summary>
/// Per-physical-disk snapshot. DiskActivePercent is derived from idle-time inversion
/// clamped to 0-100%; LatencyMs is Avg. Disk sec/Transfer converted to milliseconds.
/// </summary>
public sealed record DiskSample
{
    public required string Name { get; init; }
    public double? ActivePercent { get; init; }
    public double? ReadBytesPerSec { get; init; }
    public double? WriteBytesPerSec { get; init; }
    public double? LatencyMs { get; init; }
    public double? ReadLatencyMs { get; init; }
    public double? WriteLatencyMs { get; init; }
    public double? QueueLength { get; init; }
}

/// <summary>
/// Self-monitoring telemetry describing LagLens's own overhead.
/// </summary>
public sealed record SelfMetrics
{
    public double? CpuPercent { get; init; }
    public long WorkingSetBytes { get; init; }
    public long PrivateBytes { get; init; }
    public double? IoBytesPerSec { get; init; }
    public double LastCollectionDurationMs { get; init; }
    public double SamplingOverheadPercent { get; init; }
}

/// <summary>
/// Single timestamped snapshot inside the rolling circular buffer.
/// MonotonicTimestampTicks uses Stopwatch.GetTimestamp() for drift-free elapsed math.
/// Nullable values preserve truthfulness when a metric or sensor is unavailable.
/// </summary>
public sealed record PerformanceSample
{
    public required DateTime TimestampUtc { get; init; }
    public required long MonotonicTimestampTicks { get; init; }
    public double ElapsedSincePreviousMs { get; init; }

    /// <summary>
    /// True when this entry represents a missed sampling interval (e.g., sleep/resume or severe freeze).
    /// Charts render explicit gaps rather than interpolating across missing intervals.
    /// </summary>
    public bool IsGap { get; init; }
    public string? GapReason { get; init; }

    // CPU
    public double? TotalCpuPercent { get; init; }
    public double[]? PerCoreCpuPercent { get; init; }
    public double? MaxCoreCpuPercent { get; init; }
    public int LogicalProcessorCount { get; init; }

    // Memory
    public double? RamUsedPercent { get; init; }
    public long? RamUsedBytes { get; init; }
    public long? RamTotalBytes { get; init; }
    public long? RamAvailableBytes { get; init; }
    public long? CommitUsedBytes { get; init; }
    public long? CommitLimitBytes { get; init; }
    public double? CommitUsedPercent { get; init; }
    public double? PagesPerSec { get; init; }
    public double? PageReadsPerSec { get; init; }
    public long? SystemCacheBytes { get; init; }
    public int? ProcessCount { get; init; }
    public int? ThreadCount { get; init; }
    public int? HandleCount { get; init; }

    // GPU
    public double? GpuTotalPercent { get; init; }
    public double? Gpu3DPercent { get; init; }
    public double? GpuVideoPercent { get; init; }
    public double? GpuCopyPercent { get; init; }
    public long? GpuDedicatedUsedBytes { get; init; }
    public long? GpuDedicatedLimitBytes { get; init; }
    public long? GpuSharedUsedBytes { get; init; }
    public long? GpuSharedLimitBytes { get; init; }
    public bool GpuAvailable { get; init; }

    // Disk (aggregate worst/active + per-disk breakdown)
    public double? DiskActivePercent { get; init; }
    public double? DiskReadBytesPerSec { get; init; }
    public double? DiskWriteBytesPerSec { get; init; }
    public double? DiskLatencyMs { get; init; }
    public double? DiskQueueLength { get; init; }
    public IReadOnlyList<DiskSample> Disks { get; init; } = [];

    // Network
    public double? NetworkDownloadBytesPerSec { get; init; }
    public double? NetworkUploadBytesPerSec { get; init; }

    // Optional Power / Thermal
    public bool? IsOnAcPower { get; init; }
    public int? BatteryPercent { get; init; }
    public double? CpuTemperatureCelsius { get; init; }

    // Optional Gaming frame metrics (populated only when PresentMon captures real frames)
    public double? InstantFps { get; init; }
    public double? FrameTimeMs { get; init; }

    // Active processes (top snapshot sorted by impact)
    public IReadOnlyList<ProcessSnapshot> Processes { get; init; } = [];

    // Self-monitoring
    public SelfMetrics? Self { get; init; }

    public static PerformanceSample CreateGap(DateTime timestampUtc, long monotonicTicks, double elapsedMs, string reason) =>
        new()
        {
            TimestampUtc = timestampUtc,
            MonotonicTimestampTicks = monotonicTicks,
            ElapsedSincePreviousMs = elapsedMs,
            IsGap = true,
            GapReason = reason
        };
}
