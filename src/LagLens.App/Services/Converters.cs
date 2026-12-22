using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using LagLens.Core.Models;

namespace LagLens.App.Services;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool b = value is true;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasVal = value is not null && (value is not string s || !string.IsNullOrEmpty(s));
        if (Invert) hasVal = !hasVal;
        return hasVal ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SeverityToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var sev = value is IncidentSeverity s ? s : IncidentSeverity.Info;
        return sev switch
        {
            IncidentSeverity.Critical or IncidentSeverity.High => new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
            IncidentSeverity.Medium => new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)),
            IncidentSeverity.Low => new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA)),
            _ => new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ImprovementToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            true => new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
            false => new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
            _ => new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EnumToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is not null && string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && parameter is not null ? Enum.Parse(targetType, parameter.ToString()!) : Binding.DoNothing;
}

public static class FormatHelpers
{
    public static string Pct(double? v, string fmt = "F0") => v.HasValue ? $"{v.Value.ToString(fmt, CultureInfo.InvariantCulture)}%" : "—";
    public static string Ms(double? v) => v.HasValue ? $"{v.Value:F1} ms" : "—";
    public static string BytesToGb(long? b) => b.HasValue ? $"{b.Value / 1_073_741_824.0:F1} GB" : "—";
    public static string BytesToMb(long? b) => b.HasValue ? $"{b.Value / 1_048_576.0:F0} MB" : "—";
    public static string BytesPerSecToMb(double? bps) => bps.HasValue ? $"{bps.Value / 1_048_576.0:F1} MB/s" : "—";
    public static string BytesPerSecToMbps(double? bps) => bps.HasValue ? $"{bps.Value * 8.0 / 1_000_000.0:F1} Mbps" : "—";
    public static string Ago(DateTime utc)
    {
        double sec = Math.Max(0, (DateTime.UtcNow - utc).TotalSeconds);
        if (sec < 60) return $"{sec:F0}s ago";
        if (sec < 3600) return $"{sec / 60.0:F0}m ago";
        if (sec < 86400) return $"{sec / 3600.0:F1}h ago";
        return utc.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture);
    }
}
