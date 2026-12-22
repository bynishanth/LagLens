using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LagLens.Core.Models;
using LagLens.Core.Storage;

namespace LagLens.Core.Export;

public static class CsvExporter
{
    public static string ExportIncidents(IReadOnlyList<IncidentRecord> incidents, bool redact = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Id,StartedLocal,DurationSec,Severity,Type,Confidence,Title,PeakCpuPct,PeakRamPct,PeakDiskPct,PeakDiskLatencyMs,PeakGpuPct,TopProcess,PossibleCause,RecommendedAction");

        foreach (var i in incidents)
        {
            string topProc = i.ActiveProcesses.FirstOrDefault()?.Name ?? "";
            sb.Append(Escape(i.Id)).Append(',')
              .Append(Escape(i.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
              .Append(i.DurationSeconds.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(i.Severity).Append(',')
              .Append(i.Type).Append(',')
              .Append(i.Confidence).Append(',')
              .Append(Escape(PrivacyRedactor.RedactText(i.Title, redact))).Append(',')
              .Append(Fmt(i.PeakCpuPercent)).Append(',')
              .Append(Fmt(i.PeakRamPercent)).Append(',')
              .Append(Fmt(i.PeakDiskActivePercent)).Append(',')
              .Append(Fmt(i.PeakDiskLatencyMs)).Append(',')
              .Append(Fmt(i.PeakGpuPercent)).Append(',')
              .Append(Escape(PrivacyRedactor.RedactProcessName(topProc, redact))).Append(',')
              .Append(Escape(PrivacyRedactor.RedactText(i.PossibleCause, redact))).Append(',')
              .Append(Escape(PrivacyRedactor.RedactText(i.RecommendedAction, redact)))
              .AppendLine();
        }

        return sb.ToString();
    }

    public static string ExportSamples(IReadOnlyList<PerformanceSample> samples)
    {
        var sb = new StringBuilder();
        sb.AppendLine("TimestampLocal,IsGap,GapReason,CpuPct,MaxCorePct,RamPct,PagesPerSec,DiskActivePct,DiskLatencyMs,DiskReadMBs,DiskWriteMBs,GpuPct,NetDownMbps,NetUpMbps,FrameTimeMs,Fps");

        foreach (var s in samples)
        {
            sb.Append(Escape(s.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))).Append(',')
              .Append(s.IsGap ? "true" : "false").Append(',')
              .Append(Escape(s.GapReason)).Append(',')
              .Append(Fmt(s.TotalCpuPercent)).Append(',')
              .Append(Fmt(s.MaxCoreCpuPercent)).Append(',')
              .Append(Fmt(s.RamUsedPercent)).Append(',')
              .Append(Fmt(s.PagesPerSec)).Append(',')
              .Append(Fmt(s.DiskActivePercent)).Append(',')
              .Append(Fmt(s.DiskLatencyMs)).Append(',')
              .Append(Fmt(s.DiskReadBytesPerSec / 1_048_576.0)).Append(',')
              .Append(Fmt(s.DiskWriteBytesPerSec / 1_048_576.0)).Append(',')
              .Append(Fmt(s.GpuTotalPercent)).Append(',')
              .Append(Fmt(s.NetworkDownloadBytesPerSec * 8.0 / 1_000_000.0)).Append(',')
              .Append(Fmt(s.NetworkUploadBytesPerSec * 8.0 / 1_000_000.0)).Append(',')
              .Append(Fmt(s.FrameTimeMs)).Append(',')
              .Append(Fmt(s.InstantFps))
              .AppendLine();
        }

        return sb.ToString();
    }

    private static string Fmt(double? v) => v.HasValue && double.IsFinite(v.Value)
        ? v.Value.ToString("F2", CultureInfo.InvariantCulture)
        : string.Empty;

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        // Neutralize CSV formula injection (=, +, -, @) while keeping clean text.
        string s = value;
        if (s[0] is '=' or '+' or '-' or '@')
        {
            s = "'" + s;
        }
        return s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
            ? $"\"{s.Replace("\"", "\"\"")}\""
            : s;
    }
}

