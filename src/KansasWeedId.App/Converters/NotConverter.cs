using System.Globalization;

namespace KansasWeedId.App.Converters;

/// <summary>Turns true into false and false into true, for showing one thing when another is hidden.</summary>
public sealed class NotConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}
