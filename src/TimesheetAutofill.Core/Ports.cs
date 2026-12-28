namespace TimesheetAutofill.Core;

/// <summary>What Business Central calls the projects and tasks on some timesheet lines.</summary>
/// <param name="Projects">Names by project number.</param>
public sealed record LineNames(IReadOnlyDictionary<string, string> Projects, IReadOnlyList<BcTask> Tasks);

/// <summary>The timesheet side. Only <see cref="SaveAsync"/> changes anything.</summary>
public interface ITimesheetSource
{
    Task<EmployeeInfo> GetEmployeeAsync(CancellationToken ct);

    /// <summary>Null when the calendar could not be read.</summary>
    Task<IReadOnlySet<DateOnly>?> GetHolidaysAsync(DateOnly from, DateOnly to, CancellationToken ct);

    Task<IReadOnlyList<WeekSheet>> GetWeeksAsync(DateOnly from, DateOnly to, CancellationToken ct);
    Task<IReadOnlyList<SheetLine>> GetLinesAsync(string timesheetNo, CancellationToken ct);

    /// <summary>Null when the names could not be read.</summary>
    Task<LineNames?> GetNamesAsync(IReadOnlyCollection<SheetLine> lines, CancellationToken ct);

    /// <summary>The tasks that were synced from these DevOps tasks.</summary>
    Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> devOpsIds, CancellationToken ct);

    /// <summary>False when the settings do not say where a project keeps the DevOps ID of its epic or feature.</summary>
    bool KnowsProjectLinks { get; }

    /// <summary>The projects linked to these DevOps stories, features or epics.</summary>
    Task<IReadOnlyList<LinkedProject>> GetProjectsAsync(IReadOnlyCollection<int> devOpsIds, CancellationToken ct);

    /// <summary>Every task of these projects that accepts time.</summary>
    Task<IReadOnlyList<BcTask>> GetProjectTasksAsync(IReadOnlyCollection<string> projectNos, CancellationToken ct);

    /// <summary>Why time cannot be saved with these settings. Null when it can.</summary>
    string? CannotSave { get; }

    /// <summary>
    /// Replaces the open lines of a timesheet. An open line that is left out is DELETED, so
    /// <paramref name="openLines"/> must hold all of them. A line number of 0 adds a line.
    /// </summary>
    Task SaveAsync(string timesheetNo, IReadOnlyList<SheetLine> openLines, CancellationToken ct);
}

/// <summary>The evidence side. Read only.</summary>
public interface IActivitySource
{
    /// <summary>The email of the account being used. Null when it cannot be found out.</summary>
    Task<string?> GetAccountEmailAsync(CancellationToken ct);

    Task<DevOpsActivity> GetActivityAsync(
        string email, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct);

    /// <summary>The story, feature and epic above each of these tasks, nearest first.</summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetParentsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);
}
