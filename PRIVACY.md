# LagLens Privacy Policy & Offline Guarantee

LagLens is designed from the ground up to operate **completely offline** with zero data collection.

## What LagLens Does NOT Do
- **No accounts or sign-in** required.
- **No cloud uploads, telemetry, analytics, or crash-reporting phones home.**
- **No internet connections** opened during normal operation.
- **No advertising or affiliate links.**
- **No screenshots, keylogging, clipboard reading, or browsing history collection.**
- **No kernel drivers, code injection into games, or modification of Windows security settings.**
- **No automatic termination of user processes** or automatic registry tweaks.

## What LagLens Stores Locally
By default, rolling performance history (CPU, RAM, disk, GPU, network, and active process metrics) is kept **strictly in memory** inside a fixed-size circular buffer and overwritten continuously.

Only the following items are saved locally under `%LOCALAPPDATA%\LagLens\`:
- `settings.json` — your preferences (theme, hotkey, history window, sensitivity, excluded apps, retention days).
- `laglens.db` — local SQLite database containing:
  - Detected or user-saved performance incidents (with compressed replay windows for Time Machine).
  - Lightweight daily aggregate statistics (total monitored seconds, incident count, average/peak utilization).
  - Manual performance bookmarks you create.
  - Gaming session summaries you explicitly capture via Intel PresentMon.
  - Before/After comparison snapshots you explicitly save.
- `error.log` — created only if an unhandled exception occurs locally.

## Privacy Controls & Redaction
- **Excluded Applications:** Hide specific apps from incident attribution and Background App Impact scoring via Settings.
- **Share Card Redaction (enabled by default):** Automatically redacts your Windows username, machine name, `C:\Users\<name>` paths, and top process names on exported PNG share cards.
- **Export Redaction (enabled by default):** Automatically redacts usernames, machine names, and user-profile file paths in CSV, JSON, and PDF exports.
- **Configurable Retention:** Automatically prunes non-saved incidents, daily stats, and gaming sessions older than 7, 30, 90, or 365 days.
- **One-Click Wipe:** `Settings → Clear All Local History` deletes all rows from `laglens.db` and runs `VACUUM`.

## Permissions
LagLens declares `requestedExecutionLevel="asInvoker"` in its manifest and requires **no administrator privileges** for core monitoring, instant replay, hotkey capture, incident storage, or reports.

Optional Intel PresentMon ETW frame-time capture in Gaming Mode requires either launching with elevation or one-time membership in the Windows `Performance Log Users` group (explained in-app).
