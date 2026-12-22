# LagLens — Software Architecture

> Tagline: **"Rewind your PC's performance."**
> Target: Windows 11 x64 (Windows 10 compatible), .NET 10 LTS, WPF, MVVM, Offline-First, Zero Drivers.

---

## 1. Architectural Principles

1. **Collector Isolation:** Monitoring runs on a dedicated background worker (`MonitoringEngine`) decoupled from the WPF Dispatcher. Even if the UI thread is busy or hidden, rolling capture continues without interruption.
2. **Fixed-Size Zero-Churn Buffers:** Rolling history lives strictly in a fixed-capacity ring buffer (`RingBuffer<PerformanceSample>`). No continuous disk writes occur during normal background operation.
3. **Truthful Missing Data:** Unavailable or failed counters remain `double.NaN` / `null` (`double?`) and missed ticks emit explicit gap markers (`IsGap = true`). Never substitute `0` for unavailable metrics.
4. **Composite Process Identity:** Every process is keyed by `ProcessKey(int Pid, long CreationTimeFileTime)` so recycled PIDs never corrupt historical attribution.
5. **Zero Rendering When Hidden:** Closing to tray hides the window and pauses chart invalidation timers—keeping background GPU usage at ~0%.
6. **Clean Layered Separation:** `LagLens.Core` has **zero WPF/WinForms references**, enabling fast, deterministic `xUnit` testing on CI and local machines.

---

## 2. High-Level System Architecture

```mermaid
flowchart TD
    subgraph OS["Windows Native Layer (User Mode, No Kernel Drivers)"]
        K32["kernel32 / psapi<br/>GetSystemTimes, GlobalMemoryStatusEx,<br/>GetPerformanceInfo, GetSystemPowerStatus"]
        PDH["pdh.dll (PdhAddEnglishCounterW)<br/>Per-Core CPU, PhysicalDisk, GPU Engines,<br/>GPU Adapter/Process Mem, Pages/sec"]
        NET["iphlpapi / NetworkInterface<br/>Adapter Delta Upload/Download"]
        PROC["Toolhelp32 + OpenProcess<br/>Process CPU, RAM, I/O, CreationTime"]
        PM["Optional: PresentMon.exe (ETW CLI)<br/>FrameTime, FPS, CPUBusy/GPUBusy"]
        HK["user32.dll<br/>RegisterHotKey (WM_HOTKEY)"]
    end

    subgraph Core["LagLens.Core (.NET 10 Class Library, Pure Logic)"]
        MON["MonitoringEngine<br/>(Monotonic Stopwatch Loop + Adaptive Sampling)"]
        RB["RingBuffer&lt;PerformanceSample&gt;<br/>(30s / 60s / 2m / 5m Circular Buffer)"]
        DET["LagDetectionEngine<br/>(Baselines + Thresholds + Cooldown + Merging)"]
        EXP["ExplanationEngine<br/>(Plain-English Rules + Confidence + Evidence)"]
        ANL["Analytics Services<br/>(Lag Fingerprints, Memory Leak Watch,<br/>Background Impact, Session Comparator, Reports)"]
        GM["GamingSessionMonitor<br/>(PresentMon Stream Parser + Stutter Correlation)"]
        SELF["SelfMonitor<br/>(LagLens Own CPU / RAM / I/O)"]
    end

    subgraph Infra["LagLens.Infrastructure"]
        STORE["IncidentRepository (SQLite)<br/>Batched Writes, Retention, Clear History"]
        CFG["SettingsService (JSON)<br/>%LOCALAPPDATA%/LagLens/settings.json"]
        EXPORT["Export Services<br/>CSV, JSON, Pure-C# Vector PDF 1.4"]
    end

    subgraph UI["LagLens.App (WPF .NET 10 + WinForms NotifyIcon)"]
        TRAY["SystemTrayService + GlobalHotkeyService"]
        OVL["ReplayOverlayWindow<br/>(Compact Floating Instant Replay, ESC dismiss)"]
        MAIN["MainWindow (Shell Navigation)<br/>Overview, Instant Replay, Incidents,<br/>Gaming, Compare, Weekly Reports, Settings"]
        CHARTS["Custom Vector Controls<br/>(TimelineChartControl, SparklineControl,<br/>ShareCardRenderer via RenderTargetBitmap)"]
    end

    K32 --> MON
    PDH --> MON
    NET --> MON
    PROC --> MON
    SELF --> MON
    MON --> RB
    RB --> DET
    DET --> EXP
    MON --> ANL
    PM --> GM
    GM --> RB
    GM --> STORE
    HK --> TRAY
    TRAY -->|"Freeze Snapshot Copy"| RB
    TRAY --> OVL
    RB -->|"Read-only Snapshot"| OVL
    RB --> MAIN
    EXP --> OVL
    EXP --> STORE
    ANL --> STORE
    CFG --> MON
    CFG --> UI
    STORE --> EXPORT
    MAIN --> CHARTS
    OVL --> CHARTS
```

