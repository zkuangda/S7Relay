using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.UI.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool b = value is true;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InvertBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

public sealed class TagQualityToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is TagQuality q
            ? q switch
            {
                TagQuality.Good => new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 124, 16)),
                TagQuality.Bad => new SolidColorBrush(System.Windows.Media.Color.FromRgb(196, 43, 28)),
                TagQuality.Disconnected => new SolidColorBrush(System.Windows.Media.Color.FromRgb(196, 43, 28)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(118, 118, 118))
            }
            : System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ForwarderStatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is ForwarderStatus s
            ? s switch
            {
                ForwarderStatus.Running => new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 124, 16)),
                ForwarderStatus.Starting => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 120, 212)),
                ForwarderStatus.Error => new SolidColorBrush(System.Windows.Media.Color.FromRgb(196, 43, 28)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(118, 118, 118))
            }
            : System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PlcStateToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is PlcConnectionState s
            ? s switch
            {
                PlcConnectionState.Connected => new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 124, 16)),
                PlcConnectionState.Connecting or PlcConnectionState.Reconnecting => new SolidColorBrush(System.Windows.Media.Color.FromRgb(202, 80, 16)),
                PlcConnectionState.Error => new SolidColorBrush(System.Windows.Media.Color.FromRgb(196, 43, 28)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(118, 118, 118))
            }
            : System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class LogLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is AppLogLevel l
            ? l switch
            {
                AppLogLevel.Error => new SolidColorBrush(System.Windows.Media.Color.FromRgb(196, 43, 28)),
                AppLogLevel.Warning => new SolidColorBrush(System.Windows.Media.Color.FromRgb(202, 80, 16)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 120, 212))
            }
            : System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public enum StatusPillLevel
{
    Idle,
    Running,
    Error
}

public sealed class StatusPillToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool isBackground = string.Equals(parameter as string, "bg", StringComparison.OrdinalIgnoreCase);

        if (value is StatusPillLevel level)
        {
            if (isBackground)
            {
                return level switch
                {
                    StatusPillLevel.Running => new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 46, 160, 67)),
                    StatusPillLevel.Error => new SolidColorBrush(System.Windows.Media.Color.FromArgb(45, 229, 83, 75)),
                    _ => new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 136, 136, 136))
                };
            }

            return level switch
            {
                StatusPillLevel.Running => new SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 160, 67)),
                StatusPillLevel.Error => new SolidColorBrush(System.Windows.Media.Color.FromRgb(229, 83, 75)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(140, 140, 140))
            };
        }

        return System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
