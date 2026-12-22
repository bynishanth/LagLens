namespace LagLens.Core.Models;

public enum IncidentSeverity
{
    Info = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

public enum ConfidenceLevel
{
    Low = 0,
    Medium = 1,
    High = 2
}

public enum IncidentType
{
    Unknown = 0,
    CpuSaturation = 1,
    SingleCoreBottleneck = 2,
    MemoryPressure = 3,
    ExcessivePaging = 4,
    DiskSaturation = 5,
    HighDiskLatency = 6,
    GpuSaturation = 7,
    GpuMemoryPressure = 8,
    BackgroundAppSpike = 9,
    SuddenProcessSpike = 10,
    PossibleMemoryLeak = 11,
    AppUnresponsiveness = 12,
    GamingFrameSpike = 13,
    PossibleThermalThrottling = 14,
    MultiResourceContention = 15,
    SamplingFreeze = 16
}

public enum MonitoringSensitivity
{
    Low = 0,
    Balanced = 1,
    High = 2
}

public sealed record ActiveProcessEvidence
{
    public required ProcessKey Key { get; init; }
    public required string Name { get; init; }
    public double? PeakCpuPercent { get; init; }
    public double? AvgCpuPercent { get; init; }
    public long? PeakMemoryBytes { get; init; }
    public double? PeakIoBytesPerSec { get; init; }
    public double? PeakGpuPercent { get; init; }
    public bool ExitedBeforeReplay { get; init; }
    public bool IsProtected { get; init; }
}

/// <summary>
/// Explainable, offline incident record produced by LagDetectionEngine + ExplanationEngine.
/// </summary>
public sealed record IncidentRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required DateTime StartedUtc { get; init; }
    public required DateTime EndedUtc { get; init; }
    public required DateTime PeakUtc { get; init; }
    public double DurationSeconds => Math.Max(0, (EndedUtc - StartedUtc).TotalSeconds);

    public required IncidentSeverity Severity { get; init; }
    public required IncidentType Type { get; init; }
    public required ConfidenceLevel Confidence { get; init; }

    public required string Title { get; init; }
    public required string Summary { get; init; }
    public required string WhatHappened { get; init; }
    public required string PossibleCause { get; init; }
    public required string RecommendedAction { get; init; }

    public IReadOnlyList<string> AffectedResources { get; init; } = [];
    public IReadOnlyList<string> SupportingEvidence { get; init; } = [];
    public IReadOnlyList<ActiveProcessEvidence> ActiveProcesses { get; init; } = [];

    public double? PeakCpuPercent { get; init; }
    public double? PeakMaxCorePercent { get; init; }
    public double? PeakRamPercent { get; init; }
    public double? PeakPagesPerSec { get; init; }
    public double? PeakDiskActivePercent { get; init; }
    public double? PeakDiskLatencyMs { get; init; }
    public double? PeakGpuPercent { get; init; }
    public double? PeakNetworkMbps { get; init; }
    public double? PeakFrameTimeMs { get; init; }

    public string FingerprintKey { get; init; } = string.Empty;
    public bool IsUserSaved { get; init; }
    public IReadOnlyList<PerformanceSample> ReplaySamples { get; init; } = [];
}

public sealed record BookmarkRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required DateTime TimestampUtc { get; init; }
    public required string Label { get; init; }
    public required string Category { get; init; }
    public string Notes { get; init; } = string.Empty;
    public double? CpuPercent { get; init; }
    public double? RamPercent { get; init; }
    public double? DiskActivePercent { get; init; }
    public double? GpuPercent { get; init; }
}

public sealed record DailyStatsRecord
{
    public required string DayUtc { get; init; } // yyyy-MM-dd
    public double MonitoredSeconds { get; init; }
    public long SampleCount { get; init; }
    public int IncidentCount { get; init; }
    public double AvgCpuPercent { get; init; }
    public double PeakCpuPercent { get; init; }
    public double AvgRamPercent { get; init; }
    public double PeakRamPercent { get; init; }
    public double AvgDiskActivePercent { get; init; }
    public double PeakDiskLatencyMs { get; init; }
    public double AvgGpuPercent { get; init; }
    public double PeakGpuPercent { get; init; }
    public string TopBottleneck { get; init; } = "None";
    public Dictionary<string, int> AppIncidentCounts { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record LagFingerprint
{
    public required string Key { get; init; }
    public required IncidentType Type { get; init; }
    public required string PrimaryProcess { get; init; }
    public required string Description { get; init; }
    public required int Occurrences { get; init; }
    public required DateTime FirstSeenUtc { get; init; }
    public required DateTime LastSeenUtc { get; init; }
    public IncidentSeverity MaxSeverity { get; init; }
}

public sealed record BackgroundAppImpactItem
{
    public required string ProcessName { get; init; }
    public required double ImpactScore { get; init; } // 0-100
    public required int IncidentAssociations { get; init; }
    public required double AvgCpuPercent { get; init; }
    public required double AvgMemoryMb { get; init; }
    public required double AvgIoMbPerSec { get; init; }
    public required string CalculationBreakdown { get; init; }
}

public sealed record MemoryLeakAlert
{
    public required ProcessKey Key { get; init; }
    public required string ProcessName { get; init; }
    public required DateTime FirstObservedUtc { get; init; }
    public required DateTime LastObservedUtc { get; init; }
    public required double ObservedMinutes { get; init; }
    public required double StartMemoryMb { get; init; }
    public required double CurrentMemoryMb { get; init; }
    public required double GrowthMbPerHour { get; init; }
    public required double RSquared { get; init; }
    public required string Explanation { get; init; }
}

public sealed record SmartRecommendation
{
    public required string Title { get; init; }
    public required string Category { get; init; }
    public required ConfidenceLevel Confidence { get; init; }
    public required string Evidence { get; init; }
    public required string Action { get; init; }
}
