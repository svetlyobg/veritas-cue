using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using VeritasCue.Core.Models;

namespace VeritasCue.App.Converters;

public sealed class CueCategoryToBrushConverter : IValueConverter
{
    public static SolidColorBrush GetBrush(CueCategory category)
    {
        string hex = GetHex(category);
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static string GetHex(CueCategory category) => category switch
    {
        CueCategory.VocalPitch or CueCategory.VocalEnergy => "#FF8C42",
        CueCategory.Pause or CueCategory.ResponseLatency => "#4EA8DE",
        CueCategory.SpeechRate => "#48BFE3",
        CueCategory.Blink or CueCategory.Gaze or CueCategory.HeadMovement => "#B5179E",
        CueCategory.Hedging or CueCategory.Evasive or CueCategory.Deflection or CueCategory.PronounShift or CueCategory.TenseShift or CueCategory.Filler => "#F9C74F",
        CueCategory.Contradiction => "#F94144",
        _ => "#8892A0",
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is CueCategory cat ? GetBrush(cat) : Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                brush.Freeze();
                return brush;
            }
            catch
            {
                // Ignore invalid hex strings.
            }
        }

        return Brushes.Transparent;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SecondsToTimestampConverter : IValueConverter
{
    public static string Format(double seconds)
    {
        double clamped = Math.Max(0.0, seconds);
        int totalTenths = (int)Math.Round(clamped * 10.0, MidpointRounding.AwayFromZero);
        int minutes = totalTenths / 600;
        int rem = totalTenths % 600;
        int secs = rem / 10;
        int tenths = rem % 10;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}.{tenths:0}");
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            double d => Format(d),
            TimeSpan ts => Format(ts.TotalSeconds),
            _ => "00:00.0",
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not bool b || !b;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not bool b || !b;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasValue = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            int n => n > 0,
            _ => true,
        };
        if (Invert)
        {
            hasValue = !hasValue;
        }

        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
