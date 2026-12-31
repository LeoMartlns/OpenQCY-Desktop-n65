using System.Globalization;
using Avalonia.Data.Converters;

namespace OpenQCY_Desktop.Linux.Converters;

public sealed class DoubleToDecimalConverter : IValueConverter
{
    public static readonly DoubleToDecimalConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is double d && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            return (decimal)Math.Round(d, 2);
        }

        return null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is decimal dec)
        {
            return (double)dec;
        }

        return double.NaN;
    }
}
