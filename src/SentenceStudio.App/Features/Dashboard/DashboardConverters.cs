using System.Globalization;

namespace SentenceStudio.Features.Dashboard;

/// <summary>Converters for the account pages (Dashboard, Profile, Onboarding, Feedback, Diagnostics).</summary>
public static class DashboardConverters
{
    /// <summary>True when the bound string has text: <c>IsVisible="{Binding Error, Converter={x:Static local:DashboardConverters.HasText}}"</c>.</summary>
    public static IValueConverter HasText { get; } = new HasTextConverter();

    sealed class HasTextConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => value is string s && !String.IsNullOrWhiteSpace(s);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
