namespace LagLens.Core.Models;

public sealed record FrameSample
{
    public required DateTime TimestampUtc { get; init; }
    public required double FrameTimeMs { get; init; }
    public double? CpuBusyMs { get; init; }
    public double? CpuWaitMs { get; init; }
    public double? GpuBusyMs { get; init; }
    public double? DisplayLatencyMs { get; init; }
    public string? Runtime { get; init; }
}

public sealed record StutterEvent
{
    public required DateTime TimestampUtc { get; init; }
    public required double BaselineFrameTimeMs { get; init; }
    public required double SpikeFrameTimeMs { get; init; }
    public required bool IsMajor { get; init; }
    public double? SystemCpuPercent { get; init; }
    public double? SystemGpuPercent { get; init; }
    public double? SystemDiskPercent { get; init; }
    public double? SystemDiskLatencyMs { get; init; }
    public string? CorrelatedProcess { get; init; }
    public required string Explanation { get; init; }
}

public sealed record GamingSessionRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string ProcessName { get; init; }
    public required DateTime StartedUtc { get; init; }
    public required DateTime EndedUtc { get; init; }
    public double DurationSeconds => Math.Max(0, (EndedUtc - StartedUtc).TotalSeconds);

    public required string CaptureSource { get; init; } // e.g., "Intel PresentMon (ETW)"
    public int FrameCount { get; init; }
    public double? AverageFps { get; init; }
    public double? OnePercentLowFps { get; init; }
    public double? PointOnePercentLowFps { get; init; }
    public double? FrameTimeStdDevMs { get; init; }
    public double? FrameTimeConsistencyPercent { get; init; }
    public int MicrostutterCount { get; init; }
    public int MajorStutterCount { get; init; }

    public double? AvgCpuPercent { get; init; }
    public double? AvgGpuPercent { get; init; }
    public double? AvgRamPercent { get; init; }
    public double? AvgSharedGpuMemMb { get; init; }

    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<StutterEvent> Stutters { get; init; } = [];
    public IReadOnlyList<FrameSample> FrameSamples { get; init; } = [];
}

public sealed record ComparisonSession
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Name { get; init; }
    public string Tag { get; init; } = "General";
    public required DateTime CreatedUtc { get; init; }
    public double DurationSeconds { get; init; }
    public string PowerState { get; init; } = "Unknown";

    public double? AvgCpuPercent { get; init; }
    public double? PeakCpuPercent { get; init; }
    public double? AvgRamPercent { get; init; }
    public double? PeakRamMb { get; init; }
    public double? AvgDiskActivePercent { get; init; }
    public double? AvgDiskLatencyMs { get; init; }
    public double? PeakDiskLatencyMs { get; init; }
    public double? AvgGpuPercent { get; init; }
    public double? AvgFps { get; init; }
    public double? OnePercentLowFps { get; init; }
    public int StutterCount { get; init; }
    public int IncidentCount { get; init; }
    public IReadOnlyList<PerformanceSample> Samples { get; init; } = [];
}

public sealed record ComparisonDelta
{
    public required string MetricName { get; init; }
    public required string Unit { get; init; }
    public required double? BeforeValue { get; init; }
    public required double? AfterValue { get; init; }
    public required double? PercentChange { get; init; }
    public required bool LowerIsBetter { get; init; }

    /// <summary>
    /// Positive means improved, negative means regressed, null means unavailable/neutral.
    /// </summary>
    public bool? IsImprovement
    {
        get
        {
            if (PercentChange is null || Math.Abs(PercentChange.Value) < 1.0)
            {
                return null;
            }

            return LowerIsBetter ? PercentChange.Value < 0 : PercentChange.Value > 0;
        }
    }
}

public sealed record ComparisonResult
{
    public required ComparisonSession Before { get; init; }
    public required ComparisonSession After { get; init; }
    public required IReadOnlyList<ComparisonDelta> Deltas { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required string Summary { get; init; }
}

public sealed record WeeklyReport
{
    public required DateTime PeriodStartUtc { get; init; }
    public required DateTime PeriodEndUtc { get; init; }
    public required double TotalMonitoredHours { get; init; }
    public required int TotalIncidents { get; init; }
    public required string MostFrequentBottleneck { get; init; }
    public required double? AvgRamPercent { get; init; }
    public required double? PeakRamPercent { get; init; }
    public required IReadOnlyList<DailyStatsRecord> DailyBreakdown { get; init; }
    public required IReadOnlyList<LagFingerprint> Fingerprints { get; init; }
    public required IReadOnlyList<BackgroundAppImpactItem> TopApps { get; init; }
    public required IReadOnlyList<GamingSessionRecord> GamingSessions { get; init; }
    public required IReadOnlyList<SmartRecommendation> Recommendations { get; init; }
    public required string TrendSummary { get; init; }
}

public sealed class AppSettings
{
    public int HistoryDurationSeconds { get; set; } = 60; // 30, 60, 120, 300
    public int SamplingIntervalMs { get; set; } = 1000;   // 1000 default; 250/500 optional high-res
    public bool HighResolutionMode { get; set; }
    public MonitoringSensitivity Sensitivity { get; set; } = MonitoringSensitivity.Balanced;

    public string HotkeyModifiers { get; set; } = "Ctrl+Shift";
    public string HotkeyKey { get; set; } = "Space";

    public bool LaunchAtStartup { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool SilentGamingMode { get; set; } = true;
    public bool AutoDetectGames { get; set; }
    public bool BatterySaverMode { get; set; } = true;
    public bool DarkTheme { get; set; } = true;
    public bool ReducedMotion { get; set; }

    public int RetentionDays { get; set; } = 30;
    public bool RedactShareCardsByDefault { get; set; } = true;
    public bool RedactUsernamesInExports { get; set; } = true;
    public List<string> ExcludedApplications { get; set; } = [];
    public string? CustomPresentMonPath { get; set; }
    public bool EnableOptionalThermalProbe { get; set; }

    public static AppSettings CreateDefault() => new();
}
