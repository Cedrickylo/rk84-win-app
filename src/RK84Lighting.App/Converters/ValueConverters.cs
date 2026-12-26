using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using RK84Lighting.Core.Models;
using MediaColor = System.Windows.Media.Color;

namespace RK84Lighting.App.Converters;

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not Visibility.Visible;
}

public sealed class RgbColorToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is RgbColor rgb)
            return new SolidColorBrush(MediaColor.FromRgb(rgb.R, rgb.G, rgb.B));
        return new SolidColorBrush(MediaColor.FromRgb(0, 120, 212));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var rgb = value is string s ? RgbColor.FromHex(s) : RgbColor.WindowsBlue;
        return new SolidColorBrush(MediaColor.FromRgb(rgb.R, rgb.G, rgb.B));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