---

## 3. Instant Replay Hotkey Flow

```mermaid
sequenceDiagram
    participant User
    participant Win32 as RegisterHotKey (HwndSource)
    participant Engine as MonitoringEngine
    participant Buffer as RingBuffer
    participant Diag as LagDetection + Explanation
    participant Overlay as ReplayOverlayWindow

    User->>Win32: Press Ctrl+Shift+Space
    Win32->>Buffer: SnapshotCopy() (thread-safe O(N), N<=300)
    Note over Engine,Buffer: Background sampling continues independently
    Buffer->>Diag: AnalyzeMostRecentAnomaly(snapshot)
    Diag-->>Overlay: IncidentDiagnosis + peak timestamp
    Overlay->>Overlay: Open on cursor monitor (DPI-aware), highlight anomaly
    User->>Overlay: Scrub timeline / inspect exited processes
    alt Save Incident
        Overlay->>Store: SaveIncidentAsync(snapshot + diagnosis)
    else Dismiss
        User->>Overlay: Press ESC (hides window, stops chart rendering)
    end
```

---

## 4. Solution & Project Structure

```text
laglens/
├── LagLens.sln
├── global.json                        # Pins .NET 10 SDK (or major rollForward)
├── Directory.Build.props              # Shared version, nullable, analyzers, MIT metadata
├── .github/workflows/ci.yml           # Automated build, unit tests, artifact check
├── src/
│   ├── LagLens.Core/                  # Zero UI dependencies (net10.0-windows)
│   │   ├── Models/                    # PerformanceSample, ProcessSnapshot, ProcessKey,
│   │   │                              # Incident, Diagnosis, Bookmark, GamingSession,
│   │   │                              # LagFingerprint, ComparisonResult, AppSettings
│   │   ├── Buffers/                   # RingBuffer<T>
│   │   ├── Diagnostics/               # LagDetectionEngine, RollingBaseline,
│   │   │                              # ExplanationEngine, ConfidenceEvaluator,
│   │   │                              # MemoryLeakWatcher, LagFingerprintAnalyzer,
│   │   │                              # BackgroundImpactAnalyzer, RecommendationEngine,
│   │   │                              # SessionComparator, ReportGenerator
│   │   ├── Gaming/                    # FrameSampleParser (PresentMon v1/v2 CSV),
│   │   │                              # GamingMetricsCalculator, StutterCorrelator
│   │   ├── Monitoring/                # IMetricsCollector, SampleGapTracker, SelfMonitor,
│   │   │                              # MonitoringEngine, ProcessIdentityTracker
│   │   ├── Storage/                   # IIncidentRepository, ISettingsService,
│   │   │                              # PrivacyRedactor
│   │   └── Export/                    # CsvExporter, JsonExporter, VectorPdfWriter
│   ├── LagLens.Windows/               # Native Win32/PDH/PresentMon collectors (net10.0-windows)
│   │   ├── Native/                    # Safe NativeMethods (kernel32, psapi, user32, pdh,
│   │   │                              # iphlpapi, shell32)
│   │   ├── Collectors/                # NativeCpuMemoryCollector, PdhMetricsCollector,
│   │   │                              # NetworkCollector, ProcessSnapshotCollector,
│   │   │                              # PowerSensorCollector, CompositeMetricsCollector
│   │   ├── Gaming/                    # PresentMonLocator, PresentMonProcessRunner
│   │   ├── Infrastructure/            # SqliteIncidentRepository, JsonSettingsService,
│   │   │                              # StartupManager (HKCU Run opt-in)
│   │   └── Interop/                   # GlobalHotkeyService, SystemEventsWatcher (sleep/resume)
│   └── LagLens.App/                   # WPF UI Shell + Tray + Overlay (net10.0-windows)
│       ├── Assets/                    # LagLens.ico, vector Logo Geometry
│       ├── Themes/                    # Dark.xaml, Light.xaml, Controls.xaml, Typography.xaml
│       ├── Controls/                  # TimelineChartControl, SparklineControl,
│       │                              # MetricGaugeCard, ShareCardVisual
│       ├── Services/                  # SystemTrayService, NavigationService,
│       │                              # ShareCardExporter, DialogService
│       ├── ViewModels/                # MainViewModel, OverviewViewModel,
│       │                              # InstantReplayViewModel, IncidentsViewModel,
│       │                              # GamingViewModel, CompareViewModel,
│       │                              # WeeklyReportsViewModel, SettingsViewModel,
│       │                              # ReplayOverlayViewModel
│       ├── Views/                     # MainWindow, ReplayOverlayWindow, *View.xaml
│       └── App.xaml / App.xaml.cs     # Single-instance mutex, DI wiring, clean disposal
├── tests/
│   └── LagLens.Tests/                 # xUnit tests (unit + safe bounded integration tests)
├── installer/
│   └── LagLens.iss                    # Inno Setup 6 per-user installer script
├── scripts/
│   ├── build-release.ps1              # Test + Release publish (self-contained + ZIP + installer)
│   └── run-benchmarks.ps1             # Overhead benchmark harness (CPU, RAM, disk writes)
├── docs/screenshots/                  # Real captured app screenshots
├── README.md
├── RESEARCH.md
├── ARCHITECTURE.md
├── PRIVACY.md
├── CONTRIBUTING.md
├── CHANGELOG.md
├── TESTING.md
├── BENCHMARKS.md
└── THIRD_PARTY_NOTICES.md
```

