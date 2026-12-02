using System.Globalization;
using System.Windows;
using System.Windows.Data;
using WtSynth.Core;

namespace WtSynth.Gui.Localization;

public sealed class LocalizedFormatConverter : IMultiValueConverter
{
    public static LocalizedFormatConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values == null || values.Length == 0) return "";
        if (values[0] is not string format || ReferenceEquals(values[0], DependencyProperty.UnsetValue))
            return "";
        if (values.Length == 1) return format;

        object?[] args = new object?[values.Length - 1];
        for (int i = 1; i < values.Length; i++)
            args[i - 1] = ReferenceEquals(values[i], DependencyProperty.UnsetValue) ? "" : values[i];

        try
        {
            return string.Format(WtSynthLocalization.CurrentCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
