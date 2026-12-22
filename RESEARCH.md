# LagLens — Research & Technical Feasibility Study

> Tagline: **"Rewind your PC's performance."**
> Date: 2026-12-22
> Scope: Phase 0 research into Windows performance monitoring utilities, community pain points, native APIs, licensing, and the target hardware environment.

---

## 1. Executive Summary

When a Windows PC stutters, freezes, or spikes to 100% disk/CPU utilization, users instinctively press `Ctrl+Shift+Esc` to open Task Manager. By the time Task Manager initializes and renders, the offending workload has often ended ("Schrödinger's CPU"), and Task Manager itself consumes resources during startup and can freeze under heavy load.

Existing tools split into two extremes:
- **Live monitors** (Task Manager, Process Explorer) show *right now*, not *8 seconds ago*, and lose process attribution once a short-lived process exits.
- **Forensic / benchmarking tools** (Process Monitor, WPR/WPA, PerfMon, HWiNFO, CapFrameX) require manual setup, ring-0 drivers, or continuous logging that introduces overhead, DPC latency, or multi-gigabyte traces.

**LagLens** fills the missing middle ground: an **always-on, zero-driver, offline circular-buffer performance DVR** with an instant replay hotkey (`Ctrl+Shift+Space`), `PID + CreationTime` historical process attribution, explainable plain-English lag diagnosis, optional Intel PresentMon frame-time correlation, and transparent self-monitoring.

---

## 2. Competitive Analysis of Existing Tools

