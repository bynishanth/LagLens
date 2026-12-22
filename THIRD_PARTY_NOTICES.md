# Third-Party Notices

LagLens is licensed under the MIT License (see [LICENSE](LICENSE)). The following third-party open-source components and optional external tools are used:

| Component | Version | License | Purpose |
| :--- | :--- | :--- | :--- |
| [.NET 10 Runtime & WPF](https://github.com/dotnet/runtime) | 10.0.x | MIT | Desktop runtime, UI framework, Windows Forms `NotifyIcon` |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | 8.4.0 | MIT | Source-generated MVVM observables and commands |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) | 10.0.1 | MIT | Local SQLite database access |
| [SQLitePCLRaw.bundle_e_sqlite3](https://github.com/ericsink/SQLitePCL.raw) | 3.0.3 (patched for GHSA-2m69-gcr7-jv3q) | Apache-2.0 / Public Domain (SQLite) | Native SQLite engine binaries |
| [Microsoft.Win32.SystemEvents](https://github.com/dotnet/runtime) | 10.0.1 | MIT | Suspend/resume power-mode event notifications |
| [xUnit](https://github.com/xunit/xunit) | 2.9.3 | Apache-2.0 | Automated unit and integration tests (dev/test only) |
| [Microsoft.NET.Test.Sdk](https://github.com/microsoft/vstest) | 17.12.0 | MIT | Test runner integration (dev/test only) |

## Optional External Tool (Not Bundled)
- **[Intel PresentMon Console](https://github.com/GameTechDev/PresentMon)** (MIT License, Copyright Intel Corporation) — Optionally invoked as an external process for non-injecting ETW frame-time capture in Gaming Mode. Install independently (e.g., via `winget install Intel.PresentMon.Console`) or specify a custom path in Settings.

## Original Components (Zero External License Risk)
- **LagLens Vector Timeline & Sparkline Controls** — Built directly on WPF `DrawingContext` / `StreamGeometry`.
- **LagLens Vector PDF 1.4 Writer** — Pure C# zero-dependency PDF generator (deliberately avoids AGPL or revenue-gated PDF SDKs).
- **LagLens Application Icon & Logo** — Original vector/raster artwork created for LagLens.

## Packaging Tool (Build-Time Only)
- **[Inno Setup 6](https://jrsoftware.org/isinfo.php)** (6.7.3) — Compiler output reports "Non-commercial use only"; review jrsoftware.org licensing before commercial distribution.
