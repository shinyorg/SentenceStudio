using System.Globalization;

namespace SentenceStudio.Features.Onboarding;

public static class OnboardingConverters
{
    /// <summary>Negates a bool.</summary>
    public static IValueConverter Not { get; } = new NotConverter();

    sealed class NotConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    }
}
