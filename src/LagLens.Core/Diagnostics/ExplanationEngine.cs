using LagLens.Core.Models;

namespace LagLens.Core.Diagnostics;

/// <summary>
/// Local, rule-based plain-English explanation engine.
/// Generates clear, honest narratives from real telemetry without cloud AI or API keys.
/// Explicitly avoids claiming causation when only correlation exists.
/// </summary>
public sealed class ExplanationEngine
{
    public IncidentRecord Enrich(IncidentRecord incident)
    {
        var topProc = incident.ActiveProcesses.FirstOrDefault();
        string topName = topProc?.Name ?? "an unidentified or protected process";
        string exitedNote = topProc?.ExitedBeforeReplay == true ? " (since closed)" : string.Empty;

        string durationText = incident.DurationSeconds < 1.5
            ? "about 1 second"
            : $"{incident.DurationSeconds:F1} seconds";

        (string title, string cause, string whatHappened, string action) = incident.Type switch
        {
            IncidentType.DiskSaturation => BuildDiskExplanation(incident, topProc, topName, exitedNote, durationText),
            IncidentType.HighDiskLatency => (
                "High Disk Latency Spike",
                "Storage response delay.",
                $"Your drive's average response time climbed to {FormatVal(incident.PeakDiskLatencyMs, "F1", " ms")} for {durationText}. Even moderate background reads or writes can feel like brief freezes when storage latency jumps.",
                "Check if cloud sync, Windows Update, antivirus scanning, or an external USB drive is waiting on disk requests. If delays repeat on your NVMe drive, check free disk space and drive health."
            ),
            IncidentType.CpuSaturation => (
                "CPU Saturation Detected",
                topProc?.PeakCpuPercent is >= 35
                    ? $"Heavy CPU load led by {topName}{exitedNote}."
                    : "Sustained multi-process CPU demand.",
                $"Total processor usage peaked at {FormatVal(incident.PeakCpuPercent, "F0", "%")} for {durationText}. " +
                (topProc is not null
                    ? $"{topName}{exitedNote} reached approximately {FormatVal(topProc.PeakCpuPercent, "F1", "%")} CPU during this window."
                    : "No single process accounted for the majority of processor time."),
                topProc?.PeakCpuPercent is >= 35
                    ? $"Verify whether {topName} was running an expected task (compile, export, update). If it ran unexpectedly in the background, inspect its startup items or settings."
                    : "Inspect the process list at the peak timestamp to see which concurrent apps competed for CPU time."
            ),
            IncidentType.SingleCoreBottleneck => (
                "Single-Core Bottleneck",
                topProc is not null
                    ? $"A single-threaded workload (likely {topName}{exitedNote}) saturated one CPU core."
                    : "Single-threaded CPU limitation.",
                $"One logical core peaked at {FormatVal(incident.PeakMaxCorePercent, "F0", "%")} while overall CPU stayed at {FormatVal(incident.PeakCpuPercent, "F0", "%")} for {durationText}. Apps or games waiting on one main thread can stutter even with spare CPU cores.",
                "Close competing background tasks and check power mode (Plugged in / Balanced vs Best performance) so boost clocks remain responsive."
            ),
            IncidentType.ExcessivePaging => (
                "Memory Pressure with Active Paging",
                topProc is not null
                    ? $"High memory use (notably {topName}{exitedNote}) forced Windows to page to disk."
                    : "Low available RAM triggered heavy disk paging.",
                $"Memory usage reached {FormatVal(incident.PeakRamPercent, "F0", "%")} while Windows averaged up to {FormatVal(incident.PeakPagesPerSec, "F0", " pages/s")} of paging activity over {durationText}. Reading memory pages back from storage makes switching apps noticeably sluggish.",
                topProc?.PeakMemoryBytes is long m && m > 1_000_000_000
                    ? $"Close unused tabs or windows in {topName} (~{m / 1_073_741_824.0:F1} GB observed) if this recurs regularly."
                    : "Close unused memory-heavy apps or browser tabs to leave at least 20% physical RAM headroom."
            ),
            IncidentType.MemoryPressure => (
                "Elevated Memory Usage",
                "High physical RAM or commit allocation.",
                $"Memory climbed to {FormatVal(incident.PeakRamPercent, "F0", "%")} for {durationText}" +
                (incident.PeakPagesPerSec.HasValue && incident.PeakPagesPerSec.Value < 100
                    ? " with minimal paging activity — Windows may simply be keeping data cached."
                    : "."),
                "High RAM usage alone does not always cause lag. Take action only if you notice app reloads, paging spikes, or steady growth over time (check Memory Leak Watch)."
            ),
            IncidentType.GpuSaturation => (
                "GPU Utilization Spike",
                topProc is not null
                    ? $"Heavy graphics load associated with {topName}{exitedNote}."
                    : "High graphics engine utilization.",
                $"GPU usage reached {FormatVal(incident.PeakGpuPercent, "F0", "%")} for {durationText}. On integrated graphics (such as Intel UHD), sustained GPU saturation can briefly affect desktop animations and video playback.",
                "Lower hardware-accelerated effects, video resolution, or game graphics settings if desktop responsiveness suffers during GPU peaks."
            ),
            IncidentType.GpuMemoryPressure => (
                "GPU Memory Pressure",
                "Dedicated or shared graphics memory approached capacity.",
                $"Graphics memory usage approached its limit for {durationText}. When GPU memory fills up, frames or textures must move across system RAM, causing sudden stutters.",
                "Close extra GPU-accelerated browser tabs or reduce texture quality in active 3D applications."
            ),
            IncidentType.SuddenProcessSpike => (
                "Sudden CPU Spike",
                topProc is not null
                    ? $"Sharp burst of activity alongside {topName}{exitedNote}."
                    : "Brief burst of background processor activity.",
                $"CPU usage jumped abruptly to {FormatVal(incident.PeakCpuPercent, "F0", "%")} over {durationText}. Short bursts are common when apps launch, index files, or apply updates.",
                "If this repeats frequently during normal work, check Lag Fingerprints to see whether the same application is triggering repeated bursts."
            ),
            IncidentType.AppUnresponsiveness => (
                "Application Not Responding",
                $"{topName} stopped pumping UI messages.",
                $"{topName}{exitedNote} was flagged as not responding during this {durationText} interval (CPU {FormatVal(incident.PeakCpuPercent, "F0", "%")}, Disk {FormatVal(incident.PeakDiskActivePercent, "F0", "%")}).",
                "Check whether the app was waiting on disk I/O, network timeouts, or a plugin. Repeated hangs may warrant updating or resetting the application."
            ),
            IncidentType.GamingFrameSpike => (
                "Gaming Frame-Time Spike",
                (incident.PeakDiskActivePercent ?? 0) >= 85
                    ? "Frame stutter coincided with heavy disk activity."
                    : (incident.PeakCpuPercent ?? 0) >= 88
                        ? "Frame stutter coincided with high CPU usage."
                        : "Sudden frame-time jump detected by PresentMon.",
                $"Frame time jumped to {FormatVal(incident.PeakFrameTimeMs, "F1", " ms")} during this interval" +
                (incident.PeakDiskActivePercent.HasValue ? $" (Disk {incident.PeakDiskActivePercent:F0}%, CPU {FormatVal(incident.PeakCpuPercent, "F0", "%")})." : "."),
                "Open the Gaming tab to inspect the correlated stutter timeline and check background apps active at that exact second."
            ),
            IncidentType.PossibleThermalThrottling => (
                "High Temperature Warning",
                "Elevated CPU thermal sensor reading.",
                $"A readable CPU temperature sensor peaked near {incident.PeakCpuPercent:F0}% CPU load for {durationText}. Elevated temperatures can cause laptops to lower clock speeds temporarily.",
                "Ensure laptop vents are unobstructed, clean dust buildup if persistent, and check whether sustained charging + heavy load triggered fan ramp-up."
            ),
            IncidentType.SamplingFreeze => (
                "Possible System Freeze or Sleep Gap",
                "Monitoring timer was delayed or PC entered sleep.",
                $"LagLens detected a gap of {durationText} between samples. This happens either during system sleep/resume or when Windows briefly stopped scheduling threads during a severe hang. No fake values were filled in.",
                "Compare timestamps with whether you closed the lid or stepped away. If you were actively using the PC, inspect samples immediately before and after the gap."
            ),
            IncidentType.MultiResourceContention => (
                "Multi-Resource Performance Spike",
                "Multiple subsystems spiked simultaneously.",
                $"More than one resource spiked over {durationText}: {string.Join(", ", incident.AffectedResources)}. " +
                (topProc is not null
                    ? $"{topName}{exitedNote} was among the most active processes during the overlap."
                    : "Several processes contributed concurrently."),
                "Scrub the replay timeline to see which resource rose first — the leading metric is usually the better starting point than the secondary symptom."
            ),
            _ => (
                "Performance Anomaly",
                "Insufficient evidence to isolate a single cause.",
                $"LagLens observed elevated resource activity for {durationText}, but available telemetry did not isolate a definitive bottleneck.",
                "Review the timeline snapshot and compare with a healthy baseline window before changing system settings."
            )
        };

        string confidenceSuffix = incident.Confidence switch
        {
            ConfidenceLevel.Low => " Note: Confidence is Low — correlation only, insufficient evidence to identify a single root cause.",
            ConfidenceLevel.Medium => " Note: Confidence is Medium — strong timing correlation observed, though other background factors may also contribute.",
            _ => string.Empty
        };

        string summary = $"{incident.Severity} • {durationText} • {string.Join("/", incident.AffectedResources)} • " +
                         (topProc is not null ? $"Top: {topName}{exitedNote}" : "No dominant process");

        return incident with
        {
            Title = title,
            Summary = summary,
            PossibleCause = cause,
            WhatHappened = whatHappened + confidenceSuffix,
            RecommendedAction = action
        };
    }