| Tool | Primary Strength | Key Limitations for Lag Investigation | Typical Overhead / Footprint | Community Complaints (Reddit / GitHub) |
| :--- | :--- | :--- | :--- | :--- |
| **Windows Task Manager** | Built-in, familiar UI, modern Windows 11 styling, GPU engine view. | No rolling rewind history; launches *after* the lag spike ends; loses exited processes; displays *Processor Utility* (turbo-scaled) rather than raw CPU time so process columns may not reconcile neatly with total CPU. | Spikes CPU on launch; UI thread can stall/freeze when system hits 100% load. | "Schrödinger's CPU" (usage drops when opened); freezes during 100% CPU/disk lockouts; cannot replay 10 seconds ago. |
| **Process Explorer** (Sysinternals) | Deep live tree view, DLL/handle inspection, thread stacks, GPU graphs. | Live-focused only; no interactive historical timeline replay or automated lag explanations; default polling interval misses brief micro-stutters. | Low-moderate at 1s refresh; higher when polling many handles/threads or lower refresh intervals. | Excellent live triage tool, but users still ask how to see *what ran 15 seconds ago* and exited. |
| **Process Monitor** (ProcMon) | Exhaustive file system, registry, and process/thread event capture. | Massive event flood; continuous unattended logging rapidly consumes RAM/disk; requires kernel filter driver & elevation. | High; tracing overhead itself can trigger or amplify stutter on busy systems. | Cannot be left running all day as a background lag recorder; steep filtering curve. |
| **Windows Performance Recorder (WPR / WPA)** | Gold-standard ETW kernel tracing for DPC/ISR, CPU scheduling, disk I/O waits. | Manual start/stop tracing; complex WPA learning curve; traces balloon quickly in size; requires elevation for kernel providers. | Moderate during capture; large disk/RAM buffers for trace ring files. | Overwhelming for everyday users who just want to know *why their laptop froze for 4 seconds*. |
| **AppControl** (Consumer Monitor) | Modern Task Manager alternative with historical graphs (up to 3 days), firewall/startup tools, privacy alerts, optional AI/MCP integration. | Broader security/firewall/control surface than a focused instant-replay DVR; optional AI/MCP adds external/assistant complexity rather than pure zero-config offline explanations. | Background service + persistent history storage. | Users want ultra-light, focused, offline-first diagnostics without bloat or extra firewall/blocking behavior. |
| **Intel PresentMon (v2.x)** | Accurate ETW-based frame-time capture (`FrameTime`, `MsBetweenPresents`, `CPUBusy`, `CPUWait`, `GPUBusy`) without injecting code into games; **MIT licensed**. | CLI/overlay focused on graphics telemetry; no general PC incident replay, plain-English diagnosis, or historical background-app correlation; ETW capture requires admin or *Performance Log Users* membership. | Very low for frame capture (event-driven ETW); service model aggregates GPU telemetry when running. | Access denied / `failed to start trace session` for standard users unless added to *Performance Log Users* or elevated; `<unknown>` process names without permissions. |
| **HWiNFO64** | Unmatched motherboard/CPU/GPU/NVMe hardware sensor breadth (temps, voltages, power, throttling flags). | Uses low-level ring-0 driver; fast polling can cause DPC latency spikes/audio crackle and keep laptop dGPUs awake, hurting idle battery life; no incident replay UX or plain-English lag explanations. | Depends heavily on sensor list & polling interval; can wake dGPUs on laptops. | High DPC latency warnings on aggressive polling; laptop battery drain; driver conflicts with strict anti-cheat/core isolation updates. |
| **MSI Afterburner (+ RTSS)** | Iconic real-time in-game OSD, GPU tuning/fan curves. | RTSS overlay injection/hooking conflicts with some games/anti-cheat or other monitoring tools; aggressive sensor polling (e.g., GPU power) can cause micro-stutters; no historical rewind or system bottleneck explanations. | Low-moderate, varies with polled sensors and RTSS hook behavior. | Broken/conflicting RTSS overlays when combined with HWiNFO/CapFrameX; occasional frame-time spikes from sensor polling. |
| **CapFrameX** | Dedicated game benchmarking, 1%/0.1% lows, stutter charts, session comparison. | Benchmarking-oriented (not a continuous system-wide lag DVR); typically pairs with RTSS for OSD; focused on games rather than desktop freezes, disk spikes, or browser leaks. | Light during capture compared to continuous sensor suites; adds RTSS dependency for OSD. | Overlay conflicts with Afterburner/RTSS; sensor refresh desync when pulling from multiple backends. |
| **Windows Performance Monitor (PerfMon)** | Built-in PDH Data Collector Sets, `.blg` binary logs, `logman` automation. | Clunky MMC UI; no instant replay hotkey; wildcard `\Process(*)` overhead if sampled aggressively; known DCS HTML report failures and wildcard quirks; no plain-English narrative or exited-process replay view. | Low at 5–15s intervals; significant CPU/I/O if polling all wildcard instances at sub-second rates. | Wildcard counter quirks showing only `_Total`; broken scheduled HTML reports; disk bloat without strict circular log caps. |

### Note on "AppControl" Disambiguation
Windows ecosystem documentation uses "AppControl" for two distinct products:
1. **AppControl (consumer performance utility)** — positioned as a modern Task Manager replacement with historical tracking, app blocking/firewall, sensor privacy alerts, and optional MCP integration.
2. **Microsoft App Control for Business (formerly WDAC)** — enterprise code-integrity allowlisting policy engine, which can interfere with third-party monitoring utilities that load unsigned or ring-0 kernel drivers.

By operating **strictly in user mode with zero custom kernel drivers**, LagLens avoids WDAC/App Control for Business conflicts, core isolation issues, and anti-cheat risks.

---

## 3. What Makes LagLens Unique

