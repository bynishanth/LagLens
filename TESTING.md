# LagLens — Testing & Validation Report

> Every test result listed below was actually executed in this repository. Items not yet tested on live hardware are listed honestly in **Not Yet Verified**.

## 1. Automated Test Suite (`LagLens.Tests` — xUnit, Release)

Command:
```powershell
dotnet build LagLens.sln -c Release --no-restore
dotnet test LagLens.sln -c Release --no-build
```

Observed output (`2026-12-22`):
- **Build:** `0 Warning(s), 0 Error(s)`
- **Tests:** `Passed! - Failed: 0, Passed: 16, Skipped: 0, Total: 16, Duration: 1 s`

| Test | Category | Result |
| :--- | :--- | :--- |
| `RingBufferTests.Push_OverwritesOldestInChronologicalOrder` | Circular buffer | Passed |
| `RingBufferTests.Resize_PreservesNewestItems` | Circular buffer | Passed |
| `RingBufferTests.ThreadSafety_ConcurrentPushAndSnapshot` | Concurrency | Passed |
| `GapAndDetectionTests.SampleGapTracker_DetectsResumeAndDelayedSample` | Monotonic timestamps & sleep/resume gaps | Passed |
| `GapAndDetectionTests.LagDetection_DistinguishesExitedProcessWithPidReuse` | Process identity `(PID, CreationTime)` & exited attribution | Passed |
| `GapAndDetectionTests.LagDetection_DistinguishesHighRamWithoutPagingVsExcessivePaging` | High utilization vs lag differentiation | Passed |
| `GapAndDetectionTests.LagDetection_NeverReplacesUnavailableMetricsWithZero` | Missing measurements | Passed |
| `GapAndDetectionTests.LagDetection_DetectsSingleCoreBottleneckAndDiskLatencySeverity` | Single-core & NVMe latency severity | Passed |
| `GapAndDetectionTests.MemoryLeakWatcher_DetectsMonotonicGrowthAndIgnoresFlatUsage` | Memory Leak Watch (`R²` regression) | Passed |
| `GamingAndAnalyticsTests.FrameSampleParser_ParsesBothV1AndV2CsvSchemas` | PresentMon v1/v2 CSV parsing | Passed |
| `GamingAndAnalyticsTests.GamingMetricsCalculator_ComputesLowsAndCorrelatesDiskStutter` | FPS / 1% low / 0.1% low / stutter correlation | Passed |
| `GamingAndAnalyticsTests.SessionComparator_WarnsOnPowerSourceChangeAndDurationMismatch` | Before/After comparability warnings | Passed |
| `GamingAndAnalyticsTests.Exporters_ProtectCsvAndEmitValidPdfHeaderAndRedaction` | CSV formula neutralization, privacy redaction, PDF 1.4 | Passed |
| `PersistenceAndIntegrationTests.SqliteRepository_RoundTripsIncidentsBookmarksAndClearHistory` | SQLite CRUD, GZip replay blob, clear history | Passed |
| `PersistenceAndIntegrationTests.HotkeyParsing_MatchesExpectedWin32ModifiersAndKeys` | Win32 hotkey modifier/VK parsing | Passed |
| `PersistenceAndIntegrationTests.LiveCollector_CapturesRealCpuRamDiskAndBoundedCpuWorkload` | Real live Win32/PDH collector + bounded CPU workload | Passed |

## 2. Live Runtime & Hardware Checks Performed
- **Real Telemetry & Exited-Process Replay (`--capture-screenshots`):**
  - Launched `LagLens.exe` live against Windows 11 Build 26300 (`Intel i7-13620H`, `16 GB RAM`, `Intel UHD Graphics`, NVMe + USB HDD, `125% DPI`).
  - Verified live CPU (`68–86%`), RAM (`72–74%`), shared GPU memory (`0.9–1.0 GB`, dedicated honestly shown as `—`), per-physical-disk readout (`0 C: D:`, `1 E:`), paging (`Pages/sec`), AC power (`AC • 77%`), and real LagLens Self-Monitoring.
  - Observed LagLens automatically catch a real **Multi-Resource Performance Spike** (`OneDrive.Sync.Service` disk activity hitting `100%` alongside multiple short-lived `git.exe` processes that exited before replay and were accurately preserved and marked **`Closed`**!).
- **Visual UI Inspection:**
  - Inspected all 6 live rendered screenshots via image viewer and caught/fixed: stretched `DockPanel` header buttons, clipped `Save Incident` button in `Instant Replay`, compressed process table in `ReplayOverlayWindow`, hardcoded `Overview` sidebar highlight, `Bookmark` ComboBox default string mismatch (`"App Opened"` → `"Application Opened"`), tight text spacing in `Smart Recommendations` and `Background App Impact`, and transparent window-root background in screenshot rendering.
- **Intel PresentMon `2.6.1` Unelevated Probe:**
  - Executed `presentmon.exe --output_stdout --v1_metrics --stop_existing_session --no_console_stats --session_name LagLensProbe --timed 2` unelevated.
  - Observed exact stderr: `error: failed to start trace session: access denied. PresentMon requires either administrative privileges or to be run by a user in the "Performance Log Users" user group.`
  - Confirmed `PresentMonCaptureService.ReadStderrLoop` matches this exact error string and surfaces actionable `net localgroup` instructions (especially important on Windows 11 Home, which omits `compmgmt.msc` Local Users & Groups).
- **Release Background Benchmark:**
  - Executed `scripts\run-benchmarks.ps1 -DurationSeconds 20` (see [BENCHMARKS.md](BENCHMARKS.md)): **0.565% avg CPU**, **76.8 MB avg private memory**, **134.0 MB avg working set**.
- **NuGet Vulnerability Audit:**
  - Upgraded transitive `SQLitePCLRaw.bundle_e_sqlite3` from `2.1.11` to `3.0.3`, resolving high-severity advisory `GHSA-2m69-gcr7-jv3q` (`NU1903`) with zero remaining warnings.

## 3. Not Yet Verified (Documented Honestly)
- **Live elevated / `Performance Log Users` PresentMon capture inside a DirectX/Vulkan game:** Machine is currently running unelevated and not in `Performance Log Users`. Parser and correlation logic are verified via automated tests; end-to-end live game capture should be validated after running `net localgroup "Performance Log Users" "%USERNAME%" /add` and signing out/in.
- **Interactive global `Ctrl+Shift+Space` keypress after full OS reboot / IME conflicts:** `RegisterHotKey` host HWND lifecycle and parser are implemented and verified without error on startup; physical multi-monitor drag/hot-plug behavior and physical sleep/resume transitions were not exercised interactively during this automated session.
- **Long-duration (multi-hour) soak test:** Memory Leak Watch regression math is unit-tested on a 45-minute synthetic time series; a real 24-hour tray soak test should be executed prior to major public announcement.
