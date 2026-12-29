using System.Globalization;
using System.Text.RegularExpressions;

namespace TimesheetAutofill.Core;

/// <summary>
/// The longer text of a timesheet line. One line holds a whole week, so the text has a part for
/// each day, as in "Mon: planning" and "Tue: testing" on lines of their own.
/// </summary>
public static partial class DayNotes
{
    /// <summary>The size of the field in Business Central.</summary>
    public const int MaxLength = 2048;

    [GeneratedRegex(@"(Mon|Tue|Wed|Thu|Fri|Sat|Sun):")]
    private static partial Regex DayTag();

    [GeneratedRegex(@"(?<day>Mon|Tue|Wed|Thu|Fri|Sat|Sun):(?<text>.*?)(?=(Mon|Tue|Wed|Thu|Fri|Sat|Sun):|$)", RegexOptions.Singleline)]
    private static partial Regex DayPart();

    private static string Tag(DateOnly date) => date.ToString("ddd", CultureInfo.InvariantCulture);

    /// <summary>The part for one day. Text with no days in it counts for every day.</summary>
    public static string On(string? notes, DateOnly date)
    {
        if (notes is null || !DayTag().IsMatch(notes)) return notes?.Trim() ?? "";
        return string.Join(' ', DayPart().Matches(notes).Where(m => m.Groups["day"].Value == Tag(date)).Select(m => m.Groups["text"].Value)).Trim();
    }

    public static bool Mentions(string? notes, DateOnly date, int devOpsId) =>
        Regex.IsMatch(On(notes, date), $@"(?<!\w)#{devOpsId}\b");

    /// <summary>Whether the part for a day names any DevOps task.</summary>
    public static bool HasNumber(string? notes, DateOnly date) => Regex.IsMatch(On(notes, date), @"(?<!\w)#\d+\b");

    /// <summary>
    /// Adds a day without touching what is there. Null when that cannot be done: the day has a part
    /// already, the text is not divided into days, or it would be too long.
    /// </summary>
    public static string? With(string? notes, DateOnly date, string text)
    {
        var part = $"{Tag(date)}: {DayTag().Replace(text, "$1")}";
        if (string.IsNullOrWhiteSpace(notes)) return part;
        if (!DayTag().IsMatch(notes) || On(notes, date) != "") return null;

        var all = $"{notes.TrimEnd()}\n{part}";
        return all.Length <= MaxLength ? all : null;
    }
}
