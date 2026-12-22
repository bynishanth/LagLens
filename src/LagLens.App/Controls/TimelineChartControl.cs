using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LagLens.Core.Models;

namespace LagLens.App.Controls;

/// <summary>
/// High-performance, zero-external-dependency WPF vector chart inspired by video-editing timelines.
/// Uses StreamGeometry + frozen pens/brushes for low memory, razor-sharp DPI scaling,
/// explicit gap rendering for missed samples, incident highlight bands, peak markers,
/// zoom range selection, hover crosshair tooltips, and draggable playhead scrubbing.
/// Zero GPU/CPU work occurs when the host window is hidden.
/// </summary>
public sealed class TimelineChartControl : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<PerformanceSample>), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex), typeof(int), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty HighlightStartUtcProperty = DependencyProperty.Register(
        nameof(HighlightStartUtc), typeof(DateTime?), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HighlightEndUtcProperty = DependencyProperty.Register(
        nameof(HighlightEndUtc), typeof(DateTime?), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PeakUtcProperty = DependencyProperty.Register(
        nameof(PeakUtc), typeof(DateTime?), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowCpuProperty = DependencyProperty.Register(
        nameof(ShowCpu), typeof(bool), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowRamProperty = DependencyProperty.Register(
        nameof(ShowRam), typeof(bool), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowDiskProperty = DependencyProperty.Register(
        nameof(ShowDisk), typeof(bool), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowGpuProperty = DependencyProperty.Register(
        nameof(ShowGpu), typeof(bool), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowNetworkProperty = DependencyProperty.Register(
        nameof(ShowNetwork), typeof(bool), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CompactModeProperty = DependencyProperty.Register(
        nameof(CompactMode), typeof(bool), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomStartIndexProperty = DependencyProperty.Register(
        nameof(ZoomStartIndex), typeof(int), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ZoomEndIndexProperty = DependencyProperty.Register(
        nameof(ZoomEndIndex), typeof(int), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty IncidentsProperty = DependencyProperty.Register(
        nameof(Incidents), typeof(IReadOnlyList<IncidentRecord>), typeof(TimelineChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public event EventHandler<IncidentRecord>? IncidentClicked;

    public IReadOnlyList<PerformanceSample>? Samples { get => (IReadOnlyList<PerformanceSample>?)GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }
    public int SelectedIndex { get => (int)GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }
    public DateTime? HighlightStartUtc { get => (DateTime?)GetValue(HighlightStartUtcProperty); set => SetValue(HighlightStartUtcProperty, value); }
    public DateTime? HighlightEndUtc { get => (DateTime?)GetValue(HighlightEndUtcProperty); set => SetValue(HighlightEndUtcProperty, value); }
    public DateTime? PeakUtc { get => (DateTime?)GetValue(PeakUtcProperty); set => SetValue(PeakUtcProperty, value); }
    public bool ShowCpu { get => (bool)GetValue(ShowCpuProperty); set => SetValue(ShowCpuProperty, value); }
    public bool ShowRam { get => (bool)GetValue(ShowRamProperty); set => SetValue(ShowRamProperty, value); }
    public bool ShowDisk { get => (bool)GetValue(ShowDiskProperty); set => SetValue(ShowDiskProperty, value); }
    public bool ShowGpu { get => (bool)GetValue(ShowGpuProperty); set => SetValue(ShowGpuProperty, value); }
    public bool ShowNetwork { get => (bool)GetValue(ShowNetworkProperty); set => SetValue(ShowNetworkProperty, value); }
    public bool CompactMode { get => (bool)GetValue(CompactModeProperty); set => SetValue(CompactModeProperty, value); }
    public int ZoomStartIndex { get => (int)GetValue(ZoomStartIndexProperty); set => SetValue(ZoomStartIndexProperty, value); }
    public int ZoomEndIndex { get => (int)GetValue(ZoomEndIndexProperty); set => SetValue(ZoomEndIndexProperty, value); }
    public IReadOnlyList<IncidentRecord>? Incidents { get => (IReadOnlyList<IncidentRecord>?)GetValue(IncidentsProperty); set => SetValue(IncidentsProperty, value); }

    private bool _isDragging;
    private bool _isZoomDragging;
    private double _zoomDragStartX;
    private double _hoverX = -1;
    private double _hoverY = -1;
    private readonly ToolTip _toolTip;

    private static readonly Pen CpuPen = CreateFrozenPen(Color.FromRgb(0x60, 0xA5, 0xFA), 2.0);
    private static readonly Pen RamPen = CreateFrozenPen(Color.FromRgb(0xA7, 0x8B, 0xFA), 1.8);
    private static readonly Pen DiskPen = CreateFrozenPen(Color.FromRgb(0xFB, 0xBF, 0x24), 1.9);
    private static readonly Pen GpuPen = CreateFrozenPen(Color.FromRgb(0x34, 0xD3, 0x99), 1.8);
    private static readonly Pen NetPen = CreateFrozenPen(Color.FromRgb(0x22, 0xD3, 0xEE), 1.6);
    private static readonly Pen PlayheadPen = CreateFrozenPen(Color.FromRgb(0x8B, 0x5C, 0xF6), 2.0);
    private static readonly Pen HoverPen = CreateFrozenPen(Color.FromArgb(120, 0x94, 0xA3, 0xB8), 1.0, dashed: true);
    private static readonly Pen GridPen = CreateFrozenPen(Color.FromArgb(55, 0x94, 0xA3, 0xB8), 1.0);
    private static readonly Brush IncidentBandBrush = CreateFrozenBrush(Color.FromArgb(42, 0xF8, 0x71, 0x71));
    private static readonly Brush GapBandBrush = CreateFrozenBrush(Color.FromArgb(45, 0x64, 0x74, 0x8B));
    private static readonly Brush ZoomSelectBrush = CreateFrozenBrush(Color.FromArgb(50, 0x8B, 0x5C, 0xF6));
    private static readonly Brush PeakDotBrush = CreateFrozenBrush(Color.FromRgb(0xF8, 0x71, 0x71));
    private static readonly Typeface LabelTypeface = new("Segoe UI Variable Text, Segoe UI, Arial");

    public TimelineChartControl()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Cross;

        _toolTip = new ToolTip
        {
            Placement = PlacementMode.Relative,
            PlacementTarget = this,
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1F, 0x27)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x34, 0x3C, 0x4A)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            Padding = new Thickness(10, 7, 10, 7),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 11.5
        };
    }

    private Rect GetPlotRect()
    {
        double leftPad = CompactMode ? 34 : 40;
        double rightPad = 14;
        double topPad = CompactMode ? 12 : 20;
        double bottomPad = CompactMode ? 20 : 26;
        return new Rect(
            leftPad,
            topPad,
            Math.Max(10, ActualWidth - leftPad - rightPad),
            Math.Max(10, ActualHeight - topPad - bottomPad));
    }

    private (int Start, int End) GetVisibleRange(IReadOnlyList<PerformanceSample> samples)
    {
        int start = Math.Clamp(ZoomStartIndex, 0, Math.Max(0, samples.Count - 1));
        int end = ZoomEndIndex >= 0 ? Math.Clamp(ZoomEndIndex, start, samples.Count - 1) : samples.Count - 1;
        if (end <= start && samples.Count > 1)
        {
            start = 0;
            end = samples.Count - 1;
        }
        return (start, end);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 30) return;

        var plot = GetPlotRect();
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var axisLabelBrush = TryFindResource("TextMutedBrush") as Brush ?? Brushes.SlateGray;

        // Subtle horizontal grid lines (0, 25, 50, 75, 100%)
        for (int pct = 0; pct <= 100; pct += 25)
        {
            double gy = plot.Bottom - plot.Height * pct / 100.0;
            dc.DrawLine(GridPen, new Point(plot.Left, gy), new Point(plot.Right, gy));
            if (!CompactMode || pct % 50 == 0)
            {
                var ft = new FormattedText($"{pct}%", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    LabelTypeface, 10, axisLabelBrush, dpi);
                dc.DrawText(ft, new Point(plot.Left - ft.Width - 6, gy - ft.Height / 2));
            }
        }

        var samples = Samples;
        if (samples is null || samples.Count < 2)
        {
            var emptyText = new FormattedText(
                "Collecting performance samples…",
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, 12.5, axisLabelBrush, dpi);
            dc.DrawText(emptyText, new Point(plot.Left + (plot.Width - emptyText.Width) / 2, plot.Top + (plot.Height - emptyText.Height) / 2));
            return;
        }

        var (startIdx, endIdx) = GetVisibleRange(samples);
        int span = Math.Max(1, endIdx - startIdx);

        double XForIndex(int idx) => plot.Left + plot.Width * (idx - startIdx) / span;
        double YForPct(double pct) => plot.Bottom - plot.Height * Math.Clamp(pct, 0, 100) / 100.0;

        // Draw explicit gap bands so missed intervals are never disguised as smooth curves.
        for (int i = startIdx; i <= endIdx; i++)
        {
            if (samples[i].IsGap)
            {
                double gx = XForIndex(i);
                double gw = Math.Max(4, plot.Width / span);
                dc.DrawRectangle(GapBandBrush, null, new Rect(gx - gw / 2, plot.Top, gw, plot.Height));
            }
        }

        // Draw incident highlight bands
        if (Incidents is not null)
        {
            foreach (var inc in Incidents)
            {
                DrawBand(dc, samples, startIdx, endIdx, inc.StartedUtc, inc.EndedUtc, XForIndex, plot, GetSeverityBandBrush(inc.Severity));
            }
        }
        else if (HighlightStartUtc.HasValue && HighlightEndUtc.HasValue)
        {
            DrawBand(dc, samples, startIdx, endIdx, HighlightStartUtc.Value, HighlightEndUtc.Value, XForIndex, plot, IncidentBandBrush);
        }

        // Draw metric curves with subtle fill on CPU
        if (ShowNetwork)
        {
            double maxNet = 10;
            for (int i = startIdx; i <= endIdx; i++)
            {
                double m = ((samples[i].NetworkDownloadBytesPerSec ?? 0) + (samples[i].NetworkUploadBytesPerSec ?? 0)) * 8.0 / 1_000_000.0;
                if (m > maxNet) maxNet = m;
            }
            DrawSeries(dc, samples, startIdx, endIdx, s =>
                s.NetworkDownloadBytesPerSec.HasValue
                    ? ((s.NetworkDownloadBytesPerSec.Value + (s.NetworkUploadBytesPerSec ?? 0)) * 8.0 / 1_000_000.0) / maxNet * 100.0
                    : null,
                NetPen, null, XForIndex, YForPct, plot.Bottom);
        }

        if (ShowGpu)
            DrawSeries(dc, samples, startIdx, endIdx, s => s.GpuAvailable ? s.GpuTotalPercent : null, GpuPen, null, XForIndex, YForPct, plot.Bottom);

        if (ShowRam)
            DrawSeries(dc, samples, startIdx, endIdx, s => s.RamUsedPercent, RamPen, null, XForIndex, YForPct, plot.Bottom);

        if (ShowDisk)
            DrawSeries(dc, samples, startIdx, endIdx, s => s.DiskActivePercent, DiskPen, null, XForIndex, YForPct, plot.Bottom);

        if (ShowCpu)
            DrawSeries(dc, samples, startIdx, endIdx, s => s.TotalCpuPercent, CpuPen, Color.FromArgb(30, 0x60, 0xA5, 0xFA), XForIndex, YForPct, plot.Bottom);

        // Peak marker dot
        if (PeakUtc.HasValue)
        {
            int peakIdx = FindNearestIndex(samples, startIdx, endIdx, PeakUtc.Value);
            if (peakIdx >= 0 && !samples[peakIdx].IsGap)
            {
                double px = XForIndex(peakIdx);
                double peakVal = Math.Max(samples[peakIdx].DiskActivePercent ?? 0, samples[peakIdx].TotalCpuPercent ?? 0);
                double py = YForPct(peakVal);
                dc.DrawEllipse(PeakDotBrush, new Pen(Brushes.White, 1.5), new Point(px, py), 5, 5);
            }
        }

        // X-axis time labels (4-5 ticks)
        int tickCount = CompactMode ? 3 : 5;
        for (int t = 0; t < tickCount; t++)
        {
            int idx = startIdx + (int)Math.Round(span * t / (double)(tickCount - 1));
            double tx = XForIndex(idx);
            string label = samples[idx].TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, 10, axisLabelBrush, dpi);
            double lx = Math.Clamp(tx - ft.Width / 2, plot.Left, plot.Right - ft.Width);
            dc.DrawText(ft, new Point(lx, plot.Bottom + 5));
        }

        // Drag zoom overlay
        if (_isZoomDragging && _hoverX >= 0)
        {
            double x1 = Math.Clamp(Math.Min(_zoomDragStartX, _hoverX), plot.Left, plot.Right);
            double x2 = Math.Clamp(Math.Max(_zoomDragStartX, _hoverX), plot.Left, plot.Right);
            dc.DrawRectangle(ZoomSelectBrush, PlayheadPen, new Rect(x1, plot.Top, x2 - x1, plot.Height));
        }

        // Hover crosshair
        if (_hoverX >= plot.Left && _hoverX <= plot.Right && !_isZoomDragging)
        {
            dc.DrawLine(HoverPen, new Point(_hoverX, plot.Top), new Point(_hoverX, plot.Bottom));
        }

        // Draggable Playhead indicator
        if (SelectedIndex >= startIdx && SelectedIndex <= endIdx)
        {
            double sx = XForIndex(SelectedIndex);
            dc.DrawLine(PlayheadPen, new Point(sx, plot.Top - 2), new Point(sx, plot.Bottom + 2));

            var handle = new StreamGeometry();
            using (var ctx = handle.Open())
            {
                ctx.BeginFigure(new Point(sx - 5, plot.Top - 6), true, true);
                ctx.LineTo(new Point(sx + 5, plot.Top - 6), true, false);
                ctx.LineTo(new Point(sx, plot.Top + 1), true, false);
            }
            handle.Freeze();
            dc.DrawGeometry(Brushes.MediumPurple, null, handle);
        }
    }

    private static void DrawBand(DrawingContext dc, IReadOnlyList<PerformanceSample> samples, int startIdx, int endIdx,
        DateTime bandStart, DateTime bandEnd, Func<int, double> xForIndex, Rect plot, Brush brush)
    {
        int i1 = FindNearestIndex(samples, startIdx, endIdx, bandStart);
        int i2 = FindNearestIndex(samples, startIdx, endIdx, bandEnd);
        if (i1 < 0 || i2 < 0) return;
        double x1 = xForIndex(Math.Min(i1, i2));
        double x2 = Math.Max(x1 + 6, xForIndex(Math.Max(i1, i2)));
        dc.DrawRectangle(brush, null, new Rect(Math.Max(plot.Left, x1), plot.Top, Math.Min(plot.Right, x2) - Math.Max(plot.Left, x1), plot.Height));
    }

    private static void DrawSeries(
        DrawingContext dc,
        IReadOnlyList<PerformanceSample> samples,
        int startIdx,
        int endIdx,
        Func<PerformanceSample, double?> selector,
        Pen pen,
        Color? areaFillColor,
        Func<int, double> xForIndex,
        Func<double, double> yForPct,
        double bottomY)
    {
        var lineGeo = new StreamGeometry();
        StreamGeometry? fillGeo = areaFillColor.HasValue ? new StreamGeometry() : null;

        using (var lc = lineGeo.Open())
        using (var fc = fillGeo?.Open())
        {
            bool penDown = false;
            Point firstPt = default;
            Point lastPt = default;

            for (int i = startIdx; i <= endIdx; i++)
            {
                var s = samples[i];
                double? val = s.IsGap ? null : selector(s);
                if (!val.HasValue || !double.IsFinite(val.Value))
                {
                    if (penDown && fc is not null)
                    {
                        fc.LineTo(new Point(lastPt.X, bottomY), false, false);
                        fc.LineTo(new Point(firstPt.X, bottomY), false, false);
                    }
                    penDown = false;
                    continue;
                }

                var pt = new Point(xForIndex(i), yForPct(val.Value));
                if (!penDown)
                {
                    lc.BeginFigure(pt, false, false);
                    fc?.BeginFigure(new Point(pt.X, bottomY), true, true);
                    fc?.LineTo(pt, false, false);
                    firstPt = pt;
                    penDown = true;
                }
                else
                {
                    lc.LineTo(pt, true, false);
                    fc?.LineTo(pt, false, false);
                }
                lastPt = pt;
            }

            if (penDown && fc is not null)
            {
                fc.LineTo(new Point(lastPt.X, bottomY), false, false);
                fc.LineTo(new Point(firstPt.X, bottomY), false, false);
            }
        }

        lineGeo.Freeze();
        if (fillGeo is not null && areaFillColor.HasValue)
        {
            fillGeo.Freeze();
            var fb = new SolidColorBrush(areaFillColor.Value);
            fb.Freeze();
            dc.DrawGeometry(fb, null, fillGeo);
        }
        dc.DrawGeometry(null, pen, lineGeo);
    }

    private int IndexFromPoint(double x)
    {
        var samples = Samples;
        if (samples is null || samples.Count == 0) return -1;
        var plot = GetPlotRect();
        var (start, end) = GetVisibleRange(samples);
        double ratio = Math.Clamp((x - plot.Left) / Math.Max(1, plot.Width), 0, 1);
        return Math.Clamp(start + (int)Math.Round(ratio * (end - start)), start, end);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var pos = e.GetPosition(this);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            _isZoomDragging = true;
            _zoomDragStartX = pos.X;
            CaptureMouse();
            return;
        }

        // Check click on incident band first
        var samples = Samples;
        if (samples is not null && Incidents is not null)
        {
            int idx = IndexFromPoint(pos.X);
            if (idx >= 0 && idx < samples.Count)
            {
                var clickedUtc = samples[idx].TimestampUtc;
                var hit = Incidents.FirstOrDefault(i => clickedUtc >= i.StartedUtc.AddSeconds(-1) && clickedUtc <= i.EndedUtc.AddSeconds(1));
                if (hit is not null && e.ClickCount == 2)
                {
                    IncidentClicked?.Invoke(this, hit);
                }
            }
        }

        _isDragging = true;
        SelectedIndex = IndexFromPoint(pos.X);
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        _hoverX = pos.X;
        _hoverY = pos.Y;

        if (_isDragging)
        {
            SelectedIndex = IndexFromPoint(pos.X);
        }

        UpdateHoverTooltip(pos);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isZoomDragging)
        {
            int a = IndexFromPoint(_zoomDragStartX);
            int b = IndexFromPoint(e.GetPosition(this).X);
            if (a >= 0 && b >= 0 && Math.Abs(b - a) >= 4)
            {
                ZoomStartIndex = Math.Min(a, b);
                ZoomEndIndex = Math.Max(a, b);
            }
            _isZoomDragging = false;
            ReleaseMouseCapture();
            InvalidateVisual();
            return;
        }

        _isDragging = false;
        ReleaseMouseCapture();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverX = -1;
        _toolTip.IsOpen = false;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var samples = Samples;
        if (samples is null || samples.Count == 0) return;

        if (e.Key == Key.Left)
        {
            SelectedIndex = Math.Max(0, SelectedIndex - 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            SelectedIndex = Math.Min(samples.Count - 1, SelectedIndex + 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Home)
        {
            SelectedIndex = 0;
            e.Handled = true;
        }
        else if (e.Key == Key.End)
        {
            SelectedIndex = samples.Count - 1;
            e.Handled = true;
        }
    }

    private void UpdateHoverTooltip(Point pos)
    {
        var samples = Samples;
        var plot = GetPlotRect();
        if (samples is null || samples.Count == 0 || !plot.Contains(pos))
        {
            _toolTip.IsOpen = false;
            return;
        }

        int idx = IndexFromPoint(pos.X);
        if (idx < 0 || idx >= samples.Count)
        {
            _toolTip.IsOpen = false;
            return;
        }

        var s = samples[idx];
        string text = s.IsGap
            ? $"{s.TimestampUtc.ToLocalTime():HH:mm:ss} — Gap\n{s.GapReason ?? "Missed sample"}"
            : $"{s.TimestampUtc.ToLocalTime():HH:mm:ss}\n" +
              $"CPU: {Fmt(s.TotalCpuPercent, "%")}  •  RAM: {Fmt(s.RamUsedPercent, "%")}\n" +
              $"Disk: {Fmt(s.DiskActivePercent, "%")} ({Fmt(s.DiskLatencyMs, " ms")})  •  GPU: {(s.GpuAvailable ? Fmt(s.GpuTotalPercent, "%") : "N/A")}";

        _toolTip.Content = text;
        _toolTip.HorizontalOffset = Math.Min(pos.X + 14, ActualWidth - 190);
        _toolTip.VerticalOffset = Math.Max(8, pos.Y - 60);
        _toolTip.IsOpen = true;
    }

    private static string Fmt(double? v, string unit) => v.HasValue ? $"{v.Value:F1}{unit}" : "N/A";

    private static int FindNearestIndex(IReadOnlyList<PerformanceSample> samples, int start, int end, DateTime target)
    {
        int best = -1;
        double bestDiff = double.MaxValue;
        for (int i = start; i <= end; i++)
        {
            double diff = Math.Abs((samples[i].TimestampUtc - target).TotalSeconds);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = i;
            }
        }
        return best;
    }

    private static Brush GetSeverityBandBrush(IncidentSeverity sev) => sev switch
    {
        IncidentSeverity.Critical => CreateFrozenBrush(Color.FromArgb(62, 0xF8, 0x71, 0x71)),
        IncidentSeverity.High => CreateFrozenBrush(Color.FromArgb(46, 0xF8, 0x71, 0x71)),
        IncidentSeverity.Medium => CreateFrozenBrush(Color.FromArgb(34, 0xFB, 0xBF, 0x24)),
        _ => CreateFrozenBrush(Color.FromArgb(24, 0x8B, 0x5C, 0xF6))
    };

    private static Pen CreateFrozenPen(Color color, double thickness, bool dashed = false)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (dashed) pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        return pen;
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}

/// <summary>
/// Ultra-light vector sparkline for KPI cards and gaming frame-time graphs.
/// </summary>
public sealed class SparklineControl : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double?>), typeof(SparklineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeBrushProperty = DependencyProperty.Register(
        nameof(StrokeBrush), typeof(Brush), typeof(SparklineControl),
        new FrameworkPropertyMetadata(Brushes.CornflowerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(SparklineControl),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double?>? Values { get => (IReadOnlyList<double?>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush StrokeBrush { get => (Brush)GetValue(StrokeBrushProperty); set => SetValue(StrokeBrushProperty, value); }
    public double MaxValue { get => (double)GetValue(MaxValueProperty); set => SetValue(MaxValueProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var vals = Values;
        if (vals is null || vals.Count < 2 || ActualWidth < 10 || ActualHeight < 6) return;

        double max = MaxValue > 0 ? MaxValue : Math.Max(1, vals.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty(1).Max());
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            bool down = false;
            for (int i = 0; i < vals.Count; i++)
            {
                if (!vals[i].HasValue || !double.IsFinite(vals[i]!.Value)) { down = false; continue; }
                double x = ActualWidth * i / (vals.Count - 1.0);
                double y = ActualHeight - 2 - (ActualHeight - 4) * Math.Clamp(vals[i]!.Value / max, 0, 1);
                var pt = new Point(x, y);
                if (!down) { ctx.BeginFigure(pt, false, false); down = true; }
                else ctx.LineTo(pt, true, false);
            }
        }
        geo.Freeze();
        var pen = new Pen(StrokeBrush, 1.7) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}
