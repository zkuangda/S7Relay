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

internal static class FrozenBrushes
{
    public static readonly SolidColorBrush Green = Freeze(255, 16, 124, 16);
    public static readonly SolidColorBrush Red = Freeze(255, 196, 43, 28);
    public static readonly SolidColorBrush Gray = Freeze(255, 118, 118, 118);
    public static readonly SolidColorBrush Blue = Freeze(255, 0, 120, 212);
    public static readonly SolidColorBrush Orange = Freeze(255, 202, 80, 16);

    public static readonly SolidColorBrush PillRunBg = Freeze(40, 46, 160, 67);
    public static readonly SolidColorBrush PillErrBg = Freeze(45, 229, 83, 75);
    public static readonly SolidColorBrush PillIdleBg = Freeze(20, 136, 136, 136);
    public static readonly SolidColorBrush PillRunFg = Freeze(255, 46, 160, 67);
    public static readonly SolidColorBrush PillErrFg = Freeze(255, 229, 83, 75);
    public static readonly SolidColorBrush PillIdleFg = Freeze(255, 140, 140, 140);

    private static SolidColorBrush Freeze(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class TagQualityToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is TagQuality q
            ? q switch
            {
                TagQuality.Good => FrozenBrushes.Green,
                TagQuality.Bad => FrozenBrushes.Red,
                TagQuality.Disconnected => FrozenBrushes.Red,
                _ => FrozenBrushes.Gray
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
                ForwarderStatus.Running => FrozenBrushes.Green,
                ForwarderStatus.Starting => FrozenBrushes.Blue,
                ForwarderStatus.Error => FrozenBrushes.Red,
                _ => FrozenBrushes.Gray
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
                PlcConnectionState.Connected => FrozenBrushes.Green,
                PlcConnectionState.Connecting or PlcConnectionState.Reconnecting => FrozenBrushes.Orange,
                PlcConnectionState.Error => FrozenBrushes.Red,
                _ => FrozenBrushes.Gray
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
                AppLogLevel.Error => FrozenBrushes.Red,
                AppLogLevel.Warning => FrozenBrushes.Orange,
                _ => FrozenBrushes.Blue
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
                    StatusPillLevel.Running => FrozenBrushes.PillRunBg,
                    StatusPillLevel.Error => FrozenBrushes.PillErrBg,
                    _ => FrozenBrushes.PillIdleBg
                };
            }

            return level switch
            {
                StatusPillLevel.Running => FrozenBrushes.PillRunFg,
                StatusPillLevel.Error => FrozenBrushes.PillErrFg,
                _ => FrozenBrushes.PillIdleFg
            };
        }

        return System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
