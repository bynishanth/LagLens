# LagLens

> **Rewind your PC's performance.**

A lightweight, offline, zero-driver Windows desktop utility that keeps a rolling circular history of your PC's performance so you can **press `Ctrl+Shift+Space` after a freeze or stutter** and immediately see what happened — **even after the offending process has already closed.**

![LagLens Overview](docs/screenshots/01-overview.png)

---

## Why LagLens?

When your PC freezes, stutters, or hits 100% disk usage, opening Task Manager is usually too late — the spike is already gone. LagLens works like an **instant replay DVR for Windows performance**:

- **Zero kernel drivers** — pure documented Win32 APIs (`GetSystemTimes`, `GlobalMemoryStatusEx`, `GetPerformanceInfo`, `GetSystemPowerStatus`), language-neutral PDH (`PdhAddEnglishCounterW`), and Toolhelp32.
- **100% offline & private** — no accounts, no cloud AI, no API keys, no telemetry, no ads, no automatic process killing.
- **No fabricated metrics** — unavailable sensors display `—` / `N/A`, missed intervals during freezes or sleep render as explicit gaps, and FPS is never estimated from CPU/GPU load.
- **Tiny footprint (Release, tray mode):** **`0.565%` average CPU**, **`76.8 MB` private memory** (`134.0 MB` working set including shared .NET 10/WPF runtime pages), **0 B/s network**, **0 continuous WMI queries**. See [BENCHMARKS.md](BENCHMARKS.md).

---

## Screenshots

### Floating Instant Replay Overlay (`Ctrl+Shift+Space`)
Opens immediately over your cursor's monitor, highlights the anomaly peak, explains it in plain English, and preserves processes that already exited (`Closed`). Press `ESC` to dismiss.

![LagLens Floating Overlay](docs/screenshots/05-overlay.png)

### Interactive Timeline Replay & Time Machine
Drag the playhead to scrub, `Shift + Drag` to zoom, step frame-by-frame with `Left`/`Right` arrow keys, add Performance Bookmarks, and inspect exact historical process snapshots keyed by `(PID, CreationTime)`.

![LagLens Instant Replay](docs/screenshots/02-instant-replay.png)

### Local Weekly Reports & Evidence-Backed Recommendations
Daily breakdowns, recurring Lag Fingerprints, transparent Background App Impact scoring, and pure-C# Vector PDF 1.4 export.

![LagLens Weekly Reports](docs/screenshots/04-reports.png)

*(Also included: [Gaming Mode](docs/screenshots/03-gaming.png) and [Settings](docs/screenshots/06-settings.png) screenshots in [`docs/screenshots/`](docs/screenshots/).)*

---

## Key Features

- **Instant Performance Replay:** Rolling in-memory ring buffer (`30s / 60s / 2m / 5m`), `1s` default sampling (optional `500 ms` high-res mode), monotonic timestamps, explicit sleep/freeze gap markers.
- **Global Hotkey (`Ctrl+Shift+Space`):** `RegisterHotKey` with `MOD_NOREPEAT`, customizable shortcut, conflict handling, hidden tray message host, and system tray fallback.
- **Explainable Offline Lag Detection:** Rolling median baselines, sensitivity levels (`Low / Balanced / High`), duration checks, cooldown merging, confidence grading (`High / Medium / Low`), and plain-English narratives distinguishing high utilization (e.g., RAM cache, fast NVMe sequential reads) from true lag (paging thrash, high disk latency).
- **Gaming Mode (Intel PresentMon ETW):** Non-injecting v1/v2 CSV frame-time capture computing Average FPS, 1% low, 0.1% low (when sufficient frames exist), micro/major stutter detection correlated against CPU/GPU/disk/background apps, silent notification mode, and honest privilege guidance.
- **Before & After Comparison:** Save snapshots (driver updates, browser closed, AC vs battery) with comparability warnings and percentage delta indicators.
- **Premium Differentiators:**
  - **Lag Fingerprints** — cluster recurring bottlenecks
  - **Performance Time Machine** — reopen any saved incident in the timeline
  - **Background App Impact** — transparent formula (`CPU 40 + RAM 25 + I/O 15 + Incidents 20`)
  - **Memory Leak Watch** — flags sustained monotonic private-bytes growth (`≥30 min`, `R² ≥ 0.80`)
  - **Smart Recommendations** — strictly evidence-backed, no generic tweaks
  - **Performance Bookmarks** — tag launches, driver updates, charger changes
  - **Performance Share Cards** — 1200×630 PNG export with automatic privacy redaction
  - **LagLens Self-Monitoring** — live readout of LagLens's own CPU, RAM, and tick latency
- **Exports:** CSV (formula-injection protected), JSON, and pure-C# Vector PDF 1.4 reports.

---

## Installation & Requirements

Download the latest **`v1.0.0`** build from [**GitHub Releases**](https://github.com/bynishanth/LagLens/releases/latest):
- **`LagLens-Setup-1.0.0-win-x64.exe`** — per-user Windows installer (no admin required)
- **`LagLens-1.0.0-win-x64-portable.zip`** — portable self-contained build

- **OS:** Windows 11 x64 (compatible with Windows 10 1809+ x64)
- **No runtime install needed** for the self-contained release EXE / portable ZIP / Inno Setup installer.
- **No administrator privileges required** for core monitoring, replay, hotkey, history, or reports.
- **Optional Gaming Frame-Time Capture:** Install [Intel PresentMon Console](https://github.com/GameTechDev/PresentMon) (`winget install Intel.PresentMon.Console`). Standard users can enable ETW capture once from an Administrator terminal:
  ```powershell
  net localgroup "Performance Log Users" "%USERNAME%" /add
  ```
  Then sign out and sign back in.

---

## Reproducible Build & Release

Prerequisites: **.NET 10 SDK** (`10.0.100+`) and optionally **Inno Setup 6**.

```powershell
# Restore, build, and run automated tests
dotnet restore LagLens.sln
dotnet build LagLens.sln -c Release
dotnet test LagLens.sln -c Release

# Produce self-contained win-x64 EXE, portable ZIP, and Inno Setup installer
powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1

# Measure actual background overhead in Release mode
powershell -ExecutionPolicy Bypass -File scripts\run-benchmarks.ps1 -DurationSeconds 20
```

Outputs are written to `releases/`:
- `LagLens-1.0.0-win-x64-portable.zip`
- `LagLens-Setup-1.0.0-win-x64.exe`

---

## Documentation

- [RESEARCH.md](RESEARCH.md) — Competitive analysis (10 tools), community pain points, native APIs & licensing audit
- [ARCHITECTURE.md](ARCHITECTURE.md) — Mermaid diagrams, project structure, SQLite schema & diagnostic engine design
- [BENCHMARKS.md](BENCHMARKS.md) — Real measured Release-mode before/after overhead results
- [TESTING.md](TESTING.md) — Automated test results, live hardware checks & honest limitations
- [PRIVACY.md](PRIVACY.md) — Offline guarantees, local storage & redaction rules
- [CONTRIBUTING.md](CONTRIBUTING.md) — Contribution guidelines & local setup
- [CHANGELOG.md](CHANGELOG.md) — Release history
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — Dependency & license table

---

## License

Licensed under the [MIT License](LICENSE).
