using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LagLens.App.Services;
using LagLens.Core.Diagnostics;
using LagLens.Core.Export;
using LagLens.Core.Gaming;
using LagLens.Core.Models;
using LagLens.Core.Monitoring;
using LagLens.Core.Storage;
using LagLens.Windows.Gaming;
using LagLens.Windows.Infrastructure;
using Microsoft.Win32;

namespace LagLens.App.ViewModels;

public enum NavPage
{
    Overview,
    InstantReplay,
    Incidents,
    Gaming,
    Compare,
    WeeklyReports,
    Settings
}

public sealed record ProcessDisplayRow(
    string Name,
    int Pid,
    string CpuText,
    string RamText,
    string IoText,
    string GpuText,
    string StatusTag,
    bool IsExited);

public sealed record ComparisonDeltaRow(
    string MetricName,
    string BeforeText,
    string AfterText,
    string ChangeText,
    bool? IsImprovement);

public sealed record IncidentFilterOption(string Label, IncidentSeverity? MinSeverity);

public sealed partial class ReplayOverlayViewModel : ObservableObject
{
    private readonly Func<IncidentRecord, Task> _saveIncident;
    private readonly Action<IncidentRecord> _openFullReplay;
    private readonly Action _dismiss;
    private readonly Func<bool> _redactDefault;

    public ReplayOverlayViewModel(
        Func<IncidentRecord, Task> saveIncident,
        Action<IncidentRecord> openFullReplay,
        Action dismiss,
        Func<bool> redactDefault)
    {
        _saveIncident = saveIncident;
        _openFullReplay = openFullReplay;
        _dismiss = dismiss;
        _redactDefault = redactDefault;
    }

    [ObservableProperty] private IReadOnlyList<PerformanceSample> _samples = [];
    [ObservableProperty] private IncidentRecord? _incident;
    [ObservableProperty] private int _selectedIndex = -1;
    [ObservableProperty] private string _headline = "No anomaly detected in buffer";
    [ObservableProperty] private string _whenText = "Last 60 seconds";
    [ObservableProperty] private string _severityText = "Clear";
    [ObservableProperty] private string _durationText = "—";
    [ObservableProperty] private string _confidenceText = "—";
    [ObservableProperty] private string _cpuText = "—";
    [ObservableProperty] private string _ramText = "—";
    [ObservableProperty] private string _diskText = "—";
    [ObservableProperty] private string _gpuText = "—";
    [ObservableProperty] private string _causeText = "System metrics remained within configured thresholds across the captured window.";
    [ObservableProperty] private string _whatHappenedText = "No sustained CPU, memory paging, disk saturation, or GPU bottleneck was flagged. You can still scrub the timeline below to inspect every second.";
    [ObservableProperty] private string _actionText = "Close this overlay with ESC or save this snapshot for comparison.";
    [ObservableProperty] private string _statusBanner = "";
    [ObservableProperty] private string _scrubTimestampText = "";
    [ObservableProperty] private DateTime? _highlightStartUtc;
    [ObservableProperty] private DateTime? _highlightEndUtc;
    [ObservableProperty] private DateTime? _peakUtc;
    [ObservableProperty] private bool _isSaved;

    public ObservableCollection<ProcessDisplayRow> HistoricalProcesses { get; } = [];

    public void LoadSnapshot(PerformanceSample[] snapshot, IncidentRecord? detected)
    {
        Samples = snapshot;
        Incident = detected;
        IsSaved = false;
        StatusBanner = "";

        if (detected is not null)
        {
            Headline = detected.Title.ToUpperInvariant();
            WhenText = FormatHelpers.Ago(detected.PeakUtc);
            SeverityText = detected.Severity.ToString();
            DurationText = $"{Math.Max(1.0, detected.DurationSeconds):F1} s";
            ConfidenceText = detected.Confidence.ToString();
            CauseText = detected.PossibleCause;
            WhatHappenedText = detected.WhatHappened;
            ActionText = detected.RecommendedAction;
            HighlightStartUtc = detected.StartedUtc;
            HighlightEndUtc = detected.EndedUtc;
            PeakUtc = detected.PeakUtc;

            int peakIdx = FindNearest(snapshot, detected.PeakUtc);
            SelectedIndex = peakIdx >= 0 ? peakIdx : Math.Max(0, snapshot.Length - 1);
        }
        else
        {
            Headline = "NO MAJOR SPIKE DETECTED";
            WhenText = snapshot.Length > 0 ? $"Window: {snapshot.Length} samples" : "Buffer warming up";
            SeverityText = "Normal";
            DurationText = "—";
            ConfidenceText = "—";
            CauseText = "Metrics stayed within thresholds in this window.";
            WhatHappenedText = "Scrub backward across the timeline to inspect live CPU, RAM, Disk, GPU, and historical process snapshots.";
            ActionText = "If you still felt a stutter, lower Monitoring Sensitivity to High in Settings.";
            HighlightStartUtc = null;
            HighlightEndUtc = null;
            PeakUtc = null;
            SelectedIndex = Math.Max(0, snapshot.Length - 1);
        }

        UpdateForSelectedIndex();
    }

    partial void OnSelectedIndexChanged(int value) => UpdateForSelectedIndex();

    private void UpdateForSelectedIndex()
    {
        HistoricalProcesses.Clear();
        if (Samples.Count == 0 || SelectedIndex < 0 || SelectedIndex >= Samples.Count) return;

        var s = Samples[SelectedIndex];
        ScrubTimestampText = s.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
        if (s.IsGap)
        {
            CpuText = RamText = DiskText = GpuText = "Gap";
            StatusBanner = s.GapReason ?? "Missed sampling interval";
            return;
        }

        CpuText = FormatHelpers.Pct(s.TotalCpuPercent);
        RamText = FormatHelpers.Pct(s.RamUsedPercent);
        DiskText = FormatHelpers.Pct(s.DiskActivePercent);
        GpuText = s.GpuAvailable ? FormatHelpers.Pct(s.GpuTotalPercent) : "N/A";

        var latestKeys = Samples[^1].IsGap
            ? new HashSet<ProcessKey>()
            : new HashSet<ProcessKey>(Samples[^1].Processes.Select(p => p.Key));

        foreach (var p in s.Processes.Take(10))
        {
            bool exited = latestKeys.Count > 0 && !latestKeys.Contains(p.Key);
            string tag = exited ? "Closed" : p.IsProtected ? "Protected" : !p.IsResponding ? "Hung" : "";
            HistoricalProcesses.Add(new ProcessDisplayRow(
                p.Name, p.Key.Pid,
                FormatHelpers.Pct(p.CpuPercent, "F1"),
                FormatHelpers.BytesToMb(p.WorkingSetBytes),
                FormatHelpers.BytesPerSecToMb(p.TotalIoBytesPerSec),
                p.GpuPercent.HasValue ? FormatHelpers.Pct(p.GpuPercent, "F0") : "—",
                tag, exited));
        }
    }

