using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AudioRouter.UI;

/// <summary>Visible when the value is not null. ConverterParameter="Null" flips it (visible only when null).</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool show = value != null;
        if (parameter as string == "Null") show = !show;
        return show ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
