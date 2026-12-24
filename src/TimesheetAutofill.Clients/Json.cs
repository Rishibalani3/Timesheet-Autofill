using System.Globalization;
using System.Text.Json;

namespace TimesheetAutofill.Clients;

/// <summary>Reading JSON without depending on the case of its property names.</summary>
internal static class Json
{
    public static JsonElement? Get(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty(name, out var exact)) return exact;

        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;

        return null;
    }

    public static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        Get(root, name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];

    /// <summary>Text or a number as text. Null when missing or blank.</summary>
    public static string? Text(JsonElement root, string name)
    {
        var text = Get(root, name) switch
        {
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    public static decimal? Number(JsonElement root, string name) =>
        decimal.TryParse(Text(root, name), NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number : null;

    /// <summary>A date with no time. Business Central writes an empty date as year 1.</summary>
    public static DateOnly? Date(JsonElement root, string name)
    {
        // Only the date part is read, so a time zone in the text cannot move the day.
        var text = Text(root, name);
        return text is { Length: >= 10 } && DateOnly.TryParseExact(
            text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year > 1
            ? date : null;
    }
}
