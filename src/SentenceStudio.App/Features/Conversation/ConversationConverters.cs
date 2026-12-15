using System.Globalization;

namespace SentenceStudio.Features.Conversations;

public static class ConversationConverters
{
    /// <summary>True when the value is not null (the voice button needs a running chat).</summary>
    public static IValueConverter IsNotNull { get; } = new NotNullConverter();

    sealed class NotNullConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not null;
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