1. **Instant Replay UX, Not a Live Dashboard:** Circular fixed-size in-memory ring buffer (30s / 60s / 2m / 5m) paired with `Ctrl+Shift+Space` global hotkey that immediately freezes a copy of the buffer and highlights the exact anomaly timestamp—while background monitoring continues uninterrupted on a separate worker thread.
2. **Accurate Exited-Process Attribution:** Tracks every process by composite identity `(PID, CreationTimeUtcFileTime)` to eliminate PID reuse bugs and retain historical metrics even after a short-lived culprit process has closed.
3. **Explainable, Offline, Rule-Based Diagnosis:** Every incident reports *What happened, When, Duration, Affected resources, Active processes, Possible explanation, Supporting evidence, Confidence (High/Medium/Low), and Recommended action*—never claiming certainty from mere correlation and never requiring cloud AI or API keys.
4. **Zero Drivers, Zero Injection, Zero Telemetry:** Pure documented Win32 + PDH (`PdhAddEnglishCounterW`) + optional non-injecting Intel PresentMon ETW CLI capture. Completely safe alongside anti-cheat and Windows 11 security features (HVCI/WDAC).
5. **Differentiating Analytics:** Lag Fingerprints (recurring pattern clustering), Performance Time Machine (reopen saved incidents in the timeline), Background App Impact (transparent formula ranking), Memory Leak Watch (long-session monotonic slope check), Performance Bookmarks, privacy-redacted PNG Share Cards, and live LagLens Self-Monitoring.

---

## 4. Technical & API Findings

### 4.1 Native Windows Telemetry APIs (Language-Neutral & Low Overhead)
- **Total CPU:** `GetSystemTimes` (documented `kernel32.dll`, delta idle/kernel/user; note kernel includes idle).
- **Per-Core CPU:** `PdhAddEnglishCounterW("\\Processor Information(*)\\% Processor Time")` (fallback: `\Processor(*)\% Processor Time`), using English paths so it works identically on localized Windows installs (German, French, Japanese, etc.). Note: `NtQuerySystemInformation(SystemProcessorPerformanceInformation)` is undocumented and officially discouraged across OS builds; PDH `Processor Information` also handles processor groups (>64 logical CPUs) and hybrid CPUs cleanly, while `GetSystemTimes` provides a zero-PDH cross-check.
- **Physical RAM, Available Memory, Commit:** `GlobalMemoryStatusEx` (`kernel32.dll`) + `GetPerformanceInfo` (`psapi.dll`) for commit total/limit/peak, paged/nonpaged kernel pools, handle/process/thread counts, and physical memory breakdown.
- **Paging Activity:** `PdhAddEnglishCounterW("\\Memory\\Pages/sec")` and `\\Memory\\Page Reads/sec` to distinguish harmless high RAM cache usage from actual hard-fault paging thrash.
- **GPU Utilization & Memory (Integrated & Discrete):**
  - `\\GPU Engine(*)\\Utilization Percentage` (read via `PdhGetFormattedCounterArrayW`, aggregated per `engtype_*` — 3D, Copy, VideoDecode, Compute — and per `pid_*` for process attribution).
  - `\\GPU Adapter Memory(*)\\Dedicated Usage`, `\\GPU Adapter Memory(*)\\Shared Usage` (or `\\GPU Local Adapter Memory` / `\\GPU Non Local Adapter Memory`) and `\\GPU Process Memory(*)\\Dedicated Usage` / `Shared Usage`.
  - Crucial for Intel UHD integrated graphics: dedicated VRAM may be small/0 while **shared GPU memory** reflects real usage from system RAM. Missing/unsupported counters stay `null` ("Unavailable") and are never replaced with `0`.