public static class JsonExporter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static string ExportIncidents(IReadOnlyList<IncidentRecord> incidents, bool redact = false)
    {
        var sanitized = redact
            ? incidents.Select(i => i with
            {
                Title = PrivacyRedactor.RedactText(i.Title, true),
                WhatHappened = PrivacyRedactor.RedactText(i.WhatHappened, true),
                PossibleCause = PrivacyRedactor.RedactText(i.PossibleCause, true),
                RecommendedAction = PrivacyRedactor.RedactText(i.RecommendedAction, true)
            }).ToList()
            : incidents;
        return JsonSerializer.Serialize(sanitized, Options);
    }

    public static string ExportWeeklyReport(WeeklyReport report) =>
        JsonSerializer.Serialize(report, Options);
}

/// <summary>
/// Pure C# zero-dependency PDF 1.4 vector report writer (MIT — avoids AGPL/commercial PDF SDKs
/// and native binary bloat). Generates crisp offline PDF reports with KPI summaries, tables,
/// and embedded vector sparkline charts.
/// </summary>
public static class VectorPdfWriter
{
    private const double PageWidth = 595.28;  // A4 pt
    private const double PageHeight = 841.89;
    private const double Margin = 42;

    public static byte[] WriteWeeklyReportPdf(WeeklyReport report, bool redact = false)
    {
        var pages = new List<StringBuilder>();
        var current = NewPage(pages);
        double y = PageHeight - Margin;

        // Header bar
        DrawRect(current, 0, PageHeight - 76, PageWidth, 76, 0.055, 0.067, 0.090, fill: true);
        DrawRect(current, 0, PageHeight - 79, PageWidth, 3, 0.545, 0.361, 0.965, fill: true);
        DrawText(current, "LagLens Performance Report", Margin, PageHeight - 40, 20, bold: true, r: 0.97, g: 0.98, b: 0.99);
        DrawText(current,
            $"Period: {report.PeriodStartUtc.ToLocalTime():MMM d, yyyy} - {report.PeriodEndUtc.ToLocalTime():MMM d, yyyy}   |   Generated Offline",
            Margin, PageHeight - 59, 9.5, bold: false, r: 0.65, g: 0.72, b: 0.80);

        y = PageHeight - 105;

        // KPI Row
        double cardW = (PageWidth - 2 * Margin - 30) / 4.0;
        DrawKpiCard(current, Margin, y - 54, cardW, 54, "MONITORED TIME", $"{report.TotalMonitoredHours:F1} hrs");
        DrawKpiCard(current, Margin + cardW + 10, y - 54, cardW, 54, "INCIDENTS", $"{report.TotalIncidents}");
        DrawKpiCard(current, Margin + 2 * (cardW + 10), y - 54, cardW, 54, "AVG / PEAK RAM",
            report.AvgRamPercent.HasValue ? $"{report.AvgRamPercent:F0}% / {report.PeakRamPercent:F0}%" : "N/A");
        DrawKpiCard(current, Margin + 3 * (cardW + 10), y - 54, cardW, 54, "TOP BOTTLENECK", Truncate(report.MostFrequentBottleneck, 18));
        y -= 76;

        // Trend summary
        DrawSectionHeading(current, "Trend Summary", Margin, ref y);
        DrawWrappedText(current, PrivacyRedactor.RedactText(report.TrendSummary, redact), Margin, ref y, 9.5, PageWidth - 2 * Margin, 0.2, 0.24, 0.30);
        y -= 10;

        // Vector Chart of Daily Incidents
        if (report.DailyBreakdown.Count >= 1)
        {
            DrawSectionHeading(current, "Daily Incident Count", Margin, ref y);
            double chartH = 95;
            double chartW = PageWidth - 2 * Margin;
            DrawDailyBarChart(current, Margin, y - chartH, chartW, chartH, report.DailyBreakdown);
            y -= chartH + 22;
        }

        // Daily Stats Table
        DrawSectionHeading(current, "Daily Breakdown", Margin, ref y);
        DrawText(current, "Date         Hours   Inc   Avg CPU   Peak CPU   Avg RAM   Peak Lat", Margin, y, 8.5, bold: true, r: 0.25, g: 0.3, b: 0.38);
        y -= 5;
        DrawLine(current, Margin, y, PageWidth - Margin, y, 0.80, 0.83, 0.87, 0.7);
        y -= 12;

        foreach (var d in report.DailyBreakdown.Take(14))
        {
            EnsureSpace(ref current, pages, ref y, 16);
            string row = $"{d.DayUtc,-12} {d.MonitoredSeconds / 3600.0,5:F1} {d.IncidentCount,5}   {d.AvgCpuPercent,6:F1}%   {d.PeakCpuPercent,7:F1}%   {d.AvgRamPercent,6:F1}%   {d.PeakDiskLatencyMs,6:F1}ms";
            DrawText(current, row, Margin, y, 8.2, bold: false, r: 0.15, g: 0.18, b: 0.22);
            y -= 13;
        }
        y -= 10;

        // Lag Fingerprints
        if (report.Fingerprints.Count > 0)
        {
            EnsureSpace(ref current, pages, ref y, 60);
            DrawSectionHeading(current, "Recurring Lag Fingerprints", Margin, ref y);
            foreach (var fp in report.Fingerprints.Take(8))
            {
                EnsureSpace(ref current, pages, ref y, 18);
                DrawWrappedText(current, $"- ({fp.Occurrences}x) {PrivacyRedactor.RedactText(fp.Description, redact)}", Margin, ref y, 9, PageWidth - 2 * Margin, 0.18, 0.21, 0.26);
                y -= 2;
            }
            y -= 8;
        }

        // Top Background Impact Apps
        if (report.TopApps.Count > 0)
        {
            EnsureSpace(ref current, pages, ref y, 60);
            DrawSectionHeading(current, "Background App Impact (Transparent Score 0-100)", Margin, ref y);
            foreach (var app in report.TopApps.Take(8))
            {
                EnsureSpace(ref current, pages, ref y, 18);
                DrawText(current,
                    $"{Truncate(PrivacyRedactor.RedactProcessName(app.ProcessName, redact), 24),-24}  Score: {app.ImpactScore,4:F0}  ({app.CalculationBreakdown})",
                    Margin, y, 8.5, bold: false, r: 0.16, g: 0.20, b: 0.26);
                y -= 13;
            }
            y -= 8;
        }

        // Recommendations
        if (report.Recommendations.Count > 0)
        {
            EnsureSpace(ref current, pages, ref y, 60);
            DrawSectionHeading(current, "Evidence-Based Recommendations", Margin, ref y);
            foreach (var rec in report.Recommendations.Take(6))
            {
                EnsureSpace(ref current, pages, ref y, 36);
                DrawText(current, $"{rec.Title} [Confidence: {rec.Confidence}]", Margin, y, 9.2, bold: true, r: 0.35, g: 0.18, b: 0.72);
                y -= 12;
                DrawWrappedText(current, $"Evidence: {PrivacyRedactor.RedactText(rec.Evidence, redact)}", Margin + 8, ref y, 8.5, PageWidth - 2 * Margin - 8, 0.28, 0.32, 0.38);
                DrawWrappedText(current, $"Action: {PrivacyRedactor.RedactText(rec.Action, redact)}", Margin + 8, ref y, 8.5, PageWidth - 2 * Margin - 8, 0.15, 0.18, 0.22);
                y -= 6;
            }
        }

        // Footer on every page
        for (int p = 0; p < pages.Count; p++)
        {
            DrawLine(pages[p], Margin, 30, PageWidth - Margin, 30, 0.85, 0.88, 0.91, 0.6);
            DrawText(pages[p], $"LagLens — Rewind your PC's performance. (Offline PDF Report)   Page {p + 1} of {pages.Count}",
                Margin, 17, 7.8, bold: false, r: 0.45, g: 0.50, b: 0.58);
        }

        return AssemblePdfDocument(pages);
    }

