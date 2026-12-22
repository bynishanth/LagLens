# Contributing to LagLens

Thank you for your interest in improving LagLens!

## Principles
1. **Accuracy over guesswork:** Never substitute `0` for unavailable metrics, never fabricate FPS from CPU/GPU load, and never claim certainty when only temporal correlation exists.
2. **Offline & driverless:** Do not introduce telemetry endpoints, cloud APIs, ads, kernel drivers, or code injection into games.
3. **Lightweight first:** Keep background CPU below 1% and working set below 80 MB. Avoid continuous WMI queries and UI invalidation while hidden.
4. **Honest verification:** Run automated tests and measure overhead in Release mode for changes affecting collectors or rendering.

## Local Setup
- Windows 10 (1809+) or Windows 11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/) (10.0.100+)
- Optional: [Inno Setup 6](https://jrsoftware.org/isinfo.php) (installer builds)
- Optional: [Intel PresentMon Console](https://github.com/GameTechDev/PresentMon) (gaming frame-time capture)

```powershell
dotnet restore LagLens.sln
dotnet build LagLens.sln -c Release
dotnet test LagLens.sln -c Release
```

## Project Layout
- `src/LagLens.Core` — Pure `.NET 10` logic (ring buffer, diagnostics, explanations, analytics, PresentMon CSV parser, exporters). Keep this library free of UI/Win32 references so unit tests remain fast and clean.
- `src/LagLens.Windows` — Win32/PDH collectors, SQLite repository, settings, PresentMon runner, global hotkey, power events.
- `src/LagLens.App` — WPF UI, custom vector controls, ViewModels, system tray, Share Card renderer.
- `tests/LagLens.Tests` — `xUnit` unit and safe bounded integration tests.

## Pull Request Checklist
- Clear title and concise description of the user-facing change or bug fix.
- Unit tests added in `tests/LagLens.Tests` for new logic or bug regressions.
- No hardcoded secrets, usernames, or machine-specific paths.
- `dotnet build LagLens.sln -c Release` and `dotnet test LagLens.sln -c Release` pass cleanly.
- If adding a dependency, update `THIRD_PARTY_NOTICES.md` and confirm license compatibility with MIT.
