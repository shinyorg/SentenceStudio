using System.Globalization;

namespace SentenceStudio.Features.Coach;

public static class CoachConverters
{
    public static IValueConverter Not { get; } = new NotConverter();

    sealed class NotConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    }
}
