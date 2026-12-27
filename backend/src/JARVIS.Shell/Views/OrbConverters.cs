using System.Globalization;
using System.Windows.Data;

namespace JARVIS.Shell.Views;

/// <summary>Shows microphone icon when not recording, stop icon when recording.</summary>
[ValueConversion(typeof(bool), typeof(string))]
public sealed class MicIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? "⏹" : "🎤";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Returns Visibility.Visible when bool is true.</summary>
[ValueConversion(typeof(bool), typeof(System.Windows.Visibility))]
public sealed class BoolToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is System.Windows.Visibility.Visible;
}
