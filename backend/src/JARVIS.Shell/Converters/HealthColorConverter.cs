using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace JARVIS.Shell.Converters;

/// <summary>
/// Converts health percentage values to color brushes based on thresholds.
/// Green: 0-60%, Yellow: 60-80%, Orange: 80-90%, Red: 90-100%
/// </summary>
public sealed class HealthColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double percentage)
            return new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)); // Gray for invalid

        return percentage switch
        {
            < 60 => new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)),  // Green
            < 80 => new SolidColorBrush(Color.FromRgb(0xFF, 0xD7, 0x00)),  // Yellow
            < 90 => new SolidColorBrush(Color.FromRgb(0xFF, 0x8C, 0x00)),  // Orange
            _ => new SolidColorBrush(Color.FromRgb(0xFF, 0x4A, 0x4A))      // Red
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converts battery percentage to color (inverted logic - lower is worse).
/// Green: 60-100%, Yellow: 40-60%, Orange: 20-40%, Red: 0-20%
/// </summary>
public sealed class BatteryColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not int percentage)
            return new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)); // Gray for invalid

        return percentage switch
        {
            >= 60 => new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)), // Green
            >= 40 => new SolidColorBrush(Color.FromRgb(0xFF, 0xD7, 0x00)), // Yellow
            >= 20 => new SolidColorBrush(Color.FromRgb(0xFF, 0x8C, 0x00)), // Orange
            _ => new SolidColorBrush(Color.FromRgb(0xFF, 0x4A, 0x4A))      // Red
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converts command status to color brush.
/// Success: Green, Error: Red, Pending: Yellow
/// </summary>
public sealed class StatusColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string status)
            return new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)); // Gray for unknown

        return status.ToLowerInvariant() switch
        {
            "success" => new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)), // Green
            "error" or "failed" => new SolidColorBrush(Color.FromRgb(0xFF, 0x4A, 0x4A)), // Red
            "pending" or "running" => new SolidColorBrush(Color.FromRgb(0xFF, 0xD7, 0x00)), // Yellow
            _ => new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)) // Light gray
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