    [RelayCommand]
    private async Task SaveIncidentAsync()
    {
        var inc = Incident ?? CreateManualSnapshotIncident();
        var toSave = inc with { IsUserSaved = true, ReplaySamples = Samples.ToList() };
        await _saveIncident(toSave);
        Incident = toSave;
        IsSaved = true;
        StatusBanner = "Saved to local incident history.";
    }

    [RelayCommand]
    private void ShareCard()
    {
        var inc = Incident ?? CreateManualSnapshotIncident();
        byte[] png = ShareCardExporter.RenderIncidentCardPng(inc with { ReplaySamples = Samples.ToList() }, _redactDefault());
        var dlg = new SaveFileDialog
        {
            Filter = "PNG Image (*.png)|*.png",
            FileName = $"LagLens-{inc.StartedUtc.ToLocalTime():yyyyMMdd-HHmmss}.png"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllBytes(dlg.FileName, png);
            StatusBanner = $"Share card saved to {Path.GetFileName(dlg.FileName)}.";
        }
    }

    [RelayCommand]
    private void OpenFullReplay()
    {
        var inc = Incident ?? CreateManualSnapshotIncident();
        _openFullReplay(inc with { ReplaySamples = Samples.ToList() });
    }

    [RelayCommand]
    private void Dismiss() => _dismiss();

    private IncidentRecord CreateManualSnapshotIncident()
    {
        var first = Samples.FirstOrDefault() ?? PerformanceSample.CreateGap(DateTime.UtcNow, 0, 0, "Empty");
        var last = Samples.LastOrDefault() ?? first;
        return new IncidentRecord
        {
            StartedUtc = first.TimestampUtc,
            EndedUtc = last.TimestampUtc,
            PeakUtc = SelectedIndex >= 0 && SelectedIndex < Samples.Count ? Samples[SelectedIndex].TimestampUtc : last.TimestampUtc,
            Severity = IncidentSeverity.Info,
            Type = IncidentType.Unknown,
            Confidence = ConfidenceLevel.Low,
            Title = "Manual Performance Snapshot",
            Summary = "User-saved snapshot from Instant Replay.",
            WhatHappened = "Saved manually via LagLens Instant Replay overlay.",
            PossibleCause = "Manual capture — no automated threshold was exceeded.",
            RecommendedAction = "Use this snapshot in Compare or open it later in Time Machine.",
            PeakCpuPercent = Samples.Where(s => !s.IsGap).Select(s => s.TotalCpuPercent).Max(),
            PeakRamPercent = Samples.Where(s => !s.IsGap).Select(s => s.RamUsedPercent).Max(),
            PeakDiskActivePercent = Samples.Where(s => !s.IsGap).Select(s => s.DiskActivePercent).Max(),
            PeakDiskLatencyMs = Samples.Where(s => !s.IsGap).Select(s => s.DiskLatencyMs).Max(),
            PeakGpuPercent = Samples.Where(s => !s.IsGap).Select(s => s.GpuTotalPercent).Max(),
            ReplaySamples = Samples.ToList()
        };
    }