---

## 5. Data Model & SQLite Schema (`%LOCALAPPDATA%\LagLens\laglens.db`)

Raw 1-second samples remain **in memory only** unless the user saves an incident, creates a snapshot comparison session, or finishes a gaming session.

Tables:
1. `incidents` — `id (TEXT PK)`, `started_utc`, `ended_utc`, `peak_utc`, `severity`, `incident_type`, `confidence`, `title`, `summary`, `explanation`, `recommended_action`, `affected_resources_json`, `evidence_json`, `peak_cpu`, `peak_ram_pct`, `peak_disk_pct`, `peak_disk_latency_ms`, `peak_gpu_pct`, `peak_net_mbps`, `fingerprint_key`, `is_user_saved`, `samples_blob_json` (zlib-compressed JSON of the frozen replay window for Time Machine replay).
2. `daily_stats` — `day_utc (TEXT PK)`, `monitored_seconds`, `sample_count`, `incident_count`, `avg_cpu`, `peak_cpu`, `avg_ram_pct`, `peak_ram_pct`, `avg_disk_pct`, `peak_disk_latency_ms`, `avg_gpu_pct`, `peak_gpu_pct`, `top_bottleneck`, `app_incident_counts_json`.
3. `bookmarks` — `id`, `timestamp_utc`, `label`, `category`, `notes`, `metrics_json`.
4. `gaming_sessions` — `id`, `process_name`, `started_utc`, `ended_utc`, `duration_sec`, `avg_fps`, `low_1_fps`, `low_01_fps`, `frame_time_stddev_ms`, `microstutter_count`, `major_stutter_count`, `avg_cpu`, `avg_gpu`, `avg_ram_pct`, `avg_vram_shared_mb`, `capture_source`, `summary`, `stutters_json`, `frame_series_blob_json`.
5. `comparison_sessions` — `id`, `name`, `tag`, `created_utc`, `duration_sec`, `power_state`, `summary_json`, `samples_blob_json`.
6. `app_impact_events` — `id`, `timestamp_utc`, `process_name`, `exe_name`, `incident_id`, `cpu_pct`, `ram_bytes`, `io_bytes_per_sec`, `disk_active_pct`.
7. `schema_version` — simple integer migration tracking.

SQLite uses `Journal Mode=WAL`, batched flush on incident save or periodic 60-second aggregate rollup, and enforces configurable retention (7 / 30 / 90 / 365 days) plus a one-click **Clear All History** action.

---

## 6. Diagnostic Engine Design

### 6.1 Rolling Baseline + Anomaly Detection
- Tracks sliding exponentially weighted / median baseline per metric over the buffer (excluding active incident windows to avoid baseline drift).
- Fires an incident candidate only when **both** conditions hold:
  1. Absolute or relative threshold breached (scaled by user Sensitivity: Low / Balanced / High).
  2. Sustained minimum duration (e.g., ≥ 2 consecutive samples for disk/CPU saturation, ≥ 3s for memory pressure/paging, ≥ 250ms single-frame jump for gaming) **or** extreme rate-of-change spike.