    public static byte[] WriteIncidentPdf(IncidentRecord incident, bool redact = false)
    {
        var pages = new List<StringBuilder>();
        var page = NewPage(pages);
        double y = PageHeight - Margin;

        DrawRect(page, 0, PageHeight - 76, PageWidth, 76, 0.055, 0.067, 0.090, fill: true);
        DrawRect(page, 0, PageHeight - 79, PageWidth, 3, 0.973, 0.443, 0.443, fill: true);
        DrawText(page, PrivacyRedactor.RedactText(incident.Title, redact), Margin, PageHeight - 38, 18, bold: true, r: 0.97, g: 0.98, b: 0.99);
        DrawText(page,
            $"{incident.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}   |   Severity: {incident.Severity}   |   Confidence: {incident.Confidence}   |   Duration: {incident.DurationSeconds:F1}s",
            Margin, PageHeight - 58, 9, bold: false, r: 0.72, g: 0.78, b: 0.86);

        y = PageHeight - 108;
        DrawSectionHeading(page, "What Happened", Margin, ref y);
        DrawWrappedText(page, PrivacyRedactor.RedactText(incident.WhatHappened, redact), Margin, ref y, 9.5, PageWidth - 2 * Margin, 0.16, 0.20, 0.26);
        y -= 10;

        DrawSectionHeading(page, "Possible Cause & Recommendation", Margin, ref y);
        DrawWrappedText(page, $"Cause: {PrivacyRedactor.RedactText(incident.PossibleCause, redact)}", Margin, ref y, 9.2, PageWidth - 2 * Margin, 0.18, 0.22, 0.28);
        DrawWrappedText(page, $"Recommended Action: {PrivacyRedactor.RedactText(incident.RecommendedAction, redact)}", Margin, ref y, 9.2, PageWidth - 2 * Margin, 0.18, 0.22, 0.28);
        y -= 10;

        if (incident.ReplaySamples.Count >= 2)
        {
            DrawSectionHeading(page, "Resource Replay Trace (CPU Blue / Disk Amber)", Margin, ref y);
            double chartH = 120;
            DrawReplayTrace(page, Margin, y - chartH, PageWidth - 2 * Margin, chartH, incident.ReplaySamples);
            y -= chartH + 22;
        }

        DrawSectionHeading(page, "Active Processes During Incident", Margin, ref y);
        foreach (var proc in incident.ActiveProcesses.Take(10))
        {
            EnsureSpace(ref page, pages, ref y, 16);
            string exited = proc.ExitedBeforeReplay ? " [closed]" : "";
            string name = PrivacyRedactor.RedactProcessName(proc.Name, redact) + exited;
            string line = $"{Truncate(name, 30),-30}  CPU: {FmtOpt(proc.PeakCpuPercent, "%"),7}  RAM: {(proc.PeakMemoryBytes.HasValue ? $"{proc.PeakMemoryBytes.Value / 1_048_576.0:F0} MB" : "N/A"),8}  I/O: {(proc.PeakIoBytesPerSec.HasValue ? $"{proc.PeakIoBytesPerSec.Value / 1_048_576.0:F1} MB/s" : "N/A")}";
            DrawText(page, line, Margin, y, 8.3, bold: false, r: 0.15, g: 0.18, b: 0.22);
            y -= 13;
        }

        DrawLine(page, Margin, 30, PageWidth - Margin, 30, 0.85, 0.88, 0.91, 0.6);
        DrawText(page, "LagLens Incident Report — Generated Offline", Margin, 17, 7.8, bold: false, r: 0.45, g: 0.50, b: 0.58);

        return AssemblePdfDocument(pages);
    }

