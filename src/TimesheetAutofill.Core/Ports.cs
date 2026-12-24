namespace TimesheetAutofill.Core;

/// <summary>The timesheet side. Read only: this version never writes to a timesheet.</summary>
public interface ITimesheetSource
{
    Task<EmployeeInfo> GetEmployeeAsync(CancellationToken ct);

    /// <summary>Null when the calendar could not be read.</summary>
    Task<IReadOnlySet<DateOnly>?> GetHolidaysAsync(DateOnly from, DateOnly to, CancellationToken ct);

    Task<IReadOnlyList<WeekSheet>> GetWeeksAsync(DateOnly from, DateOnly to, CancellationToken ct);
    Task<IReadOnlyList<DayEntry>> GetEntriesAsync(string timesheetNo, CancellationToken ct);

    /// <summary>The tasks that were synced from these DevOps tasks.</summary>
    Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> devOpsIds, CancellationToken ct);
}

/// <summary>The evidence side. Read only.</summary>
public interface IActivitySource
{
    /// <summary>The email of the account being used. Null when it cannot be found out.</summary>
    Task<string?> GetAccountEmailAsync(CancellationToken ct);

    Task<DevOpsActivity> GetActivityAsync(
        string email, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct);
}
