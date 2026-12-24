namespace TimesheetAutofill.Core;

public enum LineStatus { Open, Submitted, Approved, Rejected }

/// <summary>Hours already on the timesheet for one line on one date.</summary>
public sealed record DayEntry(DateOnly Date, string ProjectNo, string TaskNo, decimal Hours, LineStatus Status,
    string? Description = null);

/// <summary>One weekly timesheet that exists in Business Central.</summary>
public sealed record WeekSheet(string TimesheetNo, DateOnly Start, DateOnly End);

/// <summary>A Business Central project task, and the DevOps task it was synced from.</summary>
/// <param name="Open">False when its project is closed or blocked, so time cannot be booked.</param>
public sealed record BcTask(
    int DevOpsId, string ProjectNo, string ProjectName, string TaskNo, string TaskName, bool Open = true);

/// <summary>Who the report is for, as recorded in Business Central.</summary>
public sealed record EmployeeInfo(string Number, string? Email, string? TimeZoneId, decimal? WorkingHours);

[Flags]
public enum Evidence { None = 0, TaskUpdate = 1, Commit = 2 }

/// <summary>A DevOps task or bug, and why it counts for a day.</summary>
public sealed record WorkedTask(int Id, string Title, decimal EstimateHours, Evidence Evidence);

/// <summary>Everything read from DevOps, by day in the employee's own time zone.</summary>
public sealed record DevOpsActivity(
    IReadOnlyDictionary<DateOnly, IReadOnlyList<WorkedTask>> ByDay,
    IReadOnlyList<string> Warnings);

public enum DayState
{
    /// <summary>Nothing is missing.</summary>
    Complete,
    Weekend,
    Holiday,
    /// <summary>Hours are missing and may be suggested.</summary>
    Short,
    /// <summary>Hours are missing, but some of the day was submitted, approved or rejected.</summary>
    Locked
}

/// <summary>Estimated hours for one task on one day.</summary>
/// <param name="LoggedElsewhere">Hours the person already has for this task on other days.</param>
public sealed record Suggestion(WorkedTask Task, BcTask Target, decimal Hours, decimal LoggedElsewhere = 0);

/// <summary>A task with evidence that gets no hours, and why.</summary>
public sealed record LeftOut(WorkedTask Task, string Reason, bool AlreadyFilled = false);

public sealed record DayReport(
    DateOnly Date,
    DayState State,
    decimal FullDay,
    decimal Logged,
    bool HasTimesheet,
    IReadOnlyList<DayEntry> Entries,
    IReadOnlyList<Suggestion> Suggestions,
    IReadOnlyList<LeftOut> LeftOut)
{
    public decimal Gap => State is DayState.Short or DayState.Locked ? FullDay - Logged : 0;
    public decimal Suggested => Suggestions.Sum(s => s.Hours);
}

public sealed record Report(
    DateOnly From, DateOnly To, IReadOnlyList<DayReport> Days, IReadOnlyList<string> Warnings,
    EmployeeInfo? Employee = null);

/// <summary>A failure whose message is written for the person using the app.</summary>
public sealed class UserFacingException(string message, Exception? inner = null) : Exception(message, inner);