    private static (string, string, string, string) BuildDiskExplanation(
        IncidentRecord incident,
        ActiveProcessEvidence? topProc,
        string topName,
        string exitedNote,
        string durationText)
    {
        bool highLat = (incident.PeakDiskLatencyMs ?? 0) >= 35;
        bool hasIoEvidence = topProc?.PeakIoBytesPerSec is >= 5_000_000;

        string cause = highLat
            ? "Heavy disk activity causing elevated I/O latency."
            : "High disk utilization (latency remained relatively modest).";

        string procNote = hasIoEvidence
            ? $" {topName}{exitedNote} reported significant process I/O (~{topProc!.PeakIoBytesPerSec!.Value / 1_048_576.0:F1} MB/s; note process I/O includes cached reads/writes as well as physical disk access)."
            : " Individual process I/O attribution could not confirm a single physical disk owner.";

        string what = $"Your storage reached {FormatVal(incident.PeakDiskActivePercent, "F0", "%")} active time" +
                      (incident.PeakDiskLatencyMs.HasValue ? $" with peak latency of {incident.PeakDiskLatencyMs:F1} ms" : string.Empty) +
                      $" for {durationText}.{procNote}";

        string action = highLat
            ? "Allow temporary tasks (such as Windows Update, indexing, or backups) to finish. If this repeats while launching apps, check Background App Impact and ensure your SSD has free space."
            : "Sequential transfers at low latency rarely indicate hardware trouble; monitor only if desktop responsiveness drops during the burst.";

        return ("Disk Saturation Detected", cause, what, action);
    }

    private static string FormatVal(double? value, string format, string unit) =>
        value.HasValue ? value.Value.ToString(format) + unit : "Unavailable";
}
