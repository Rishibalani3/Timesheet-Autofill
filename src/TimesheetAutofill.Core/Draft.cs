using System.Globalization;

namespace TimesheetAutofill.Core;

/// <summary>One suggestion, with the hours as they stand after any changes by the person.</summary>
public sealed record DraftLine(Suggestion Suggestion, decimal Hours)
{
    public bool IsChanged => Hours != Suggestion.Hours;
}

public sealed record DraftDay(DayReport Report, IReadOnlyList<DraftLine> Lines)
{
    public DateOnly Date => Report.Date;
    public decimal Drafted => Lines.Sum(l => l.Hours);

    /// <summary>What is still missing once the draft is counted. Below zero when it goes over a full day.</summary>
    public decimal Remaining => Report.Gap - Drafted;

    public bool IsChanged => Lines.Count != Report.Suggestions.Count || Lines.Any(l => l.IsChanged);
}

/// <summary>
/// The suggestions a person is correcting. Their value always wins: changing or removing one task
/// never recalculates the others. Every change gives a new draft, so one being shown cannot change.
/// </summary>
public sealed record Draft(Guid Id, Report Report, IReadOnlyList<DraftDay> Days)
{
    public const decimal MaxHours = 24;

    public static Draft From(Report report) =>
        new(Guid.NewGuid(), report, report.Days.Select(Original).ToList());

    public bool IsChanged => Days.Any(d => d.IsChanged);

    /// <summary>
    /// Applies typed hours, keyed by day and DevOps ID. A value that cannot be used is reported and
    /// the hours stay as they were, so one mistake does not lose the other changes.
    /// </summary>
    public (Draft Draft, IReadOnlyList<string> Problems) WithHours(IReadOnlyDictionary<(DateOnly, int), string> typed)
    {
        var problems = new List<string>();

        DraftLine Change(DateOnly date, DraftLine line)
        {
            var id = line.Suggestion.Task.Id;
            if (!typed.TryGetValue((date, id), out var text)) return line;
            if (ParseHours(text) is { } hours) return line with { Hours = hours };

            problems.Add($"#{id} on {date.ToString("d MMMM", CultureInfo.InvariantCulture)}: enter more than 0 and " +
                         $"at most {MaxHours} hours, with up to 2 decimals. To leave the task out, remove it.");
            return line;
        }

        var days = Days.Select(d => d with { Lines = d.Lines.Select(l => Change(d.Date, l)).ToList() }).ToList();
        return (this with { Days = days }, problems);
    }

    public Draft Without(DateOnly date, int taskId) =>
        ChangeDay(date, d => d with { Lines = d.Lines.Where(l => l.Suggestion.Task.Id != taskId).ToList() });

    /// <summary>Puts one day back to what was suggested.</summary>
    public Draft Reset(DateOnly date) => ChangeDay(date, d => Original(d.Report));

    private Draft ChangeDay(DateOnly date, Func<DraftDay, DraftDay> change) =>
        this with { Days = Days.Select(d => d.Date == date ? change(d) : d).ToList() };

    private static DraftDay Original(DayReport day) =>
        new(day, day.Suggestions.Select(s => new DraftLine(s, s.Hours)).ToList());

    private static decimal? ParseHours(string text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
            CultureInfo.InvariantCulture, out var hours)
        && hours is > 0 and <= MaxHours && decimal.Round(hours, 2) == hours
            ? hours : null;
}

/// <summary>The draft for this run of the app. Held in memory only, for the one person using it.</summary>
public sealed class DraftStore
{
    public Draft? Current { get; set; }
}