    private static StringBuilder NewPage(List<StringBuilder> pages)
    {
        var sb = new StringBuilder();
        pages.Add(sb);
        return sb;
    }

    private static void EnsureSpace(ref StringBuilder current, List<StringBuilder> pages, ref double y, double needed)
    {
        if (y - needed < 48)
        {
            current = NewPage(pages);
            y = PageHeight - Margin;
        }
    }

    private static void DrawKpiCard(StringBuilder sb, double x, double y, double w, double h, string label, string value)
    {
        DrawRect(sb, x, y, w, h, 0.955, 0.962, 0.975, fill: true);
        DrawRect(sb, x, y, w, h, 0.86, 0.88, 0.92, fill: false, lineWidth: 0.6);
        DrawText(sb, label, x + 9, y + h - 16, 7.2, bold: true, r: 0.42, g: 0.48, b: 0.56);
        DrawText(sb, value, x + 9, y + 14, 12.5, bold: true, r: 0.09, g: 0.11, b: 0.15);
    }

    private static void DrawSectionHeading(StringBuilder sb, string text, double x, ref double y)
    {
        DrawText(sb, text, x, y, 11.5, bold: true, r: 0.09, g: 0.11, b: 0.16);
        y -= 5;
        DrawLine(sb, x, y, PageWidth - Margin, y, 0.545, 0.361, 0.965, 1.0);
        y -= 14;
    }

