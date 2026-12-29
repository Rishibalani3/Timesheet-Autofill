using System.Globalization;

namespace TimesheetAutofill.Core;

/// <summary>Everything a week is worked out from. Nothing here is fetched.</summary>
/// <param name="Lines">Includes earlier weeks, to know how much of each task is already logged.</param>
public sealed record ReportInput(
    DateOnly Start,
    DateOnly Today,
    decimal FullDay,
    IReadOnlySet<DateOnly> Holidays,
    IReadOnlyList<WeekSheet> Sheets,
    IReadOnlyList<SheetLine> Lines,
    LineNames? Names,
    IReadOnlyList<BcTask> Tasks,
    DevOpsActivity Activity,
    ParentLinks? Parents = null,
    IReadOnlyList<BcTask>? Choices = null);

/// <summary>Works out one week: its days, its lines, and the tasks that could fill it. No network calls.</summary>
public static class ReportBuilder
{
    public static WeekReport Build(ReportInput input)
    {
        var dates = Enumerable.Range(0, 7).Select(input.Start.AddDays).ToList();
        var (offers, leftOut) = Sort(input);

        return new WeekReport(
            input.Start,
            dates.Select(d => DayOf(d, input)).ToList(),
            LinesOf(input.Start, input.Sheets, input.Lines).Select(l => Named(l, input.Names)).ToList(),
            offers, leftOut,
            dates.All(d => input.Sheets.Any(s => s.Start <= d && d <= s.End)),
            input.Activity.Warnings)
        {
            Choices = Ranked(input),
            Past = input.Lines,
            Sheets = input.Sheets.Where(s => s.Start <= dates[^1] && s.End >= dates[0])
                .Select(s => new SheetContent(s, input.Lines.Where(l => l.TimesheetNo == s.TimesheetNo).ToList())).ToList()
        };
    }

    /// <summary>The lines to show for a week: those with hours in it, and empty ones on its timesheet.</summary>
    public static IEnumerable<SheetLine> LinesOf(DateOnly start, IReadOnlyList<WeekSheet> sheets, IReadOnlyList<SheetLine> lines)
    {
        var own = sheets.Where(s => s.Start <= start && start <= s.End).Select(s => s.TimesheetNo).ToHashSet();
        return lines.Where(l =>
            l.Hours.Any(h => h.Value != 0 && h.Key >= start && h.Key < start.AddDays(7))
            || own.Contains(l.TimesheetNo) && l.Hours.Values.All(h => h == 0));
    }

    /// <summary>The tasks with the latest hours come first, because they are the likeliest choice.</summary>
    private static List<BcTask> Ranked(ReportInput input) => (input.Choices ?? []).Where(t => t.Open)
        .DistinctBy(t => t.Key, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(t => input.Lines.Where(l => l.IsFor(t)).SelectMany(l => l.Hours)
            .Where(h => h.Value > 0).Select(h => h.Key).DefaultIfEmpty().Max())
        .ThenBy(t => t.ProjectName).ThenBy(t => t.TaskNo).ToList();

    private static WeekDay DayOf(DateOnly date, ReportInput input)
    {
        var that = input.Lines.Where(l => l.On(date) > 0).ToList();
        var state = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? DayState.Weekend
            : input.Holidays.Contains(date) ? DayState.Holiday
            : date > input.Today ? DayState.Later : DayState.Working;

        return new WeekDay(date, state, input.FullDay, that.Sum(l => l.On(date)), that.Any(l => l.Status != LineStatus.Open));
    }

    private static NamedLine Named(SheetLine line, LineNames? names)
    {
        var project = line.ProjectNo.Trim() == "" ? "Leave or other time"
            : names?.Projects.GetValueOrDefault(line.ProjectNo) ?? line.ProjectNo;
        var task = names?.Tasks.FirstOrDefault(line.IsFor)?.TaskName;
        return new NamedLine(line, project, string.IsNullOrWhiteSpace(task) ? line.TaskNo.Trim() is "" ? null : line.TaskNo : task);
    }

    private static (List<Offer>, List<LeftOut>) Sort(ReportInput input)
    {
        var matcher = new TaskMatcher(input.Tasks, input.Parents);
        var choices = Ranked(input);
        var offers = new List<Offer>();
        var leftOut = new List<LeftOut>();

        var worked = input.Activity.ByDay
            .SelectMany(d => d.Value.Select(t => (Date: d.Key, Task: t)))
            .GroupBy(w => w.Task.Id)
            .Select(g => (Task: g.First().Task, Days: g.ToDictionary(w => w.Date, w => w.Task.Evidence),
                Completed: g.Where(w => w.Task.CompletedThatDay > 0).ToDictionary(w => w.Date, w => w.Task.CompletedThatDay)))
            .OrderByDescending(w => w.Days.Keys.Any(d => d >= input.Start))
            .ThenBy(w => w.Days.Keys.Where(d => d >= input.Start).DefaultIfEmpty(w.Days.Keys.Max()).Min())
            .ThenBy(w => w.Task.Id);
        var assigned = input.Activity.Assigned.OrderBy(t => t.Id).Select(t => (Task: t, Days: new Dictionary<DateOnly, Evidence>(), Completed: new Dictionary<DateOnly, decimal>()));

        foreach (var (task, days, completed) in worked.Concat(assigned))
        {
            var (target, project, problem) = matcher.Find(task);
            BcTask? suggested = null;
            if (target is null && project is not null)
            {
                var own = choices.Where(c => string.Equals(c.ProjectNo, project.ProjectNo, StringComparison.OrdinalIgnoreCase)).ToList();
                var named = own.Where(c => SameName(c.TaskName, task.Title)).Take(2).ToList();
                if (named.Count == 1)
                    (target, problem) = (named[0], $"Found by its name in {project.ProjectName}, the project of its DevOps parent.");
                else
                    suggested = own.Count == 1 ? own[0] : own.FirstOrDefault(c => input.Lines.Any(l => l.IsFor(c) && l.Hours.Values.Any(h => h > 0)));
            }

            var offer = new Offer(task, target, 0, days) { Project = project, Problem = problem, Completed = completed, Suggested = suggested };

            var logged = input.Lines.SelectMany(l => l.Hours.Keys.Where(d => l.IsFor(offer, d)).Select(d => (Line: l, Date: d))).ToList();
            var before = target is not null || logged.Count == 0 ? null
                : input.Choices?.FirstOrDefault(logged.MaxBy(x => x.Date).Line.IsFor);
            offer = offer with { Logged = logged.Sum(x => x.Line.On(x.Date)), Before = before };

            // Work often takes several days, so some hours do not rule a task out. It is filled
            // once they reach its completed hours, or its estimate when it has none.
            if (task.Goal > 0 && offer.Logged >= task.Goal)
                leftOut.Add(new LeftOut(task, $"Already filled: {Number(offer.Logged)}h logged of {Number(task.Goal)}h {(task.CompletedHours > 0 ? "completed" : "estimated")}."));
            else
                offers.Add(offer);
        }

        return (offers, leftOut);
    }

    /// <summary>Business Central keeps only the first 100 characters of a title.</summary>
    private static bool SameName(string name, string title)
    {
        static string Plain(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var (a, b) = (Plain(name), Plain(title));
        return a != "" && (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || name.Trim().Length >= 99 && b.StartsWith(a, StringComparison.OrdinalIgnoreCase));
    }

    private static string Number(decimal hours) => hours.ToString("0.##", CultureInfo.InvariantCulture);
}
