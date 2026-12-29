namespace TimesheetAutofill.Core;

public enum LineStatus { Open, Submitted, Approved, Rejected }

/// <summary>One weekly timesheet that exists in Business Central.</summary>
public sealed record WeekSheet(string TimesheetNo, DateOnly Start, DateOnly End);

/// <summary>One line of a timesheet, with its hours by date. Leave has no project or task.</summary>
public sealed record SheetLine(
    string TimesheetNo, string ProjectNo, string TaskNo, string? Description, LineStatus Status,
    IReadOnlyDictionary<DateOnly, decimal> Hours)
{
    /// <summary>What Business Central calls a line for project work.</summary>
    public const string ProjectType = "Project";

    /// <summary>0 for a line that is not in Business Central yet.</summary>
    public int LineNo { get; init; }

    /// <summary>Project, Absence and so on. Null when the settings do not name the field.</summary>
    public string? Type { get; init; }

    /// <summary>The longer text, with a part for each day. See <see cref="DayNotes"/>.</summary>
    public string? Notes { get; init; }

    public string? AbsenceCode { get; init; }

    public decimal On(DateOnly date) => Hours.GetValueOrDefault(date);

    public bool IsFor(BcTask task) => Same(ProjectNo, task.ProjectNo) && Same(TaskNo, task.TaskNo);

    /// <summary>Whether its hours on a day were logged for this task.</summary>
    public bool IsFor(Offer offer, DateOnly date) => On(date) > 0 && (offer.Regular
        // Several regular tasks, and much other work, can share one project task. Only the text tells them apart.
        ? offer.Target is { } shared && IsFor(shared) && Same(DayNotes.On(Notes, date), offer.Task.Title)
        : offer.Target is { } target && IsFor(target) || DayNotes.Mentions(Notes, date, offer.Task.Id));

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A Business Central project task, and the DevOps task it was synced from.</summary>
/// <param name="DevOpsId">0 when it did not come from DevOps.</param>
/// <param name="Open">False when its project is closed or blocked, so time cannot be booked.</param>
public sealed record BcTask(
    int DevOpsId, string ProjectNo, string ProjectName, string TaskNo, string TaskName, bool Open = true)
{
    /// <summary>Tells it apart from every other task, in a form.</summary>
    public string Key => $"{ProjectNo}|{TaskNo}";
}

/// <summary>A Business Central project that a DevOps story, feature or epic is linked to.</summary>
public sealed record LinkedProject(int DevOpsId, string ProjectNo, string ProjectName);

/// <summary>Who the timesheet belongs to, as recorded in Business Central.</summary>
public sealed record EmployeeInfo(string Number, string? Email, string? TimeZoneId, decimal? WorkingHours);

[Flags]
public enum Evidence { None = 0, TaskUpdate = 1, Commit = 2 }

/// <summary>A DevOps task or bug.</summary>
/// <param name="Evidence">Why it counts for a day. None when it is only assigned to the person.</param>
public sealed record WorkedTask(int Id, string Title, decimal EstimateHours, Evidence Evidence)
{
    /// <summary>The completed hours written on the task. 0 when it has none.</summary>
    public decimal CompletedHours { get; init; }

    /// <summary>How much of that the person added on the day it is listed under.</summary>
    public decimal CompletedThatDay { get; init; }

    /// <summary>The hours the timesheet should have for it: what was really done, or else the estimate. 0 when neither is known.</summary>
    public decimal Goal => CompletedHours > 0 ? CompletedHours : EstimateHours;
}

/// <summary>Everything read from DevOps, by day in the employee's own time zone.</summary>
/// <param name="Assigned">Tasks assigned to the person that are unfinished or changed lately, with no work by them found.</param>
public sealed record DevOpsActivity(
    IReadOnlyDictionary<DateOnly, IReadOnlyList<WorkedTask>> ByDay,
    IReadOnlyList<WorkedTask> Assigned,
    IReadOnlyList<string> Warnings);

public enum DayState
{
    Working,
    Weekend,
    Holiday,
    /// <summary>A working day that has not come yet.</summary>
    Later
}

/// <param name="Logged">Hours already on the timesheet.</param>
/// <param name="PartlySent">Some of its hours were submitted, approved or rejected.</param>
public sealed record WeekDay(DateOnly Date, DayState State, decimal FullDay, decimal Logged, bool PartlySent)
{
    /// <summary>The hours this day should have. None on a weekend or holiday.</summary>
    public decimal Target => State is DayState.Working or DayState.Later ? FullDay : 0;
}

/// <summary>A line as shown to the person.</summary>
public sealed record NamedLine(SheetLine Line, string Project, string? Task);

/// <summary>A DevOps task or regular task that can be put on the timesheet.</summary>
/// <param name="Target">Where its time belongs. Null when the person has to choose.</param>
/// <param name="Logged">Hours already on any timesheet for this task.</param>
/// <param name="Worked">The days the person worked on it, and how that is known.</param>
public sealed record Offer(
    WorkedTask Task, BcTask? Target, decimal Logged, IReadOnlyDictionary<DateOnly, Evidence> Worked)
{
    /// <summary>The completed hours the person added to it, by day.</summary>
    public IReadOnlyDictionary<DateOnly, decimal> Completed { get; init; } = new Dictionary<DateOnly, decimal>();

    /// <summary>True for a task from the person's own list, which is not in DevOps.</summary>
    public bool Regular { get; init; }

    /// <summary>The hours a regular task had the last time. Null when it was not found.</summary>
    public decimal? Usual { get; init; }

    /// <summary>Why there is no target, or how it was found when not by its DevOps ID.</summary>
    public string? Problem { get; init; }

    /// <summary>The project its DevOps parents lead to, when there is no target.</summary>
    public LinkedProject? Project { get; init; }

    /// <summary>
    /// The likeliest task of its own project, when there is no target: the only one there, or the one
    /// the person logged time on last.
    /// </summary>
    public BcTask? Suggested { get; init; }

    /// <summary>Where earlier time for it was logged, when there is no target.</summary>
    public BcTask? Before { get; init; }
}

/// <summary>A weekly timesheet with everything on it, as read.</summary>
public sealed record SheetContent(WeekSheet Sheet, IReadOnlyList<SheetLine> Lines);

/// <summary>A task that is not offered, and why.</summary>
public sealed record LeftOut(WorkedTask Task, string Reason);

/// <summary>One week, from Monday to Sunday.</summary>
/// <param name="HasTimesheet">False when Business Central has no timesheet for part of the week.</param>
public sealed record WeekReport(
    DateOnly Start, IReadOnlyList<WeekDay> Days, IReadOnlyList<NamedLine> Lines,
    IReadOnlyList<Offer> Offers, IReadOnlyList<LeftOut> LeftOut, bool HasTimesheet, IReadOnlyList<string> Warnings)
{
    /// <summary>The project tasks a person can choose from, those used lately first.</summary>
    public IReadOnlyList<BcTask> Choices { get; init; } = [];

    /// <summary>The timesheets that cover the week, to notice later whether they were changed.</summary>
    public IReadOnlyList<SheetContent> Sheets { get; init; } = [];

    /// <summary>All lines that were read, with those of earlier weeks.</summary>
    public IReadOnlyList<SheetLine> Past { get; init; } = [];

    /// <summary>The person's regular tasks that time can be booked on.</summary>
    public IReadOnlyList<Offer> Regular { get; private init; } = [];

    /// <summary>Those that are not among the open project tasks.</summary>
    public IReadOnlyList<RegularTask> Unknown { get; private init; } = [];

    /// <summary>The same week with another list of regular tasks. Nothing is read again.</summary>
    public WeekReport With(IEnumerable<RegularTask> regular)
    {
        var all = regular.Select(r => (Task: r, Target: Choices.FirstOrDefault(c =>
            Same(c.ProjectNo, r.ProjectNo) && Same(c.TaskNo, r.TaskNo)))).ToList();
        var shared = all.Where(r => r.Target is not null).Select(r => r.Target!).ToHashSet();
        return this with
        {
            Offers = Offers.Select(o => o.Suggested is { } last && shared.Contains(last) ? o with { Suggested = Suggest(last.ProjectNo, shared) } : o).ToList(),
            Regular = all.Where(r => r.Target is not null).Select(r =>
            {
                var offer = new Offer(new WorkedTask(r.Task.Id, r.Task.Name, 0, Evidence.None), r.Target, 0,
                    new Dictionary<DateOnly, Evidence>()) { Regular = true };
                return offer with
                {
                    // The same text says most. Without it, the project task is the best clue.
                    Usual = Past.Where(l => l.IsFor(r.Target!)).SelectMany(l => l.Hours.Where(h => h.Value > 0)
                            .Select(h => (Named: l.IsFor(offer, h.Key), Date: h.Key, Hours: h.Value)))
                        .OrderByDescending(h => h.Named).ThenByDescending(h => h.Date).Select(h => (decimal?)h.Hours).FirstOrDefault()
                };
            }).ToList(),
            Unknown = all.Where(r => r.Target is null).Select(r => r.Task).ToList()
        };
    }

    /// <summary>
    /// The likeliest project task for DevOps work, when the one used last is also for regular tasks. A
    /// break must not decide where development goes. Null when only the person can tell.
    /// </summary>
    private BcTask? Suggest(string project, HashSet<BcTask> shared)
    {
        var used = Choices.Where(c => Same(c.ProjectNo, project)).Select(c => (Task: c, Hours: Past.Where(l => l.IsFor(c))
            .SelectMany(l => l.Hours.Where(h => h.Value > 0).Select(h => (Date: h.Key, DevOps: DayNotes.HasNumber(l.Notes, h.Key)))).ToList())).ToList();
        return used.Where(u => u.Hours.Any(h => h.DevOps)).OrderByDescending(u => u.Hours.Where(h => h.DevOps).Max(h => h.Date)).FirstOrDefault().Task
            ?? used.FirstOrDefault(u => u.Hours.Count > 0 && !shared.Contains(u.Task)).Task;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A failure whose message is written for the person using the app.</summary>
public sealed class UserFacingException(string message, Exception? inner = null) : Exception(message, inner);