    private static void DrawDailyBarChart(StringBuilder sb, double x, double y, double w, double h, IReadOnlyList<DailyStatsRecord> days)
    {
        DrawRect(sb, x, y, w, h, 0.965, 0.970, 0.980, fill: true);
        int maxCount = Math.Max(1, days.Max(d => d.IncidentCount));
        double slotW = w / Math.Max(1, days.Count);
        double barW = Math.Min(36, slotW * 0.62);

        for (int i = 0; i < days.Count; i++)
        {
            double barH = (h - 28) * days[i].IncidentCount / maxCount;
            double bx = x + i * slotW + (slotW - barW) / 2.0;
            DrawRect(sb, bx, y + 16, barW, Math.Max(1, barH), 0.545, 0.361, 0.965, fill: true);
            DrawText(sb, days[i].DayUtc.Length >= 10 ? days[i].DayUtc[5..] : days[i].DayUtc,
                bx, y + 5, 6.8, false, 0.35, 0.40, 0.48);
            DrawText(sb, days[i].IncidentCount.ToString(CultureInfo.InvariantCulture),
                bx + barW / 2.0 - 3, y + 18 + Math.Max(1, barH), 7.2, true, 0.2, 0.24, 0.30);
        }
    }

    private static void DrawReplayTrace(StringBuilder sb, double x, double y, double w, double h, IReadOnlyList<PerformanceSample> samples)
    {
        DrawRect(sb, x, y, w, h, 0.08, 0.09, 0.11, fill: true);
        for (int g = 1; g <= 3; g++)
        {
            double gy = y + h * g / 4.0;
            DrawLine(sb, x, gy, x + w, gy, 0.20, 0.23, 0.28, 0.4);
        }

        PlotSeries(sb, samples, s => s.TotalCpuPercent, x, y + 6, w, h - 12, 0.376, 0.647, 0.980);
        PlotSeries(sb, samples, s => s.DiskActivePercent, x, y + 6, w, h - 12, 0.984, 0.749, 0.141);
    }

