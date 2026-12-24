using System.Globalization;

namespace TimesheetAutofill.Core;

/// <summary>Everything a report is worked out from. Nothing here is fetched.</summary>
/// <param name="Entries">Includes earlier weeks, to know how much of each task is already logged.</param>
public sealed record ReportInput(
    DateOnly From,
    DateOnly To,
    decimal FullDay,
    IReadOnlySet<DateOnly> Holidays,
    IReadOnlyList<WeekSheet> Weeks,
    IReadOnlyList<DayEntry> Entries,
    IReadOnlyList<BcTask> Tasks,
    DevOpsActivity Activity);

/// <summary>The autofill rules: which days are short, and what could fill them. No network calls.</summary>
public static class ReportBuilder
{
    public static Report Build(ReportInput input)
    {
        var matcher = new TaskMatcher(input.Tasks);
        var days = new List<DayReport>();

        for (var date = input.From; date <= input.To; date = date.AddDays(1))
            days.Add(BuildDay(date, input, matcher));

        return new Report(input.From, input.To, days, input.Activity.Warnings);
    }

    private static DayReport BuildDay(DateOnly date, ReportInput input, TaskMatcher matcher)
    {
        var entries = input.Entries.Where(e => e.Date == date && e.Hours > 0).ToList();
        var logged = entries.Sum(e => e.Hours);
        var hasTimesheet = input.Weeks.Any(w => w.Start <= date && date <= w.End);
        var state = StateOf(date, input, entries, logged);

        var suggestions = new List<Suggestion>();
        var leftOut = new List<LeftOut>();

        if (state == DayState.Short)
            Suggest(input.FullDay - logged, input.Activity.ByDay.GetValueOrDefault(date) ?? [],
                date, input.Entries, matcher, suggestions, leftOut);

        return new DayReport(date, state, input.FullDay, logged, hasTimesheet, entries, suggestions, leftOut);
    }

    private static DayState StateOf(DateOnly date, ReportInput input, List<DayEntry> entries, decimal logged)
    {
        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return DayState.Weekend;
        if (input.Holidays.Contains(date)) return DayState.Holiday;
        if (logged >= input.FullDay) return DayState.Complete;

        // Once any of the day has gone to the approver, its hours are no longer ours to suggest.
        return entries.Any(e => e.Status != LineStatus.Open) ? DayState.Locked : DayState.Short;
    }

    private static void Suggest(
        decimal gap, IReadOnlyList<WorkedTask> worked, DateOnly date, IReadOnlyList<DayEntry> entries, TaskMatcher matcher,
        List<Suggestion> suggestions, List<LeftOut> leftOut)
    {
        var usable = new List<(WorkedTask Task, BcTask Target, decimal Logged)>();

        foreach (var task in worked)
        {
            var (target, problem) = matcher.Find(task);

            if (target is null)
            {
                leftOut.Add(new LeftOut(task, problem!));
                continue;
            }

            var filled = entries.Where(e => e.Hours > 0 && Same(e.ProjectNo, target.ProjectNo) && Same(e.TaskNo, target.TaskNo)).ToList();
            var logged = filled.Sum(e => e.Hours);

            // Work often takes several days, so hours on another day do not rule a task out by
            // themselves. It counts as filled once they reach its estimate.
            if (filled.Any(e => e.Date == date))
                leftOut.Add(new LeftOut(task, "Already on your timesheet for this day.", AlreadyFilled: true));
            else if (task.EstimateHours > 0 && logged >= task.EstimateHours)
                leftOut.Add(new LeftOut(task, $"Already filled: {Number(logged)}h logged on other days, and its estimate is {Number(task.EstimateHours)}h.", AlreadyFilled: true));
            else
                usable.Add((task, target, logged));
        }

        // Tasks are left out before sharing, so their part goes to the others instead of being lost.
        var shares = HourSplitter.Split(gap, usable.Select(u => u.Task.EstimateHours).ToList());

        for (var i = 0; i < usable.Count; i++)
        {
            if (shares[i] > 0)
                suggestions.Add(new Suggestion(usable[i].Task, usable[i].Target, shares[i], usable[i].Logged));
            else
                leftOut.Add(new LeftOut(usable[i].Task, "Its share of the missing time rounds to zero."));
        }
    }

    private static string Number(decimal hours) => hours.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool Same(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
