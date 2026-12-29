using TimesheetAutofill.Core;

namespace TimesheetAutofill.Clients;

/// <summary>
/// Made-up data for trying the app with no accounts (DEMO_MODE=true). Covers last week and the
/// days of this week so far. Nothing here connects to anything, and what is saved is gone when the app closes.
/// </summary>
public sealed class DemoData(TimeProvider clock) : ITimesheetSource, IActivitySource
{
    private const string Email = "demo@example.com";

    private static readonly BcTask[] Tasks =
    [
        new(0, "P100", "Harbour Portal", "1000", "Meetings"),
        new(0, "P100", "Harbour Portal", "1001", "Break"),
        new(0, "P100", "Harbour Portal", "1005", "Development"),
        new(2391, "P100", "Harbour Portal", "1010", "Reset password by email"),
        new(2425, "P100", "Harbour Portal", "1020", "Speed up the order search"),
        new(2431, "P100", "Harbour Portal", "1030", "Fix wrong tax on returns"),
        new(2440, "P100", "Harbour Portal", "1040", "Review the delivery screen"),
        new(2402, "P200", "Northwind Stock", "2010", "Import count sheets"),
        new(2417, "P200", "Northwind Stock", "2020", "Show count differences"),
        new(2436, "P200", "Northwind Stock", "2030", "Write the stock count guide")
    ];

    public static IReadOnlyList<RegularTask> Regular { get; } = [new("Daily stand-ups", "P100", "1000"), new("Lunch break", "P100", "1001")];

    private readonly Dictionary<string, IReadOnlyList<SheetLine>> _saved = [];

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
    private DateOnly ThisWeek => Period.Monday(Today);
    private DateOnly LastWeek => ThisWeek.AddDays(-7);

    public Task<EmployeeInfo> GetEmployeeAsync(CancellationToken ct) =>
        Task.FromResult(new EmployeeInfo("DEMO", Email, "UTC", 8));

    public Task<string?> GetAccountEmailAsync(CancellationToken ct) => Task.FromResult<string?>(Email);

    /// <summary>This Friday is the holiday. The other dates keep the years from looking unread.</summary>
    public Task<IReadOnlySet<DateOnly>?> GetHolidaysAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<DateOnly>?>(new HashSet<DateOnly>
        {
            ThisWeek.AddDays(4), new(from.Year, 1, 1), new(to.Year, 1, 1)
        });

    public Task<IReadOnlyList<WeekSheet>> GetWeeksAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WeekSheet>>(
            [new("DEMO-1", LastWeek, LastWeek.AddDays(6)), new("DEMO-2", ThisWeek, ThisWeek.AddDays(6))]);

    public string? CannotSave => null;
    public bool KnowsProjectLinks => true;

    public async Task SaveAsync(string timesheetNo, IReadOnlyList<SheetLine> openLines, CancellationToken ct)
    {
        var lines = (await GetLinesAsync(timesheetNo, ct)).Where(l => l.Status != LineStatus.Open).ToList();
        var next = Math.Max(lines.Concat(openLines).Max(l => l.LineNo), 0);
        _saved[timesheetNo] = [.. lines, .. openLines.Select(l => l.LineNo == 0 ? l with { LineNo = next += 10000 } : l)];
    }