    private static void PlotSeries(StringBuilder sb, IReadOnlyList<PerformanceSample> samples, Func<PerformanceSample, double?> selector,
        double x, double y, double w, double h, double r, double g, double b)
    {
        if (samples.Count < 2) return;
        sb.Append(CultureInfo.InvariantCulture, $"{r:F3} {g:F3} {b:F3} RG 1.3 w ");
        bool penDown = false;
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            double? v = s.IsGap ? null : selector(s);
            if (!v.HasValue)
            {
                penDown = false;
                continue;
            }
            double px = x + w * i / (samples.Count - 1.0);
            double py = y + h * Math.Clamp(v.Value, 0, 100) / 100.0;
            sb.Append(CultureInfo.InvariantCulture, $"{(penDown ? $"{px:F1} {py:F1} l " : $"{px:F1} {py:F1} m ")}");
            penDown = true;
        }
        sb.AppendLine("S");
    }

    private static void DrawWrappedText(StringBuilder sb, string text, double x, ref double y, double fontSize, double maxWidth, double r, double g, double b)
    {
        int approxChars = Math.Max(20, (int)(maxWidth / (fontSize * 0.50)));
        var words = text.Replace('\r', ' ').Replace('\n', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var line = new StringBuilder();

        foreach (var word in words)
        {
            if (line.Length + word.Length + 1 > approxChars && line.Length > 0)
            {
                DrawText(sb, line.ToString(), x, y, fontSize, false, r, g, b);
                y -= fontSize + 3.2;
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }

        if (line.Length > 0)
        {
            DrawText(sb, line.ToString(), x, y, fontSize, false, r, g, b);
            y -= fontSize + 3.2;
        }
    }

    private static void DrawText(StringBuilder sb, string text, double x, double y, double size, bool bold, double r, double g, double b)
    {
        sb.Append(CultureInfo.InvariantCulture, $"BT {(bold ? "/F2" : "/F1")} {size:F1} Tf {r:F3} {g:F3} {b:F3} rg {x:F1} {y:F1} Td (")
          .Append(EscapePdfString(text))
          .AppendLine(") Tj ET");
    }

    private static void DrawRect(StringBuilder sb, double x, double y, double w, double h, double r, double g, double b, bool fill, double lineWidth = 0.5)
    {
        if (fill)
            sb.Append(CultureInfo.InvariantCulture, $"{r:F3} {g:F3} {b:F3} rg {x:F1} {y:F1} {w:F1} {h:F1} re f\n");
        else
            sb.Append(CultureInfo.InvariantCulture, $"{r:F3} {g:F3} {b:F3} RG {lineWidth:F2} w {x:F1} {y:F1} {w:F1} {h:F1} re S\n");
    }

    private static void DrawLine(StringBuilder sb, double x1, double y1, double x2, double y2, double r, double g, double b, double width)
    {
        sb.Append(CultureInfo.InvariantCulture, $"{r:F3} {g:F3} {b:F3} RG {width:F2} w {x1:F1} {y1:F1} m {x2:F1} {y2:F1} l S\n");
    }

    private static string EscapePdfString(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            char safe = c is >= ' ' and <= '~' ? c : (c is '•' or '·' ? '-' : (c is '—' or '–' ? '-' : '?'));
            if (safe is '\\' or '(' or ')') sb.Append('\\');
            sb.Append(safe);
        }
        return sb.ToString();
    }

    private static string FmtOpt(double? v, string unit) => v.HasValue ? $"{v.Value:F1}{unit}" : "N/A";
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + ".";

    private static byte[] AssemblePdfDocument(List<StringBuilder> pageStreams)
    {
        // Objects: 1=Catalog, 2=Pages, 3=Font Regular (Helvetica), 4=Font Bold (Helvetica-Bold),
        // then per page: content stream obj, page obj.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "", // placeholder for Pages
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"
        };

        var kids = new List<string>();
        foreach (var stream in pageStreams)
        {
            byte[] contentBytes = Encoding.ASCII.GetBytes(stream.ToString());
            int contentId = objects.Count + 1;
            objects.Add($"<< /Length {contentBytes.Length} >>\nstream\n{stream}endstream");

            int pageId = objects.Count + 1;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth:F2} {PageHeight:F2}] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentId} 0 R >>");
            kids.Add($"{pageId} 0 R");
        }

        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids)}] /Count {kids.Count} >>";

        using var ms = new MemoryStream();
        using var writer = new StreamWriter(ms, Encoding.ASCII, leaveOpen: true);
        writer.NewLine = "\n";
        writer.WriteLine("%PDF-1.4");
        writer.Flush();

        var offsets = new List<long> { 0 };
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            writer.WriteLine($"{i + 1} 0 obj");
            writer.WriteLine(objects[i]);
            writer.WriteLine("endobj");
            writer.Flush();
        }

        long xrefOffset = ms.Position;
        writer.WriteLine("xref");
        writer.WriteLine($"0 {objects.Count + 1}");
        writer.WriteLine("0000000000 65535 f ");
        for (int i = 1; i <= objects.Count; i++)
        {
            writer.WriteLine($"{offsets[i]:D10} 00000 n ");
        }
        writer.WriteLine("trailer");
        writer.WriteLine($"<< /Size {objects.Count + 1} /Root 1 0 R >>");
        writer.WriteLine("startxref");
        writer.WriteLine(xrefOffset);
        writer.WriteLine("%%EOF");
        writer.Flush();

        return ms.ToArray();
    }
}