- **Disk Activity, Throughput & Latency:**
  - `\\PhysicalDisk(*)\\% Disk Time` (clamped cleanly to 0–100% for display, retaining raw if >100% queue depth? Better: display `% Disk Time` clamped to 100% plus `Current Disk Queue Length` and clearly label `% Disk Active Time` from `100 - % Idle Time` so NVMe queued bursts don't show confusing 250% values).
  - `\\PhysicalDisk(*)\\Disk Read Bytes/sec`, `Disk Write Bytes/sec`.
  - `\\PhysicalDisk(*)\\Avg. Disk sec/Transfer`, `Avg. Disk sec/Read`, `Avg. Disk sec/Write` (converted to ms).
  - Note: Process I/O bytes (`GetProcessIoCounters`) track *logical/cached* I/O as well as disk I/O — LagLens explicitly distinguishes **process I/O** from **confirmed physical disk I/O** and downgrades confidence accordingly.
- **Network Throughput:**
  - `GetIfTable2` (`iphlpapi.dll`) or `NetworkInterface.GetAllNetworkInterfaces()` filtered to active non-loopback/non-tunnel physical/Wi-Fi adapters, tracking delta `BytesSent`/`BytesReceived` using monotonic `Stopwatch.GetTimestamp()`. Avoids fragile PDH network adapter name escaping.
- **Processes (Snapshot & Attribution):**
  - Toolhelp32 (`CreateToolhelp32Snapshot`) or `GetProcesses` — wait: using native `CreateToolhelp32Snapshot` + `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `GetProcessTimes` + `GetProcessMemoryInfo` + `GetProcessIoCounters` avoids heavyweight managed `System.Diagnostics.Process` object allocations and handles protected/system processes gracefully (`AccessDenied` recorded as partial/protected rather than crashing).
  - **Normalization:** Per-process CPU% = `100 * (deltaKernel + deltaUser) / (elapsedTicks * logicalProcessorCount)` clamped to `[0, 100]`, matching Task Manager Details view (raw CPU time, not turbo-scaled).
  - **Hybrid/VM note:** Verified on target hardware (see Section 5) where `Environment.ProcessorCount` is 6.
- **Optional Thermal & Power Sensors:**
  - Power/battery state: `GetSystemPowerStatus` (`kernel32.dll`, zero WMI overhead!).
  - CPU thermal zones: Optional low-frequency fallback query (e.g., `MSAcpi_ThermalZoneTemperature` once every 5–10s only if accessible without admin; otherwise marked `Unavailable — sensor requires admin or vendor driver`). Never run continuous WMI queries in background mode.

### 4.2 Intel PresentMon Integration Strategy
- **Mechanism:** Optional subprocess integration with `PresentMon.exe` (Intel PresentMon Console 2.6.1.0, MIT licensed) invoked with `--output_stdout --v1_metrics --stop_existing_session` (or auto-detecting v2 headers `FrameTime` vs `MsBetweenPresents` so both v1/v2 schemas parse seamlessly!). Note: exact CLI flags will be probed against the installed binary version at runtime/integration time.
- **No Code Injection:** PresentMon uses ETW exclusively — safe for anti-cheat games.
- **Privilege Handling:** Standard users on Windows need either membership in `Performance Log Users` (via `net localgroup "Performance Log Users" "%USERNAME%" /add` run once as admin, then sign out/in) or running LagLens Gaming capture elevated. LagLens detects `AccessDenied`/exit errors explicitly, displays the exact limitation + one-click instructions (never silently pretending FPS is captured, never estimating FPS from GPU/CPU load).
- **Discovery Order:** User-configured path → bundled/app-local `tools\PresentMon.exe` → `PATH` → `Program Files\Intel\PresentMon*`.

### 4.3 UI Stack, Charting, PDF & Licensing Audit

| Component | Choice | License | Rationale |
| :--- | :--- | :--- | :--- |
| Runtime / UI | **.NET 10 LTS** + **WPF** with Windows 11 styling & custom dark/light design tokens | MIT (Microsoft) | Official .NET 10 LTS (released Nov 2025) expands WPF Fluent theme coverage (`TextBox`, `DatePicker`, `GridSplitter`, `GridView`, etc.) with bug fixes; zero Chromium/Electron overhead. |
| MVVM | `CommunityToolkit.Mvvm` | MIT | Source-generated `[ObservableProperty]` / `[RelayCommand]`, minimal allocations, zero reflection bloat. |
| Storage | `Microsoft.Data.Sqlite` | MIT | Lightweight local SQLite database for saved incidents, aggregated daily/weekly stats, gaming sessions, bookmarks. Batched writes; rolling buffer remains purely in RAM. |
| Charting | **Custom WPF `DrawingContext` + `StreamGeometry` controls** | Original (MIT) | For 30–1,200 points per lane, zero-allocation retained-mode rendering with frozen `Pen`/`Brush` adds **0 MB** external binary bloat, crisp vector DPI scaling, native gap rendering for missed samples, synchronized timeline scrubbing, zoom selection, and **zero GPU work when hidden**. (Outperforms OxyPlot on allocations and avoids SkiaSharp/ScottPlot ~15–20 MB native DLL footprint for this small-N use case.) |
| PDF Export | **Pure C# Vector PDF 1.4 Writer** | Original (MIT) | **PDFsharp ≥ 6.5.0 transitioned to dual AGPL/Commercial** (last MIT was 6.2.4), and **QuestPDF** uses a source-available license (free under \$1M revenue, paid above) plus heavy Skia/HarfBuzz native libs. A dedicated vector PDF writer produces crisp tables, KPI cards, and line charts offline with **zero license encumbrance and zero DLL bloat**. |
| System Tray | `System.Windows.Forms.NotifyIcon` (via `<UseWindowsForms>true</UseWindowsForms>`) | MIT (Microsoft) | Built into Windows Desktop runtime; reliable Win32 tray icon + context menu; zero third-party dependency. |
| Share Card PNG | WPF `RenderTargetBitmap` | Built-in | Renders high-resolution 1200×630 PNG directly from an off-screen visual with automatic privacy redaction. |
| Testing | `xUnit` | Apache-2.0 | Standard .NET test framework. |
| Installer | **Inno Setup 6** (6.7.3) | Inno Setup License (free, commercial & OSS permitted) | Compact single-file Windows installer, clean per-user install (no admin needed by default!), Start Menu shortcut, optional startup registry opt-in, clean uninstall. |

---

## 5. Development Environment & Target Hardware Findings

Inspected on `2026-12-22`:

| Property | Observed Value | Implication for LagLens |
| :--- | :--- | :--- |
| OS | Microsoft Windows 11 Home Single Language, `10.0.26300` (Build 26300) | Windows 11 Home lacks `compmgmt.msc` Local Users and Groups UI — instructions for *Performance Log Users* must show the `net localgroup` CLI fallback clearly. |
| CPU | 13th Gen Intel Core i7-13620H (`NumberOfCores: 3`, `NumberOfEnabledCore: 10`, `NumberOfLogicalProcessors: 6`, `MaxClockSpeed: 2400`) | Hybrid/VM-exposed logical count (`Environment.ProcessorCount == 6`). Process CPU normalization MUST query `Environment.ProcessorCount` dynamically and never hardcode core counts. |
| RAM | 16 GB (`16,857,817,088` bytes) | Target laptop matches spec; keep LagLens working set well under 80 MB (<0.5% RAM). |
| GPU | Intel(R) UHD Graphics (`Driver 32.0.101.7076`, `1920×1080 @ 60Hz`, `AppliedDPI: 120` = 125% scaling → `1536×864` logical) | Integrated GPU uses shared system memory heavily; test DPI scaling at 125% so overlay and charts stay razor-sharp. |
| Disks | `WD PC SN5000S` 512 GB NVMe SSD (`C:` 185.5 GB free, `D:` 1 GB) + `Seagate Expansion` 2 TB USB HDD (`E:` 805.2 GB free) | Multiple physical disks (NVMe + external USB HDD) — great for validating per-disk tracking! |
| Power | Battery present (50%, `BatteryStatus: 2` AC plugged in) | Supports AC vs battery detection and Battery Saver adaptive sampling. |
| Thermal WMI | `MSAcpi_ThermalZoneTemperature` returned empty / inaccessible unelevated | Confirms thermal telemetry must gracefully report `Unavailable` when restricted. |
| User Privileges | Standard unelevated token (Administrators deny-only; not in `Performance Log Users`) | Confirms LagLens must run fully unelevated for all core monitoring and handle PresentMon ETW restrictions gracefully. |
| .NET SDKs | **8.0.428** installed; **.NET 10.0.1 Runtime** installed (**no .NET 10 SDK yet**) | `Microsoft.DotNet.SDK.10` (`10.0.405`) is available via `winget`. |
| Build / Packaging Tools | `git`, `gh`, `winget` present; `iscc` (Inno Setup), `wix`, `presentmon` not installed | `JRSoftware.InnoSetup` (`6.7.3`) and `Intel.PresentMon.Console` (`2.6.1.0`) are available via `winget`. |

---

## 6. Risk Register & Mitigations

| Risk | Likelihood | Impact | Mitigation |
| :--- | :--- | :--- | :--- |
| PDH counter initialization slow/fails on some systems or localized OS | Medium | High | Use `PdhAddEnglishCounterW` on background thread; initialize lazily; fall back to `GetSystemTimes` + `GlobalMemoryStatusEx` + `GetPerformanceInfo` so core CPU/RAM never depend solely on PDH. |
| Sampling stalls during genuine system freeze | High | Medium | Stamp every sample with monotonic `Stopwatch.GetTimestamp()` + UTC wall clock; explicitly detect intervals > `1.75 × interval` and emit gap markers rather than fabricating interpolated values. |
| Process enumeration overhead spikes LagLens CPU > 1% | Medium | High | Use native Toolhelp32 + lightweight `OpenProcess` handles cached or polled with pre-allocated buffers; skip command-line/WMI queries; only inspect full metadata (icon/product name) lazily for top processes and cache by `(PID, CreationTime)`. |
| PresentMon blocked without admin / *Performance Log Users* | High (unelevated) | Medium | Detect failure cleanly, explain the exact reason + one-click copy command / optional elevated helper launch, keep normal system monitoring running. Never estimate FPS. |
| Global hotkey conflicts (`Ctrl+Shift+Space` taken by IME/input switcher/PowerToys) | Medium | Low | Check `RegisterHotKey` return & `GetLastError()`; notify user non-intrusively; offer custom hotkey picker and always keep tray "Replay Last 60 Seconds" working. |
| PDF/PNG export or WPF Fluent experimental quirks on Windows 10/11 | Low | Medium | Keep custom LagLens design token ResourceDictionary (`Dark.xaml` / `Light.xaml`) as primary source of truth so appearance is deterministic across Windows 10 and 11, avoiding brittle experimental `ThemeMode` internals. |

---

## 7. Primary Sources Consulted

- Microsoft Learn — `.NET 10 WPF` / `Fluent theme` (`https://learn.microsoft.com/en-us/dotnet/desktop/wpf/`)
- Microsoft Learn — `PdhAddEnglishCounterW`, `GetSystemTimes`, `GlobalMemoryStatusEx`, `GetPerformanceInfo`, `NtQuerySystemInformation`
- Intel PresentMon GitHub Repository (v2.x architecture, SDK, console `--output_stdout`/`--v1_metrics`/`--v2_metrics`, MIT License, `Performance Log Users` ETW permissions)
- Community discussions on Reddit (`r/sysadmin`, `r/Windows11`, `r/pcmasterrace`, `r/allbenchmarks`) regarding Task Manager launch spikes & UI freezes, LatencyMon/WPR workflows, HWiNFO polling DPC latency & dGPU wakefulness, Afterburner/RTSS conflicts, and PerfMon Data Collector Set quirks
- PDFsharp / QuestPDF official licensing documentation (AGPL transition after v6.2.4; QuestPDF Community \$1M revenue threshold)
- ScottPlot 5 vs OxyPlot vs WPF `DrawingVisual` architectural comparisons