    private static int FindNearest(PerformanceSample[] arr, DateTime target)
    {
        int best = -1;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < arr.Length; i++)
        {
            double d = Math.Abs((arr[i].TimestampUtc - target).TotalSeconds);
            if (d < bestDiff) { bestDiff = d; best = i; }
        }
        return best;
    }
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly MonitoringEngine _engine;
    private readonly IIncidentRepository _repo;
    private readonly ISettingsService _settingsService;
    private readonly PresentMonCaptureService _presentMon;
    private readonly ReportGenerator _reportGen = new();
    private readonly SessionComparator _comparator = new();
    private readonly LagFingerprintAnalyzer _fingerprintAnalyzer = new();
    private readonly BackgroundImpactAnalyzer _impactAnalyzer = new();
    private readonly DispatcherTimer _playbackTimer;
    private readonly Action<bool> _applyTheme;
    private readonly Func<string, string, (bool Ok, string Message)> _rebindHotkey;
    private readonly Action _openOverlay;
    private readonly Action _syncTrayState;

    private List<PerformanceSample> _liveTail = [];
    private IncidentRecord? _activeTimeMachineIncident;

    public MainViewModel(
        MonitoringEngine engine,
        IIncidentRepository repo,
        ISettingsService settingsService,
        PresentMonCaptureService presentMon,
        Action<bool> applyTheme,
        Func<string, string, (bool Ok, string Message)> rebindHotkey,
        Action openOverlay,
        Action syncTrayState)
    {
        _engine = engine;
        _repo = repo;
        _settingsService = settingsService;
        _presentMon = presentMon;
        _applyTheme = applyTheme;
        _rebindHotkey = rebindHotkey;
        _openOverlay = openOverlay;
        _syncTrayState = syncTrayState;

        LoadSettingsIntoProperties(_settingsService.Current);

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _playbackTimer.Tick += (_, _) => AdvanceReplayPlayback();

        _presentMon.StatusChanged += (msg, isPerm) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                PresentMonStatusText = msg;
                ShowPermissionHelp = isPerm;
                IsGamingCapturing = _presentMon.IsCapturing;
            });

        _presentMon.FrameCaptured += (frame, app) =>
        {
            _engine.PushLiveFrameMetric(frame.FrameTimeMs, frame.TimestampUtc);
        };

        RefreshPresentMonAvailability();
    }

    // Navigation
    [ObservableProperty] private NavPage _currentPage = NavPage.Overview;
    [ObservableProperty] private string _statusMessage = "Monitoring active";
    [ObservableProperty] private string _hotkeyBadge = "Ctrl+Shift+Space";
    [ObservableProperty] private string _hotkeyWarning = "";
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isMonitoringVisible = true;
    [ObservableProperty] private string _bufferSummary = "0 / 60s";
    [ObservableProperty] private string _collectorStatus = "";

    // Overview Live Telemetry
    [ObservableProperty] private string _liveCpu = "—";
    [ObservableProperty] private string _liveRam = "—";
    [ObservableProperty] private string _liveRamDetail = "—";
    [ObservableProperty] private string _liveDisk = "—";
    [ObservableProperty] private string _liveDiskDetail = "—";
    [ObservableProperty] private string _liveGpu = "—";
    [ObservableProperty] private string _liveGpuDetail = "—";
    [ObservableProperty] private string _liveNet = "—";
    [ObservableProperty] private string _livePower = "—";
    [ObservableProperty] private string _liveCommit = "—";
    [ObservableProperty] private string _livePaging = "—";
    [ObservableProperty] private string _selfOverheadText = "CPU: — • RAM: —";
    [ObservableProperty] private IReadOnlyList<PerformanceSample> _overviewSamples = [];
    [ObservableProperty] private IReadOnlyList<double?> _cpuSpark = [];
    [ObservableProperty] private IReadOnlyList<double?> _ramSpark = [];
    [ObservableProperty] private IReadOnlyList<double?> _diskSpark = [];
    [ObservableProperty] private IReadOnlyList<double?> _gpuSpark = [];

    public ObservableCollection<DiskSample> LiveDisks { get; } = [];
    public ObservableCollection<ProcessDisplayRow> LiveTopProcesses { get; } = [];
    public ObservableCollection<SmartRecommendation> LiveRecommendations { get; } = [];
    public ObservableCollection<MemoryLeakAlert> LeakAlerts { get; } = [];
    public ObservableCollection<BackgroundAppImpactItem> BackgroundImpact { get; } = [];
    public ObservableCollection<LagFingerprint> Fingerprints { get; } = [];

    // Instant Replay / Time Machine
    [ObservableProperty] private IReadOnlyList<PerformanceSample> _replaySamples = [];
    [ObservableProperty] private IReadOnlyList<IncidentRecord> _replayIncidents = [];
    [ObservableProperty] private int _replaySelectedIndex = -1;
    [ObservableProperty] private int _replayZoomStart;
    [ObservableProperty] private int _replayZoomEnd = -1;
    [ObservableProperty] private bool _isReplaying;
    [ObservableProperty] private bool _showCpuSeries = true;
    [ObservableProperty] private bool _showRamSeries = true;
    [ObservableProperty] private bool _showDiskSeries = true;
    [ObservableProperty] private bool _showGpuSeries = true;
    [ObservableProperty] private bool _showNetworkSeries;
    [ObservableProperty] private string _replayTitle = "Live Rolling Buffer";
    [ObservableProperty] private string _replayTimestamp = "—";
    [ObservableProperty] private string _replayCpu = "—";
    [ObservableProperty] private string _replayRam = "—";
    [ObservableProperty] private string _replayDisk = "—";
    [ObservableProperty] private string _replayLatency = "—";
    [ObservableProperty] private string _replayGpu = "—";
    [ObservableProperty] private string _replayNet = "—";
    [ObservableProperty] private string _replayExplanation = "Click 'Capture Buffer' or press Ctrl+Shift+Space to freeze the rolling window and inspect anomalies.";
    [ObservableProperty] private string _replayActionText = "";
    [ObservableProperty] private string _replayConfidenceText = "";
    [ObservableProperty] private string _newBookmarkLabel = "";
    [ObservableProperty] private string _newBookmarkCategory = "Application Opened";
    [ObservableProperty] private IncidentRecord? _selectedReplayIncident;
    public ObservableCollection<ProcessDisplayRow> ReplayProcesses { get; } = [];
    public ObservableCollection<BookmarkRecord> Bookmarks { get; } = [];
    public IReadOnlyList<string> BookmarkCategories { get; } = ["Game Launched", "Application Opened", "Settings Changed", "Charger Connected", "Driver Updated", "Note"];

    // Incidents Page
    [ObservableProperty] private string _incidentSearchFilter = "";
    [ObservableProperty] private int _selectedSeverityFilterIndex;
    [ObservableProperty] private IncidentRecord? _selectedHistoryIncident;
    public ObservableCollection<IncidentRecord> SavedIncidents { get; } = [];
    public IReadOnlyList<IncidentFilterOption> SeverityFilters { get; } =
    [
        new("All Severities", null),
        new("Low & up", IncidentSeverity.Low),
        new("Medium & up", IncidentSeverity.Medium),
        new("High & Critical", IncidentSeverity.High)
    ];

    // Gaming Page
    [ObservableProperty] private bool _presentMonAvailable;
    [ObservableProperty] private string _presentMonPath = "";
    [ObservableProperty] private string _presentMonStatusText = "Not started";
    [ObservableProperty] private bool _showPermissionHelp;
    [ObservableProperty] private bool _isGamingCapturing;
    [ObservableProperty] private string _gamingTargetExe = "";
    [ObservableProperty] private string _gamingAvgFps = "—";
    [ObservableProperty] private string _gamingLow1Fps = "—";
    [ObservableProperty] private string _gamingLow01Fps = "—";
    [ObservableProperty] private string _gamingStutters = "—";
    [ObservableProperty] private IReadOnlyList<double?> _gamingFrameTimes = [];
    [ObservableProperty] private GamingSessionRecord? _selectedGamingSession;
    public ObservableCollection<GamingSessionRecord> GamingSessions { get; } = [];
    public string PermissionCommand => $"net localgroup \"Performance Log Users\" \"{Environment.UserName}\" /add";

    // Compare Page
    [ObservableProperty] private string _newSessionName = "";
    [ObservableProperty] private string _newSessionTag = "Baseline";
    [ObservableProperty] private ComparisonSession? _compareBefore;
    [ObservableProperty] private ComparisonSession? _compareAfter;
    [ObservableProperty] private string _compareSummary = "Save two snapshots (e.g., before and after closing Chrome or updating drivers) to compare side by side.";
    public ObservableCollection<ComparisonSession> ComparisonSessions { get; } = [];
    public ObservableCollection<ComparisonDeltaRow> ComparisonDeltas { get; } = [];
    public ObservableCollection<string> ComparisonWarnings { get; } = [];
    public IReadOnlyList<string> CompareTags { get; } = ["Baseline", "After Change", "Driver Update", "Browser Closed", "Battery", "Plugged In", "Game Settings"];

    // Reports Page
    [ObservableProperty] private WeeklyReport? _latestReport;
    [ObservableProperty] private string _reportHeadline = "Local Weekly Report";
    public ObservableCollection<DailyStatsRecord> ReportDailyRows { get; } = [];

    // Settings Page
    [ObservableProperty] private int _settingHistorySeconds = 60;
    [ObservableProperty] private int _settingSamplingMs = 1000;
    [ObservableProperty] private bool _settingHighResMode;
    [ObservableProperty] private MonitoringSensitivity _settingSensitivity = MonitoringSensitivity.Balanced;
    [ObservableProperty] private string _settingHotkeyModifiers = "Ctrl+Shift";
    [ObservableProperty] private string _settingHotkeyKey = "Space";
    [ObservableProperty] private bool _settingLaunchAtStartup;
    [ObservableProperty] private bool _settingMinimizeToTray = true;
    [ObservableProperty] private bool _settingNotifications = true;
    [ObservableProperty] private bool _settingSilentGaming = true;
    [ObservableProperty] private bool _settingAutoDetectGames;
    [ObservableProperty] private bool _settingBatterySaver = true;
    [ObservableProperty] private bool _settingDarkTheme = true;
    [ObservableProperty] private bool _settingReducedMotion;
    [ObservableProperty] private int _settingRetentionDays = 30;
    [ObservableProperty] private bool _settingRedactShareCards = true;
    [ObservableProperty] private bool _settingRedactExports = true;
    [ObservableProperty] private string _settingExcludedAppsText = "";
    [ObservableProperty] private string _settingCustomPresentMonPath = "";
    [ObservableProperty] private string _settingsFeedback = "";

    public IReadOnlyList<int> HistoryDurationOptions { get; } = [30, 60, 120, 300];
    public IReadOnlyList<int> RetentionOptions { get; } = [7, 30, 90, 365];
    public IReadOnlyList<MonitoringSensitivity> SensitivityOptions { get; } = [MonitoringSensitivity.Low, MonitoringSensitivity.Balanced, MonitoringSensitivity.High];
    public IReadOnlyList<string> ModifierOptions { get; } = ["Ctrl+Shift", "Ctrl+Alt", "Alt+Shift", "Ctrl+Alt+Shift"];
    public IReadOnlyList<string> KeyOptions { get; } = ["Space", "F9", "F10", "F11", "F12", "R", "L"];

    public void OnSampleArrived(PerformanceSample sample)
    {
        if (!IsMonitoringVisible)
        {
            return; // Zero UI updates when hidden in system tray!
        }

        _liveTail.Add(sample);
        int maxKeep = Math.Max(60, _engine.BufferCapacity);
        if (_liveTail.Count > maxKeep)
        {
            _liveTail.RemoveRange(0, _liveTail.Count - maxKeep);
        }

        BufferSummary = $"{_engine.BufferCount} / {_engine.HistoryDurationSeconds}s";

        if (sample.IsGap)
        {
            StatusMessage = sample.GapReason ?? "Missed sample gap";
            return;
        }

        LiveCpu = FormatHelpers.Pct(sample.TotalCpuPercent);
        LiveRam = FormatHelpers.Pct(sample.RamUsedPercent);
        LiveRamDetail = $"{FormatHelpers.BytesToGb(sample.RamUsedBytes)} / {FormatHelpers.BytesToGb(sample.RamTotalBytes)}";
        LiveDisk = FormatHelpers.Pct(sample.DiskActivePercent);
        LiveDiskDetail = sample.DiskLatencyMs.HasValue
            ? $"Latency {sample.DiskLatencyMs:F1} ms • {FormatHelpers.BytesPerSecToMb((sample.DiskReadBytesPerSec ?? 0) + (sample.DiskWriteBytesPerSec ?? 0))}"
            : "Latency unavailable";
        LiveGpu = sample.GpuAvailable ? FormatHelpers.Pct(sample.GpuTotalPercent) : "N/A";
        LiveGpuDetail = sample.GpuAvailable
            ? $"Shared {FormatHelpers.BytesToGb(sample.GpuSharedUsedBytes)} • Ded {FormatHelpers.BytesToMb(sample.GpuDedicatedUsedBytes)}"
            : "Counters unavailable";
        LiveNet = $"↓ {FormatHelpers.BytesPerSecToMbps(sample.NetworkDownloadBytesPerSec)}  ↑ {FormatHelpers.BytesPerSecToMbps(sample.NetworkUploadBytesPerSec)}";
        LivePower = sample.IsOnAcPower switch
        {
            true => sample.BatteryPercent.HasValue ? $"AC • {sample.BatteryPercent}%" : "AC Power",
            false => sample.BatteryPercent.HasValue ? $"Battery • {sample.BatteryPercent}%" : "Battery",
            _ => "Power N/A"
        };
        LiveCommit = $"{FormatHelpers.BytesToGb(sample.CommitUsedBytes)} / {FormatHelpers.BytesToGb(sample.CommitLimitBytes)}";
        LivePaging = sample.PagesPerSec.HasValue ? $"{sample.PagesPerSec:F0} pages/s" : "—";

        if (sample.Self is not null)
        {
            SelfOverheadText = $"CPU {sample.Self.CpuPercent?.ToString("F2") ?? "—"}% • RAM {sample.Self.WorkingSetBytes / 1_048_576.0:F1} MB • {sample.Self.LastCollectionDurationMs:F1} ms/tick";
        }

        if (CurrentPage == NavPage.Overview)
        {
            IReadOnlyList<PerformanceSample> view = _liveTail.Count > 60 ? _liveTail[^60..].ToArray() : _liveTail.ToArray();
            OverviewSamples = view;
            CpuSpark = view.Select(s => s.IsGap ? null : s.TotalCpuPercent).ToArray();
            RamSpark = view.Select(s => s.IsGap ? null : s.RamUsedPercent).ToArray();
            DiskSpark = view.Select(s => s.IsGap ? null : s.DiskActivePercent).ToArray();
            GpuSpark = view.Select(s => s.IsGap || !s.GpuAvailable ? null : s.GpuTotalPercent).ToArray();

            LiveDisks.Clear();
            foreach (var d in sample.Disks) LiveDisks.Add(d);

            LiveTopProcesses.Clear();
            foreach (var p in sample.Processes.Take(8))
            {
                LiveTopProcesses.Add(new ProcessDisplayRow(
                    p.Name, p.Key.Pid,
                    FormatHelpers.Pct(p.CpuPercent, "F1"),
                    FormatHelpers.BytesToMb(p.WorkingSetBytes),
                    FormatHelpers.BytesPerSecToMb(p.TotalIoBytesPerSec),
                    p.GpuPercent.HasValue ? FormatHelpers.Pct(p.GpuPercent, "F0") : "—",
                    p.IsProtected ? "Protected" : !p.IsResponding ? "Hung" : "",
                    false));
            }
        }
        else if (CurrentPage == NavPage.InstantReplay && _activeTimeMachineIncident is null && !IsReplaying)
        {
            // Keep Replay buffer live until user freezes or opens a saved incident.
        }
    }

    public void HydrateLiveWindow()
    {
        var snap = _engine.CaptureSnapshot();
        _liveTail = [.. snap];
        OverviewSamples = snap.Length > 60 ? snap[^60..] : snap;
        BufferSummary = $"{_engine.BufferCount} / {_engine.HistoryDurationSeconds}s";
        if (snap.Length > 0 && !snap[^1].IsGap)
        {
            OnSampleArrived(snap[^1]);
        }
    }

    public async Task RefreshAllDataAsync()
    {
        await LoadIncidentsAsync();
        await LoadBookmarksAsync();
        await LoadGamingSessionsAsync();
        await LoadComparisonSessionsAsync();
        await GenerateWeeklyReportAsync();
        RefreshLeakWatchAndImpact();
    }

    [RelayCommand]
    private async Task NavigateAsync(NavPage page)
    {
        CurrentPage = page;
        switch (page)
        {
            case NavPage.Overview:
                HydrateLiveWindow();
                RefreshLeakWatchAndImpact();
                break;
            case NavPage.InstantReplay:
                if (_activeTimeMachineIncident is null && ReplaySamples.Count == 0)
                {
                    CaptureLiveReplayBuffer();
                }
                await LoadBookmarksAsync();
                break;
            case NavPage.Incidents:
                await LoadIncidentsAsync();
                break;
            case NavPage.Gaming:
                RefreshPresentMonAvailability();
                await LoadGamingSessionsAsync();
                break;
            case NavPage.Compare:
                await LoadComparisonSessionsAsync();
                break;
            case NavPage.WeeklyReports:
                await GenerateWeeklyReportAsync();
                break;
        }
    }

    [RelayCommand]
    private void TriggerOverlay() => _openOverlay();

    [RelayCommand]
    private void CaptureLiveReplayBuffer()
    {
        _activeTimeMachineIncident = null;
        var snap = _engine.CaptureSnapshot();
        var incidents = _engine.AnalyzeAllIncidents(snap);
        var mostRelevant = incidents.OrderByDescending(i => i.Severity).ThenByDescending(i => i.PeakUtc).FirstOrDefault();

        ReplaySamples = snap;
        ReplayIncidents = incidents;
        ReplayZoomStart = 0;
        ReplayZoomEnd = -1;
        SelectedReplayIncident = mostRelevant;
        ReplayTitle = mostRelevant?.Title ?? $"Live Buffer ({snap.Length} samples)";
        ReplayExplanation = mostRelevant?.WhatHappened ?? "No anomalies exceeded thresholds in this window. Drag the playhead or press Left/Right arrow keys to scrub.";
        ReplayActionText = mostRelevant?.RecommendedAction ?? "";
        ReplayConfidenceText = mostRelevant is not null ? $"Confidence: {mostRelevant.Confidence}" : "";
        ReplaySelectedIndex = mostRelevant is not null
            ? FindNearest(snap, mostRelevant.PeakUtc)
            : Math.Max(0, snap.Length - 1);
        UpdateReplayReadout();
    }

    public void OpenInTimeMachine(IncidentRecord incident)
    {
        _activeTimeMachineIncident = incident;
        CurrentPage = NavPage.InstantReplay;
        var arr = incident.ReplaySamples.Count > 0 ? incident.ReplaySamples.ToArray() : _engine.CaptureSnapshot();
        ReplaySamples = arr;
        ReplayIncidents = [incident];
        SelectedReplayIncident = incident;
        ReplayZoomStart = 0;
        ReplayZoomEnd = -1;
        ReplayTitle = $"Time Machine — {incident.Title}";
        ReplayExplanation = incident.WhatHappened;
        ReplayActionText = incident.RecommendedAction;
        ReplayConfidenceText = $"Severity: {incident.Severity} • Confidence: {incident.Confidence}";
        ReplaySelectedIndex = FindNearest(arr, incident.PeakUtc);
        UpdateReplayReadout();
    }

    partial void OnReplaySelectedIndexChanged(int value) => UpdateReplayReadout();

    private void UpdateReplayReadout()
    {
        ReplayProcesses.Clear();
        if (ReplaySamples.Count == 0 || ReplaySelectedIndex < 0 || ReplaySelectedIndex >= ReplaySamples.Count) return;

        var s = ReplaySamples[ReplaySelectedIndex];
        ReplayTimestamp = s.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
        if (s.IsGap)
        {
            ReplayCpu = ReplayRam = ReplayDisk = ReplayLatency = ReplayGpu = ReplayNet = "Gap";
            return;
        }

        ReplayCpu = FormatHelpers.Pct(s.TotalCpuPercent);
        ReplayRam = FormatHelpers.Pct(s.RamUsedPercent);
        ReplayDisk = FormatHelpers.Pct(s.DiskActivePercent);
        ReplayLatency = FormatHelpers.Ms(s.DiskLatencyMs);
        ReplayGpu = s.GpuAvailable ? FormatHelpers.Pct(s.GpuTotalPercent) : "N/A";
        ReplayNet = FormatHelpers.BytesPerSecToMbps((s.NetworkDownloadBytesPerSec ?? 0) + (s.NetworkUploadBytesPerSec ?? 0));

        var latestKeys = ReplaySamples[^1].IsGap
            ? new HashSet<ProcessKey>()
            : new HashSet<ProcessKey>(ReplaySamples[^1].Processes.Select(p => p.Key));

        foreach (var p in s.Processes.Take(25))
        {
            bool exited = latestKeys.Count > 0 && !latestKeys.Contains(p.Key);
            ReplayProcesses.Add(new ProcessDisplayRow(
                p.Name, p.Key.Pid,
                FormatHelpers.Pct(p.CpuPercent, "F1"),
                FormatHelpers.BytesToMb(p.WorkingSetBytes),
                FormatHelpers.BytesPerSecToMb(p.TotalIoBytesPerSec),
                p.GpuPercent.HasValue ? FormatHelpers.Pct(p.GpuPercent, "F0") : "—",
                exited ? "Closed" : p.IsProtected ? "Protected" : !p.IsResponding ? "Not responding" : "",
                exited));
        }
    }

    [RelayCommand]
    private void ToggleReplayPlayback()
    {
        if (IsReplaying)
        {
            _playbackTimer.Stop();
            IsReplaying = false;
        }
        else if (ReplaySamples.Count > 1)
        {
            if (ReplaySelectedIndex >= ReplaySamples.Count - 1) ReplaySelectedIndex = 0;
            IsReplaying = true;
            _playbackTimer.Start();
        }
    }

    private void AdvanceReplayPlayback()
    {
        if (ReplaySamples.Count == 0 || ReplaySelectedIndex >= ReplaySamples.Count - 1)
        {
            _playbackTimer.Stop();
            IsReplaying = false;
            return;
        }
        ReplaySelectedIndex++;
    }

    [RelayCommand]
    private void ResetReplayZoom()
    {
        ReplayZoomStart = 0;
        ReplayZoomEnd = -1;
    }

    [RelayCommand]
    private async Task SaveCurrentReplayIncidentAsync()
    {
        if (ReplaySamples.Count == 0) return;
        var inc = SelectedReplayIncident ?? new IncidentRecord
        {
            StartedUtc = ReplaySamples[0].TimestampUtc,
            EndedUtc = ReplaySamples[^1].TimestampUtc,
            PeakUtc = ReplaySelectedIndex >= 0 ? ReplaySamples[ReplaySelectedIndex].TimestampUtc : ReplaySamples[^1].TimestampUtc,
            Severity = IncidentSeverity.Info,
            Type = IncidentType.Unknown,
            Confidence = ConfidenceLevel.Low,
            Title = "Saved Replay Snapshot",
            Summary = "Manually saved from Instant Replay.",
            WhatHappened = "Saved by user for later inspection.",
            PossibleCause = "Manual bookmark.",
            RecommendedAction = "Reopen anytime from Incidents → Open in Time Machine.",
            PeakCpuPercent = ReplaySamples.Where(s => !s.IsGap).Select(s => s.TotalCpuPercent).Max(),
            PeakRamPercent = ReplaySamples.Where(s => !s.IsGap).Select(s => s.RamUsedPercent).Max(),
            PeakDiskActivePercent = ReplaySamples.Where(s => !s.IsGap).Select(s => s.DiskActivePercent).Max(),
            PeakDiskLatencyMs = ReplaySamples.Where(s => !s.IsGap).Select(s => s.DiskLatencyMs).Max(),
            PeakGpuPercent = ReplaySamples.Where(s => !s.IsGap).Select(s => s.GpuTotalPercent).Max()
        };

        await _repo.SaveIncidentAsync(inc with { IsUserSaved = true, ReplaySamples = ReplaySamples.ToList() });
        StatusMessage = "Incident saved to local history.";
        await LoadIncidentsAsync();
    }

    [RelayCommand]
    private async Task AddBookmarkAsync()
    {
        var cur = ReplaySamples.Count > 0 && ReplaySelectedIndex >= 0 && ReplaySelectedIndex < ReplaySamples.Count
            ? ReplaySamples[ReplaySelectedIndex]
            : _engine.GetLatestSample();

        var bm = new BookmarkRecord
        {
            TimestampUtc = cur?.TimestampUtc ?? DateTime.UtcNow,
            Label = string.IsNullOrWhiteSpace(NewBookmarkLabel) ? NewBookmarkCategory : NewBookmarkLabel.Trim(),
            Category = NewBookmarkCategory,
            CpuPercent = cur?.TotalCpuPercent,
            RamPercent = cur?.RamUsedPercent,
            DiskActivePercent = cur?.DiskActivePercent,
            GpuPercent = cur?.GpuTotalPercent
        };

        await _repo.SaveBookmarkAsync(bm);
        NewBookmarkLabel = "";
        StatusMessage = $"Bookmark added: {bm.Label}";
        await LoadBookmarksAsync();
    }

    [RelayCommand]
    private async Task LoadIncidentsAsync()
    {
        var filter = SeverityFilters[Math.Clamp(SelectedSeverityFilterIndex, 0, SeverityFilters.Count - 1)];
        var list = await _repo.GetIncidentsAsync(
            minSeverity: filter.MinSeverity,
            processFilter: string.IsNullOrWhiteSpace(IncidentSearchFilter) ? null : IncidentSearchFilter);

        SavedIncidents.Clear();
        foreach (var i in list) SavedIncidents.Add(i);

        Fingerprints.Clear();
        foreach (var fp in _fingerprintAnalyzer.ComputeFingerprints(list)) Fingerprints.Add(fp);
    }

    [RelayCommand]
    private async Task OpenIncidentTimeMachineAsync(IncidentRecord? inc)
    {
        if (inc is null) return;
        var full = await _repo.GetIncidentByIdAsync(inc.Id) ?? inc;
        OpenInTimeMachine(full);
    }

    [RelayCommand]
    private async Task DeleteIncidentAsync(IncidentRecord? inc)
    {
        if (inc is null) return;
        await _repo.DeleteIncidentAsync(inc.Id);
        await LoadIncidentsAsync();
    }

    [RelayCommand]
    private void ExportIncidentShareCard(IncidentRecord? inc)
    {
        var target = inc ?? SelectedHistoryIncident ?? SelectedReplayIncident;
        if (target is null) return;
        if (target.ReplaySamples.Count == 0 && ReplaySamples.Count > 0)
            target = target with { ReplaySamples = ReplaySamples.ToList() };

        byte[] png = ShareCardExporter.RenderIncidentCardPng(target, _settingsService.Current.RedactShareCardsByDefault);
        var dlg = new SaveFileDialog { Filter = "PNG Image (*.png)|*.png", FileName = $"LagLens-{target.StartedUtc.ToLocalTime():yyyyMMdd-HHmmss}.png" };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllBytes(dlg.FileName, png);
            StatusMessage = $"Share card exported: {Path.GetFileName(dlg.FileName)}";
        }
    }

    [RelayCommand]
    private async Task ExportIncidentsCsvAsync()
    {
        var dlg = new SaveFileDialog { Filter = "CSV File (*.csv)|*.csv", FileName = $"LagLens-Incidents-{DateTime.Now:yyyyMMdd}.csv" };
        if (dlg.ShowDialog() != true) return;
        var all = await _repo.GetIncidentsAsync(limit: 1000);
        await File.WriteAllTextAsync(dlg.FileName, CsvExporter.ExportIncidents(all, _settingsService.Current.RedactUsernamesInExports));
        StatusMessage = $"Exported {all.Count} incident(s) to CSV.";
    }

    [RelayCommand]
    private async Task ExportIncidentsJsonAsync()
    {
        var dlg = new SaveFileDialog { Filter = "JSON File (*.json)|*.json", FileName = $"LagLens-Incidents-{DateTime.Now:yyyyMMdd}.json" };
        if (dlg.ShowDialog() != true) return;
        var all = await _repo.GetIncidentsAsync(limit: 1000);
        await File.WriteAllTextAsync(dlg.FileName, JsonExporter.ExportIncidents(all, _settingsService.Current.RedactUsernamesInExports));
        StatusMessage = $"Exported {all.Count} incident(s) to JSON.";
    }

    [RelayCommand]
    private async Task ExportWeeklyPdfAsync()
    {
        if (LatestReport is null) await GenerateWeeklyReportAsync();
        if (LatestReport is null) return;

        var dlg = new SaveFileDialog { Filter = "PDF Report (*.pdf)|*.pdf", FileName = $"LagLens-WeeklyReport-{DateTime.Now:yyyyMMdd}.pdf" };
        if (dlg.ShowDialog() != true) return;
        byte[] pdf = VectorPdfWriter.WriteWeeklyReportPdf(LatestReport, _settingsService.Current.RedactUsernamesInExports);
        await File.WriteAllBytesAsync(dlg.FileName, pdf);
        StatusMessage = $"PDF report saved: {Path.GetFileName(dlg.FileName)}";
    }

    [RelayCommand]
    private void CopyPermissionCommand()
    {
        try
        {
            Clipboard.SetText(PermissionCommand);
            StatusMessage = "Copied 'Performance Log Users' command. Run it in an Administrator terminal, then sign out/in.";
        }
        catch { }
    }

    public void RefreshPresentMonAvailability()
    {
        string? exe = PresentMonLocator.FindExecutable(_settingsService.Current.CustomPresentMonPath);
        PresentMonAvailable = exe is not null;
        PresentMonPath = exe ?? "Not found (install Intel.PresentMon.Console or set custom path in Settings)";
        if (!_presentMon.IsCapturing && exe is not null)
        {
            PresentMonStatusText = $"Ready ({Path.GetFileName(exe)}). Zero code injection — uses Windows ETW.";
        }
        else if (exe is null)
        {
            PresentMonStatusText = "Intel PresentMon not detected. FPS capture is disabled (FPS is never estimated from CPU/GPU load). Normal system monitoring continues.";
        }
    }

    [RelayCommand]
    private async Task ToggleGamingCaptureAsync()
    {
        if (_presentMon.IsCapturing)
        {
            var frames = _presentMon.StopAndCollectFrames();
            var started = _presentMon.SessionStartedUtc ?? DateTime.UtcNow.AddSeconds(-10);
            var ended = DateTime.UtcNow;
            string proc = _presentMon.TargetProcessName ?? "Active Game";
            IsGamingCapturing = false;
            _syncTrayState();

            if (frames.Count > 0)
            {
                var summary = GamingMetricsCalculator.BuildSessionSummary(
                    proc, started, ended, "Intel PresentMon (ETW)", frames, _engine.CaptureSnapshot());
                await _repo.SaveGamingSessionAsync(summary);
                GamingAvgFps = summary.AverageFps.HasValue ? $"{summary.AverageFps:F1}" : "—";
                GamingLow1Fps = summary.OnePercentLowFps.HasValue ? $"{summary.OnePercentLowFps:F1}" : "Needs ≥100f";
                GamingLow01Fps = summary.PointOnePercentLowFps.HasValue ? $"{summary.PointOnePercentLowFps:F1}" : "Needs ≥1000f";
                GamingStutters = $"{summary.MicrostutterCount} micro / {summary.MajorStutterCount} major";
                GamingFrameTimes = summary.FrameSamples.TakeLast(180).Select(f => (double?)f.FrameTimeMs).ToArray();
                SelectedGamingSession = summary;
                StatusMessage = summary.Summary;
                await LoadGamingSessionsAsync();
            }
            else
            {
                StatusMessage = "Gaming capture stopped — no frame samples were received.";
            }
            return;
        }

        RefreshPresentMonAvailability();
        if (!PresentMonAvailable)
        {
            PresentMonStatusText = "PresentMon.exe not found. Install Intel.PresentMon.Console to enable real ETW frame-time capture.";
            return;
        }

        bool startedOk = _presentMon.TryStartCapture(PresentMonPath, string.IsNullOrWhiteSpace(GamingTargetExe) ? null : GamingTargetExe);
        IsGamingCapturing = startedOk;
        _syncTrayState();
    }

    [RelayCommand]
    private async Task SaveComparisonSnapshotAsync()
    {
        var snap = _engine.CaptureSnapshot();
        if (snap.Length < 3)
        {
            CompareSummary = "Wait a few seconds for samples to accumulate before saving a comparison session.";
            return;
        }

        var incCount = _engine.AnalyzeAllIncidents(snap).Count;
        string name = string.IsNullOrWhiteSpace(NewSessionName)
            ? $"Snapshot {DateTime.Now:HH:mm:ss}"
            : NewSessionName.Trim();
        var session = SessionComparator.FromSamples(name, NewSessionTag, snap, incCount);
        await _repo.SaveComparisonSessionAsync(session);
        NewSessionName = "";
        await LoadComparisonSessionsAsync();
        StatusMessage = $"Saved comparison session: {name}";
    }

    [RelayCommand]
    private void RunComparison()
    {
        ComparisonDeltas.Clear();
        ComparisonWarnings.Clear();
        if (CompareBefore is null || CompareAfter is null)
        {
            CompareSummary = "Select both a Before and an After session.";
            return;
        }

        var result = _comparator.Compare(CompareBefore, CompareAfter);
        CompareSummary = result.Summary;
        foreach (var w in result.Warnings) ComparisonWarnings.Add(w);
        foreach (var d in result.Deltas)
        {
            string fmt = d.Unit == "fps" || d.Unit == "ms" ? "F1" : d.Unit == "" ? "F0" : "F1";
            string beforeStr = d.BeforeValue.HasValue ? $"{d.BeforeValue.Value.ToString(fmt)} {d.Unit}".Trim() : "—";
            string afterStr = d.AfterValue.HasValue ? $"{d.AfterValue.Value.ToString(fmt)} {d.Unit}".Trim() : "—";
            string chg = d.PercentChange.HasValue ? $"{(d.PercentChange.Value >= 0 ? "+" : "")}{d.PercentChange.Value:F1}%" : "—";
            ComparisonDeltas.Add(new ComparisonDeltaRow(d.MetricName, beforeStr, afterStr, chg, d.IsImprovement));
        }
    }

    [RelayCommand]
    private async Task GenerateWeeklyReportAsync()
    {
        var end = DateTime.UtcNow;
        var start = end.AddDays(-7);
        var daily = await _repo.GetDailyStatsAsync(start, end);
        var incidents = await _repo.GetIncidentsAsync(fromUtc: start, toUtc: end, limit: 500);
        var gaming = await _repo.GetGamingSessionsAsync(limit: 50);
        var leaks = _engine.GetMemoryLeakAlerts();

        LatestReport = _reportGen.BuildReport(start, end, daily, incidents, gaming, leaks, _engine.CaptureSnapshot());
        ReportHeadline = $"Weekly Report ({start.ToLocalTime():MMM d} – {end.ToLocalTime():MMM d})";
        ReportDailyRows.Clear();
        foreach (var d in LatestReport.DailyBreakdown) ReportDailyRows.Add(d);

        LiveRecommendations.Clear();
        foreach (var rec in LatestReport.Recommendations) LiveRecommendations.Add(rec);
    }

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        _engine.SetPaused(IsPaused);
        StatusMessage = IsPaused ? "Monitoring paused" : "Monitoring active";
        _syncTrayState();
    }

    [RelayCommand]
    private void SaveSettings()
    {
        var s = _settingsService.Current;
        s.HistoryDurationSeconds = SettingHistorySeconds;
        s.HighResolutionMode = SettingHighResMode;
        s.SamplingIntervalMs = SettingHighResMode ? 500 : 1000;
        s.Sensitivity = SettingSensitivity;
        s.HotkeyModifiers = SettingHotkeyModifiers;
        s.HotkeyKey = SettingHotkeyKey;
        s.LaunchAtStartup = SettingLaunchAtStartup;
        s.MinimizeToTrayOnClose = SettingMinimizeToTray;
        s.ShowNotifications = SettingNotifications;
        s.SilentGamingMode = SettingSilentGaming;
        s.AutoDetectGames = SettingAutoDetectGames;
        s.BatterySaverMode = SettingBatterySaver;
        s.DarkTheme = SettingDarkTheme;
        s.ReducedMotion = SettingReducedMotion;
        s.RetentionDays = SettingRetentionDays;
        s.RedactShareCardsByDefault = SettingRedactShareCards;
        s.RedactUsernamesInExports = SettingRedactExports;
        s.CustomPresentMonPath = string.IsNullOrWhiteSpace(SettingCustomPresentMonPath) ? null : SettingCustomPresentMonPath.Trim();
        s.ExcludedApplications = SettingExcludedAppsText
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _settingsService.Save(s);
        _engine.ApplySettings(s);
        StartupManager.SetEnabled(s.LaunchAtStartup);
        _applyTheme(s.DarkTheme);

        var (ok, hkMsg) = _rebindHotkey(s.HotkeyModifiers, s.HotkeyKey);
        HotkeyBadge = ok ? $"{s.HotkeyModifiers}+{s.HotkeyKey}" : "Conflict (use tray)";
        HotkeyWarning = ok ? "" : hkMsg;
        SettingsFeedback = ok ? "Settings saved and applied." : $"Settings saved, but hotkey warning: {hkMsg}";
        _syncTrayState();
        RefreshPresentMonAvailability();
    }

    [RelayCommand]
    private void ResetSettings()
    {
        var defaults = _settingsService.ResetToDefaults();
        LoadSettingsIntoProperties(defaults);
        _engine.ApplySettings(defaults);
        StartupManager.SetEnabled(false);
        _applyTheme(defaults.DarkTheme);
        var (ok, msg) = _rebindHotkey(defaults.HotkeyModifiers, defaults.HotkeyKey);
        HotkeyBadge = ok ? $"{defaults.HotkeyModifiers}+{defaults.HotkeyKey}" : "Conflict";
        HotkeyWarning = ok ? "" : msg;
        SettingsFeedback = "All settings reset to defaults.";
        _syncTrayState();
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        var answer = MessageBox.Show(
            "Delete all saved incidents, daily reports, bookmarks, gaming sessions, and comparison snapshots?",
            "Clear LagLens History",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        await _repo.ClearAllHistoryAsync();
        await RefreshAllDataAsync();
        SettingsFeedback = "All local history cleared.";
    }

    private void LoadSettingsIntoProperties(AppSettings s)
    {
        SettingHistorySeconds = s.HistoryDurationSeconds;
        SettingSamplingMs = s.SamplingIntervalMs;
        SettingHighResMode = s.HighResolutionMode;
        SettingSensitivity = s.Sensitivity;
        SettingHotkeyModifiers = s.HotkeyModifiers;
        SettingHotkeyKey = s.HotkeyKey;
        SettingLaunchAtStartup = StartupManager.IsEnabled();
        SettingMinimizeToTray = s.MinimizeToTrayOnClose;
        SettingNotifications = s.ShowNotifications;
        SettingSilentGaming = s.SilentGamingMode;
        SettingAutoDetectGames = s.AutoDetectGames;
        SettingBatterySaver = s.BatterySaverMode;
        SettingDarkTheme = s.DarkTheme;
        SettingReducedMotion = s.ReducedMotion;
        SettingRetentionDays = s.RetentionDays;
        SettingRedactShareCards = s.RedactShareCardsByDefault;
        SettingRedactExports = s.RedactUsernamesInExports;
        SettingCustomPresentMonPath = s.CustomPresentMonPath ?? "";
        SettingExcludedAppsText = string.Join(", ", s.ExcludedApplications);
        HotkeyBadge = $"{s.HotkeyModifiers}+{s.HotkeyKey}";
    }

    private void RefreshLeakWatchAndImpact()
    {
        LeakAlerts.Clear();
        foreach (var a in _engine.GetMemoryLeakAlerts()) LeakAlerts.Add(a);

        BackgroundImpact.Clear();
        foreach (var item in _impactAnalyzer.Rank(_engine.CaptureSnapshot(), SavedIncidents.ToList(), _settingsService.Current.ExcludedApplications))
        {
            BackgroundImpact.Add(item);
        }
    }

    private async Task LoadBookmarksAsync()
    {
        var list = await _repo.GetBookmarksAsync();
        Bookmarks.Clear();
        foreach (var b in list) Bookmarks.Add(b);
    }

    private async Task LoadGamingSessionsAsync()
    {
        var list = await _repo.GetGamingSessionsAsync();
        GamingSessions.Clear();
        foreach (var g in list) GamingSessions.Add(g);
        if (SelectedGamingSession is null && list.Count > 0)
        {
            var s = list[0];
            SelectedGamingSession = s;
            GamingAvgFps = s.AverageFps.HasValue ? $"{s.AverageFps:F1}" : "—";
            GamingLow1Fps = s.OnePercentLowFps.HasValue ? $"{s.OnePercentLowFps:F1}" : "Needs ≥100f";
            GamingLow01Fps = s.PointOnePercentLowFps.HasValue ? $"{s.PointOnePercentLowFps:F1}" : "Needs ≥1000f";
            GamingStutters = $"{s.MicrostutterCount} micro / {s.MajorStutterCount} major";
            GamingFrameTimes = s.FrameSamples.TakeLast(180).Select(f => (double?)f.FrameTimeMs).ToArray();
        }
    }

    private async Task LoadComparisonSessionsAsync()
    {
        var list = await _repo.GetComparisonSessionsAsync();
        ComparisonSessions.Clear();
        foreach (var c in list) ComparisonSessions.Add(c);
        if (CompareBefore is null && list.Count >= 2) CompareBefore = list[1];
        if (CompareAfter is null && list.Count >= 1) CompareAfter = list[0];
    }

    private static int FindNearest(IReadOnlyList<PerformanceSample> arr, DateTime target)
    {
        int best = -1;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < arr.Count; i++)
        {
            double d = Math.Abs((arr[i].TimestampUtc - target).TotalSeconds);
            if (d < bestDiff) { bestDiff = d; best = i; }
        }
        return best;
    }

    public void Dispose() => _playbackTimer.Stop();
}
