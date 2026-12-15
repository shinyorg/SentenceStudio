using System.Globalization;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>
/// Reads a route's query values case-insensitively: Dashboard and Resources launch the activities with the original's
/// query names (resourceId, skillId, fromPlan...), and a string route's query does not reach [ShellProperty] on its own.
/// </summary>
public static class QueryArgs
{
    public static string? Text(IDictionary<string, object> query, string name)
    {
        var match = query.FirstOrDefault(x => String.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase));
        var value = Convert.ToString(match.Value, CultureInfo.InvariantCulture);
        return String.IsNullOrWhiteSpace(value) ? null : Uri.UnescapeDataString(value);
    }

    public static bool? Bool(IDictionary<string, object> query, string name)
        => Boolean.TryParse(Text(query, name), out var value) ? value : null;

    public static int? Int(IDictionary<string, object> query, string name)
        => Int32.TryParse(Text(query, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}
