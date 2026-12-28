namespace TimesheetAutofill.Core;

/// <summary>Which weeks can be opened. A week is named by its Monday.</summary>
public static class Period
{
    public static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    /// <summary>The oldest week that can be opened: the one that has the same day last month.</summary>
    public static DateOnly First(DateOnly today) => Monday(today.AddMonths(-1));

    /// <summary>What is wrong with this week, or null if it can be opened.</summary>
    public static string? Problem(DateOnly week, DateOnly today)
    {
        if (week > Monday(today)) return "Future weeks cannot be opened.";
        if (week < First(today)) return "Weeks more than a month old cannot be opened.";
        return null;
    }
}
