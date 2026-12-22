using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LagLens.Core.Models;
using LagLens.Core.Storage;

namespace LagLens.App.Services;

/// <summary>
/// Renders an attractive 1200x630 PNG Performance Share Card offline using RenderTargetBitmap,
/// with automatic privacy redaction for usernames, machine names, and local paths.
/// </summary>
public static class ShareCardExporter
{
    public static byte[] RenderIncidentCardPng(IncidentRecord incident, bool redact = true)
    {
        const double width = 1200;
        const double height = 630;

        var root = new Border
        {
            Width = width,
            Height = height,
            Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x10)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2C, 0x36)),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(56, 48, 56, 44)
        };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Child = grid;

        // Top Brand Row
        var topRow = new DockPanel();
        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(new Border
        {
            Width = 14, Height = 36, CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromRgb(0x8B, 0x5C, 0xF6)),
            Margin = new Thickness(0, 0, 14, 0)
        });
        var brandText = new StackPanel();
        brandText.Children.Add(new TextBlock
        {
            Text = "LagLens", FontSize = 26, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC))
        });
        brandText.Children.Add(new TextBlock
        {
            Text = "Rewind your PC's performance.", FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
        });
        brand.Children.Add(brandText);
        DockPanel.SetDock(brand, Dock.Left);
        topRow.Children.Add(brand);

        Color sevColor = incident.Severity switch
        {
            IncidentSeverity.Critical or IncidentSeverity.High => Color.FromRgb(0xF8, 0x71, 0x71),
            IncidentSeverity.Medium => Color.FromRgb(0xFB, 0xBF, 0x24),
            _ => Color.FromRgb(0xA7, 0x8B, 0xFA)
        };
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(45, sevColor.R, sevColor.G, sevColor.B)),
            BorderBrush = new SolidColorBrush(sevColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(18, 7, 18, 7),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{incident.Severity.ToString().ToUpperInvariant()}  •  CONFIDENCE: {incident.Confidence.ToString().ToUpperInvariant()}",
                FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(sevColor)
            }
        };
        DockPanel.SetDock(badge, Dock.Right);
        topRow.Children.Add(badge);
        grid.Children.Add(topRow);

        // Center Content
        var center = new StackPanel { Margin = new Thickness(0, 34, 0, 20) };
        Grid.SetRow(center, 1);
        center.Children.Add(new TextBlock
        {
            Text = PrivacyRedactor.RedactText(incident.Title, redact),
            FontSize = 40, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            TextWrapping = TextWrapping.Wrap
        });
        center.Children.Add(new TextBlock
        {
            Text = PrivacyRedactor.RedactText(incident.PossibleCause, redact),
            FontSize = 19, Margin = new Thickness(0, 10, 0, 28),
            Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
            TextWrapping = TextWrapping.Wrap
        });

        // Metric pills row
        var metrics = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 24) };
        metrics.Children.Add(MakeCardMetric("CPU PEAK", FmtOpt(incident.PeakCpuPercent, "%"), Color.FromRgb(0x60, 0xA5, 0xFA)));
        metrics.Children.Add(MakeCardMetric("RAM PEAK", FmtOpt(incident.PeakRamPercent, "%"), Color.FromRgb(0xA7, 0x8B, 0xFA)));
        metrics.Children.Add(MakeCardMetric("DISK ACTIVE", FmtOpt(incident.PeakDiskActivePercent, "%"), Color.FromRgb(0xFB, 0xBF, 0x24)));
        metrics.Children.Add(MakeCardMetric("DISK LATENCY", FmtOpt(incident.PeakDiskLatencyMs, " ms"), Color.FromRgb(0x34, 0xD3, 0x99)));
        center.Children.Add(metrics);

        // Mini sparkline strip
        var chartBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x17, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2C, 0x36)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 12),
            Height = 140
        };
        var spark = new Controls.TimelineChartControl
        {
            Samples = incident.ReplaySamples,
            HighlightStartUtc = incident.StartedUtc,
            HighlightEndUtc = incident.EndedUtc,
            PeakUtc = incident.PeakUtc,
            CompactMode = true,
            ShowCpu = true,
            ShowDisk = true,
            ShowRam = true,
            ShowGpu = true
        };
        chartBorder.Child = spark;
        center.Children.Add(chartBorder);
        grid.Children.Add(center);

        // Footer
        var footer = new DockPanel();
        Grid.SetRow(footer, 2);
        string topProc = incident.ActiveProcesses.FirstOrDefault()?.Name ?? "Unidentified";
        string footerLeft = redact
            ? $"Captured {incident.StartedUtc.ToLocalTime():MMM d, yyyy HH:mm}  •  Duration {incident.DurationSeconds:F1}s  •  Privacy redacted"
            : $"Captured {incident.StartedUtc.ToLocalTime():MMM d, yyyy HH:mm}  •  Duration {incident.DurationSeconds:F1}s  •  Top: {topProc}";
        footer.Children.Add(new TextBlock
        {
            Text = footerLeft, FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B))
        });
        var tagRight = new TextBlock
        {
            Text = "Offline Diagnostic Card  •  LagLens", FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8B, 0x5C, 0xF6)),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        DockPanel.SetDock(tagRight, Dock.Right);
        footer.Children.Add(tagRight);
        grid.Children.Add(footer);

        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

        var rtb = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static Border MakeCardMetric(string label, string value, Color accent)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)) });
        stack.Children.Add(new TextBlock { Text = value, FontSize = 28, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 6, 0, 0), Foreground = new SolidColorBrush(accent) });

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x17, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2C, 0x36)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 12, 0),
            Child = stack
        };
    }

    private static string FmtOpt(double? v, string unit) =>
        v.HasValue ? v.Value.ToString("F0", CultureInfo.InvariantCulture) + unit : "N/A";
}