- **Cooldown & Merging:** Related incidents of the same or causally linked type within 10s merge into a single multi-resource incident (retaining the peak timestamp and max severity).
- **High Utilization vs Actual Lag Distinction:**
  - *CPU 90% in a user-focused compiler/video render with low latency* → labeled informational/Medium ("High sustained CPU load") rather than Critical system freeze unless sampling lag, paging, or foreground starvation is observed.
  - *RAM 88% with `Pages/sec` ≈ 0* → Low/Medium ("High memory usage, minimal paging").
  - *RAM 90% with `Pages/sec` > 500* → High ("Memory pressure with active paging").
  - *Disk active 100% with latency > 50 ms* → High ("Disk saturation causing delayed I/O").
  - *Disk throughput high with latency < 5 ms on NVMe* → Low/Medium ("Heavy sequential disk transfer, responsive latency").

### 6.2 Confidence Grading
- **High:** Multiple corroborating signals align tightly (e.g., physical disk 99% + latency > 40ms + single non-excluded process generating > 60% of delta I/O across the exact interval; or PresentMon frame spike coincident with GPU/disk spike).
- **Medium:** Strong temporal correlation with partial attribution (e.g., Windows Update/Defender/multiple apps sharing disk I/O, or protected system process unreadable).
- **Low:** Single weak signal, brief spike, missing counters, or insufficient process visibility. Explicitly states *"Correlation observed; insufficient evidence to isolate a single cause."*

### 6.3 Memory Leak Watch
- Operates on a separate 10-minute rolling downsampled history (max 1 point/min per `(PID, CreationTime)` over up to 24 hours).
- Flags a process only after ≥ 30 minutes of observation with monotonic upward private-bytes slope (R² ≥ 0.80 and net growth ≥ 200 MB or ≥ 25% of baseline, configurable) — explicitly worded as *"Possible memory growth requiring investigation"*.

---

## 7. Performance Budgets (Release Mode Targets)

| Metric | Target Budget (Background Tray Mode) |
| :--- | :--- |
| Average CPU | `< 1.0%` |
| Private Working Set / RAM | `< 80 MB` (target 40–65 MB) |
| Background Disk Writes | Minimal (~0 B/s idle; batched 60s aggregate flush only when stats change) |
| Hidden GPU Rendering | `0%` (chart timers & invalidations stop while hidden) |
| Overlay Open Time | `< 150 ms` warm |
| Network Activity | `0 bytes` (strictly offline) |
| Continuous WMI Queries | `0` |

---

## 8. Development Checklist

- [ ] **Phase 0:** `RESEARCH.md`, `ARCHITECTURE.md`, environment verified, plan approved, tooling ready (`.NET 10 SDK`, `Inno Setup 6`, optional `PresentMon`).
- [ ] **Milestone 1 (MVP):** Solution scaffold, `RingBuffer<T>`, `NativeCpuMemoryCollector`, `PdhMetricsCollector` (disk + per-core), `ProcessSnapshotCollector` (`PID + CreationTime`), `MonitoringEngine`, `LagDetectionEngine`, `ExplanationEngine`, `GlobalHotkeyService` (`Ctrl+Shift+Space`), `ReplayOverlayWindow`, `TimelineChartControl`, `SystemTrayService`, minimal `MainWindow`. Verify acceptance test: CPU workload → stop → wait 10s → hotkey catches exited process!
- [ ] **Milestone 2 (Full Monitoring):** GPU engine/memory PDH, Network throughput, Power/Battery status, optional thermal probe, SQLite `IncidentRepository`, `Incidents`, `WeeklyReports`, `Compare` (`SessionComparator`), `Settings`, CSV/JSON/Vector PDF exporters, custom LagLens icon & Dark/Light Fluent themes.
- [ ] **Milestone 3 (Gaming Mode):** `PresentMonLocator`, `PresentMonProcessRunner`, v1/v2 CSV parser, FPS / 1% low / 0.1% low / stutter detector, system resource correlation, silent gaming recording, auto-detection, session summary, honest fallback UI when unprivileged/missing.
- [ ] **Milestone 4 (Premium Features):** Lag Fingerprints, Performance Time Machine, Background App Impact (with transparent formula), Memory Leak Watch, Smart Recommendations, Performance Bookmarks, Share Card PNG with auto privacy redaction, LagLens Self-Monitoring.
- [ ] **Milestone 5 (Production Release):** UI polish + accessibility (keyboard nav, focus states, reduced motion, contrast), overhead optimization & Release benchmarks (`BENCHMARKS.md`), full `xUnit` suite + integration validation (`TESTING.md`), screenshot capture from live app, GitHub docs (`README.md`, `PRIVACY.md`, `CONTRIBUTING.md`, `CHANGELOG.md`, `THIRD_PARTY_NOTICES.md`), CI workflow, self-contained `win-x64` EXE, portable ZIP, Inno Setup installer.
