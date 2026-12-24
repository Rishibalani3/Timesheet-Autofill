namespace TimesheetAutofill.Core;

public static class Period
{
    /// <summary>Monday of last week to yesterday. Today is not finished, so it would always look short.</summary>
    public static (DateOnly From, DateOnly To) Default(DateOnly today)
    {
        var sinceMonday = ((int)today.DayOfWeek + 6) % 7;
        return (today.AddDays(-7 - sinceMonday), today.AddDays(-1));
    }

    /// <summary>What is wrong with these dates, or null if they can be used.</summary>
    public static string? Problem(DateOnly from, DateOnly to, DateOnly today)
    {
        if (to < from) return "The last day is before the first day.";
        if (to > today) return "The period cannot include future dates.";
        if (from < today.AddMonths(-1)) return "The period can start at most one month ago.";
        return null;
    }
}
