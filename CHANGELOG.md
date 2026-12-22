# Changelog

All notable changes to LagLens are documented in this file.

## [1.0.0] - 2026-12-22

### Added
- **Instant Performance Replay:** Fixed-capacity circular in-memory ring buffer (`30s / 60s / 2m / 5m`), `1s` default sampling with optional `500 ms` high-resolution mode, monotonic timestamps, and explicit gap tracking for sleep/resume or severe freezes.
- **Native Windows Telemetry (Zero Drivers, Zero Continuous WMI):**
  - Total CPU (`GetSystemTimes`), per-core CPU (`PdhAddEnglishCounterW` — localized Windows safe).
  - Physical RAM, available memory, commit charge (`GlobalMemoryStatusEx` / `GetPerformanceInfo`), and paging (`Pages/sec`).
  - Per-physical-disk active time, read/write speeds, transfer latency, and queue depth.
  - Integrated and discrete GPU engine utilization plus dedicated and shared GPU memory.
  - Network upload/download throughput across active physical/Wi-Fi adapters.
  - AC/battery power status and transparent **LagLens Self-Monitoring**.
  - Per-process snapshots keyed by composite `(PID, CreationTimeFileTime)` to handle PID reuse and preserve exited processes.
- **Global Instant Replay Hotkey (`Ctrl+Shift+Space`):** Win32 `RegisterHotKey` with `MOD_NOREPEAT`, conflict handling, customizable binding, hidden host HWND for tray-mode reliability, and cursor-monitor DPI-aware floating overlay dismissed with `ESC`.
- **Intelligent Offline Diagnostic & Explanation Engines:** Rolling median baselines + sensitivity thresholds + duration checks + cooldown merging, plain-English reports with *What happened*, *Possible cause*, *Active processes*, *Confidence (High/Medium/Low)*, and *Recommended action*, plus explicit distinction between high utilization and lag (e.g., RAM cache vs active paging, fast NVMe transfer vs high latency).
- **Interactive Vector Timeline Replay:** Custom WPF `DrawingContext` + `StreamGeometry` chart with draggable playhead, play/pause playback, Shift+drag zoom, gap bands, severity highlights, peak dot, hover tooltips, and synchronized exited-process inspection.
- **Gaming Mode (Intel PresentMon ETW):** Non-injecting v1/v2 CSV parser and subprocess capture computing Average FPS, 1% low, 0.1% low (when sufficient frames exist), consistency, micro/major stutter correlation against system metrics, silent notification mode, and honest privilege/availability fallback.
- **History, Analytics & Exports:** Local SQLite (`WAL` mode) storage with retention & wipe, **Lag Fingerprints**, **Performance Time Machine**, **Background App Impact** (transparent 0–100 formula), **Memory Leak Watch**, **Smart Recommendations**, **Performance Bookmarks**, **Before & After Comparison** (with comparability warnings), privacy-redacted **PNG Share Cards**, CSV (formula-injection protected), JSON, and pure-C# **Vector PDF 1.4** weekly reports.
- **UI, Tray & Packaging:** Dark and Light themes, original multi-resolution LagLens icon, `NotifyIcon` system tray menu, opt-in startup (`HKCU\...\Run`), single-instance guard, self-contained `win-x64` build, portable ZIP, Inno Setup 6 per-user installer, and GitHub Actions CI workflow.
