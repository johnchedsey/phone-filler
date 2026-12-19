using System.Globalization;
using System.Windows.Data;

namespace PhoneFiller.App.ViewModels;

public static class Inverters
{
    /// <summary>Two-way bool inversion, usable as {x:Static vm:Inverters.Bool}.</summary>
    public static IValueConverter Bool { get; } = new InverseBool();

    private sealed class InverseBool : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    }
}
