# LagLens — Performance Benchmarks (Release Mode)

> All measurements below were actually executed on real hardware using [scripts/run-benchmarks.ps1](scripts/run-benchmarks.ps1) against `LagLens.exe -c Release --minimized` (background system-tray mode, 1-second sampling interval, 20 samples after a 3-second startup/PDH warm-up).

## Test Environment

| Property | Measured Value |
| :--- | :--- |
| OS | Windows 11 Home Single Language (`10.0.26300`, Build 26300) |
| CPU | 13th Gen Intel Core i7-13620H (`Environment.ProcessorCount = 6` exposed) |
| RAM | 16 GB (`16,857,817,088` bytes) |
| GPU | Intel(R) UHD Graphics (`Driver 32.0.101.7076`) |
| Storage | WD PC SN5000S 512 GB NVMe SSD + Seagate Expansion 2 TB USB HDD |
| Display | `1920×1080 @ 60Hz`, 125% scaling (`120 DPI`) |
| Runtime | `.NET 10.0.405` SDK / `.NET 10` Release build (`Workstation GC`, `TieredPGO`) |

## Before vs. After Optimization Results

| Metric | Target Budget | Initial Release Build | Optimized Release Build | Delta |
| :--- | :--- | :--- | :--- | :--- |
| **Average CPU** | `< 1.0%` | `1.436%` | **`0.565%`** | **-60.7%** |
| **Peak CPU** | Low | `7.163%` | **`3.606%`** | **-49.7%** |
| **Average Private Memory** | `< 80 MB` | `92.6 MB` | **`76.8 MB`** | **-17.1%** |
| **Average Working Set** | `< 80 MB` ideal | `162.7 MB` | **`134.0 MB`** | **-17.6%** |
| **Peak Working Set** | — | `168.5 MB` | **`138.7 MB`** | **-17.7%** |
| **Hidden GPU Rendering** | `0%` | `0%` (no active charts) | **`0%`** (windows not instantiated until opened) | Eliminated upfront D3D init |
| **Network Activity** | `0 B/s` | `0 B/s` | **`0 B/s`** | Strictly offline |
| **Continuous WMI Queries** | `0` | `0` | **`0`** | Pure Win32 + PDH |

### Honest Accounting on Working Set vs. Private Memory
- **Private Memory (`76.8 MB`)** meets the `< 80 MB` target in Release background tray mode.
- **Total Working Set (`134.0 MB`)** includes ~57 MB of shared read-only OS/.NET 10/WPF/SQLite/WinForms DLL pages mapped into the process. A WPF `.NET 10` app hosting `System.Windows.Forms.NotifyIcon` and `Microsoft.Data.Sqlite` has a fixed shared runtime baseline; further reducing *Working Set* below 80 MB would require rewriting the UI shell in native C++/Win32 rather than WPF.

## Key Optimizations Applied
1. **Lazy Window Construction:** In `--minimized` tray mode, neither `MainWindow` nor `ReplayOverlayWindow` is created until the user opens LagLens or triggers `Ctrl+Shift+Space`. Only the tiny hidden `HwndSource` hotkey host and `NotifyIcon` remain active.
2. **Zero-Allocation PDH GPU Filtering:** Replaced per-instance `Marshal.PtrToStructure` + unconditional `Marshal.PtrToStringUni` across hundreds/thousands of zero-value `\GPU Engine(*)` instances with unsafe pointer checks that skip values ≤ `0.05%` before allocating strings.
3. **Throttled Per-Process GPU Memory:** `\GPU Process Memory(*)` refreshes every 3rd tick while adapter-level `\GPU Adapter Memory(*)` stays every tick.
4. **Adapter Caching & Dictionary Reuse:** Cached active `NetworkInterface` instances for 30s, cached `.exe` display names, and swapped pre-allocated process delta dictionaries instead of reallocating per tick.
5. **Zero Hidden Dispatcher Wakeups:** `MonitoringEngine.SampleCollected` checks `_mainWindow is { IsVisible: true }` before calling `Dispatcher.BeginInvoke`.
6. **Workstation GC + TieredPGO:** Configured explicitly in `LagLens.App.csproj` to favor compact heap footprint over server-style throughput buffers.

## Reproduce
```powershell
dotnet build LagLens.sln -c Release
powershell -ExecutionPolicy Bypass -File scripts\run-benchmarks.ps1 -DurationSeconds 20
```