    public Task<IReadOnlyList<BcTask>> GetProjectTasksAsync(IReadOnlyCollection<string> projectNos, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BcTask>>(Tasks.Where(t => projectNos.Contains(t.ProjectNo)).ToList());

    public Task<IReadOnlyList<SheetLine>> GetLinesAsync(string timesheetNo, CancellationToken ct)
    {
        if (_saved.TryGetValue(timesheetNo, out var saved)) return Task.FromResult(saved);
        var number = 0;
        var start = timesheetNo == "DEMO-1" ? LastWeek : ThisWeek;

        // Only days that have come, so that a demo on a Monday does not show hours for Friday.
        SheetLine Line(string project, string task, string text, LineStatus status, params decimal[] week)
        {
            var hours = week.Select((h, i) => (Date: start.AddDays(i), Hours: h))
                .Where(d => d.Hours > 0 && d.Date <= Today).ToDictionary(d => d.Date, d => d.Hours);
            return new(timesheetNo, project, task, Tasks.First(t => t.TaskNo == task).TaskName, status, hours)
            {
                LineNo = number += 10000, Type = SheetLine.ProjectType,
                Notes = hours.Keys.Aggregate((string?)null, (notes, day) => DayNotes.With(notes, day, text))
            };
        }

        return Task.FromResult<IReadOnlyList<SheetLine>>(timesheetNo == "DEMO-1"
            ?
            [
                Line("P100", "1010", "#2391 Reset password by email", LineStatus.Approved, 6, 8, 2),
                Line("P100", "1000", "Sprint planning and review", LineStatus.Approved, 2, 0, 0, 0, 1),
                Line("P200", "2010", "#2402 Import count sheets", LineStatus.Submitted, 0, 0, 6, 8, 3)
            ]
            :
            [
                Line("P100", "1000", "Daily stand-ups", LineStatus.Submitted, 1),
                Line("P200", "2010", "#2402 Import count sheets", LineStatus.Submitted, 7),
                Line("P200", "2020", "#2417 Show count differences", LineStatus.Open, 0, 4)
            ]);
    }

    public Task<LineNames?> GetNamesAsync(IReadOnlyCollection<SheetLine> lines, CancellationToken ct) =>
        Task.FromResult<LineNames?>(new LineNames(
            Tasks.DistinctBy(t => t.ProjectNo).ToDictionary(t => t.ProjectNo, t => t.ProjectName), Tasks));

    public Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> devOpsIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BcTask>>(Tasks.Where(t => devOpsIds.Contains(t.DevOpsId)).ToList());

    public Task<IReadOnlyList<LinkedProject>> GetProjectsAsync(IReadOnlyCollection<int> devOpsIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<LinkedProject>>(devOpsIds.Contains(2300) ? [new(2300, "P100", "Harbour Portal")] : []);

    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetParentsAsync(IReadOnlyCollection<int> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(ids.ToDictionary(id => id, _ => (IReadOnlyList<int>)[2300]));

    public Task<DevOpsActivity> GetActivityAsync(
        string email, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var days = new Dictionary<DateOnly, IReadOnlyList<WorkedTask>>
        {
            [LastWeek] = [new(2391, "Reset password by email", 16, Evidence.Commit) { CompletedHours = 16 }],
            [LastWeek.AddDays(4)] = [new(2436, "Write the stock count guide", 3, Evidence.TaskUpdate)],
            [ThisWeek.AddDays(1)] =
            [
                new(2417, "Show count differences", 10, Evidence.TaskUpdate) { CompletedHours = 9, CompletedThatDay = 4 },
                new(2436, "Write the stock count guide", 3, Evidence.TaskUpdate),
                new(2444, "Try a new chart library", 2, Evidence.TaskUpdate) { CompletedHours = 2.5m, CompletedThatDay = 2.5m }
            ],
            [ThisWeek.AddDays(2)] =
            [
                new(2417, "Show count differences", 10, Evidence.TaskUpdate) { CompletedHours = 9, CompletedThatDay = 5 },
                new(2425, "Speed up the order search", 6, Evidence.Commit)
            ],
            [ThisWeek.AddDays(3)] = [new(2431, "Fix wrong tax on returns", 4, Evidence.TaskUpdate | Evidence.Commit)]
        };

        return Task.FromResult(new DevOpsActivity(
            days.Where(d => d.Key >= from && d.Key <= to).ToDictionary(d => d.Key, d => d.Value),
            [new(2440, "Review the delivery screen", 0, Evidence.None)], []));
    }
}
