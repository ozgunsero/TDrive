using System.Globalization;

namespace TelegramDrive.Mobile.Converters;

/// <summary>
/// Inverts boolean bindings cleanly in compiled XAML templates.
/// </summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : false;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}
