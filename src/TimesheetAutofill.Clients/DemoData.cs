using TimesheetAutofill.Core;

namespace TimesheetAutofill.Clients;

/// <summary>
/// Made-up data for trying the app with no accounts (DEMO_MODE=true). Covers last week, one
/// situation per day. Nothing here connects to anything.
/// </summary>
public sealed class DemoData(TimeProvider clock) : ITimesheetSource, IActivitySource
{
    private const string Email = "demo@example.com";

    private DateOnly Monday => Period.Default(DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime)).From;

    public Task<EmployeeInfo> GetEmployeeAsync(CancellationToken ct) =>
        Task.FromResult(new EmployeeInfo("DEMO", Email, "UTC", 8));

    public Task<string?> GetAccountEmailAsync(CancellationToken ct) => Task.FromResult<string?>(Email);

    /// <summary>Friday is the holiday. The calendar's other date keeps the year from looking unread.</summary>
    public Task<IReadOnlySet<DateOnly>?> GetHolidaysAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<DateOnly>?>(new HashSet<DateOnly>
        {
            Monday.AddDays(4), new(Monday.Year, 1, 1), new(Monday.AddDays(14).Year, 1, 1)
        });

    public Task<IReadOnlyList<WeekSheet>> GetWeeksAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WeekSheet>>(
        [
            new("DEMO-0", Monday.AddDays(-7), Monday.AddDays(-1)),
            new("DEMO-1", Monday, Monday.AddDays(6)),
            new("DEMO-2", Monday.AddDays(7), Monday.AddDays(13))
        ]);

    public Task<IReadOnlyList<DayEntry>> GetEntriesAsync(string timesheetNo, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DayEntry>>(timesheetNo switch
        {
            "DEMO-0" =>
            [
                new(Monday.AddDays(-4), "P200", "2010", 2, LineStatus.Approved, "Add barcode scan"),
                new(Monday.AddDays(-4), "P200", "2020", 4, LineStatus.Approved, "Import stock list")
            ],
            "DEMO-1" =>
            [
                new(Monday.AddDays(1), "P100", "1010", 3, LineStatus.Open, "Build order page"),
                new(Monday.AddDays(2), "P100", "1030", 6, LineStatus.Submitted, "Sprint planning")
            ],
            _ => []
        });

    public Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> devOpsIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BcTask>>(
        [
            new(101, "P100", "Customer portal", "1010", "Build order page"),
            new(102, "P100", "Customer portal", "1020", "Fix invoice total"),
            new(103, "P200", "Warehouse app", "2010", "Add barcode scan"),
            new(105, "P200", "Warehouse app", "2020", "Import stock list")
        ]);

    public Task<DevOpsActivity> GetActivityAsync(
        string email, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var order = new WorkedTask(101, "Build order page", 12, Evidence.TaskUpdate | Evidence.Commit);
        var invoice = new WorkedTask(102, "Fix invoice total", 4, Evidence.TaskUpdate);
        var barcode = new WorkedTask(103, "Add barcode scan", 6, Evidence.Commit);
        var stock = new WorkedTask(105, "Import stock list", 4, Evidence.TaskUpdate);
        var unsynced = new WorkedTask(104, "Try new report layout", 2, Evidence.TaskUpdate);

        return Task.FromResult(new DevOpsActivity(new Dictionary<DateOnly, IReadOnlyList<WorkedTask>>
        {
            [Monday] = [order, invoice],
            [Monday.AddDays(1)] = [order, barcode, unsynced, stock],
            [Monday.AddDays(2)] = [invoice]
        }, []));
    }
}
