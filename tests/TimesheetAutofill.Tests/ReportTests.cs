using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

public class ReportTests
{
    private static readonly DateOnly Mon = new(2026, 11, 2);

    private static readonly BcTask Orders = new(1, "P1", "Portal", "10", "Build order page");
    private static readonly BcTask Invoice = new(2, "P1", "Portal", "20", "Fix invoice");

    private static WorkedTask Work(int id, string title, decimal estimate = 0) => new(id, title, estimate, Evidence.Commit);

    private static DayReport Day(
        WorkedTask[] worked, DayEntry[]? entries = null, BcTask[]? tasks = null, DateOnly? date = null, bool holiday = false)
    {
        var day = date ?? Mon;
        return ReportBuilder.Build(new ReportInput(day, day, 8,
            holiday ? new HashSet<DateOnly> { day } : [],
            [new WeekSheet("TS1", Mon, Mon.AddDays(6))], entries ?? [], tasks ?? [Orders, Invoice],
            new DevOpsActivity(new Dictionary<DateOnly, IReadOnlyList<WorkedTask>> { [day] = worked }, []))).Days.Single();
    }

    private static DayEntry Entry(decimal hours, LineStatus status = LineStatus.Open, string task = "99", int daysLater = 0) =>
        new(Mon.AddDays(daysLater), "P1", task, hours, status);

    [Fact]
    public void An_empty_day_is_filled_by_estimate()
    {
        var day = Day([Work(1, "Build order page", 12), Work(2, "Fix invoice", 4)]);
        Assert.Equal(DayState.Short, day.State);
        Assert.Equal([6m, 2m], day.Suggestions.Select(s => s.Hours));
    }

    [Fact]
    public void Only_the_gap_is_filled() =>
        Assert.Equal(5, Day([Work(1, "Build order page")], [Entry(3)]).Suggestions.Single().Hours);

    [Fact]
    public void Weekends_and_holidays_are_never_short()
    {
        Assert.Equal(DayState.Weekend, Day([Work(1, "Build order page")], date: Mon.AddDays(5)).State);
        var holiday = Day([Work(1, "Build order page")], holiday: true);
        Assert.Equal((DayState.Holiday, 0m, 0), (holiday.State, holiday.Gap, holiday.Suggestions.Count));
    }

    [Theory]
    [InlineData(LineStatus.Submitted)]
    [InlineData(LineStatus.Approved)]
    [InlineData(LineStatus.Rejected)]
    public void A_day_already_with_the_approver_is_listed_but_not_filled(LineStatus status)
    {
        var day = Day([Work(1, "Build order page")], [Entry(6, status)]);
        Assert.Equal((DayState.Locked, 2m, 0), (day.State, day.Gap, day.Suggestions.Count));
    }

    [Fact]
    public void A_task_already_on_the_day_gives_its_share_to_the_others()
    {
        var day = Day([Work(1, "Build order page", 12), Work(2, "Fix invoice", 4)], [Entry(3, task: "10")]);
        Assert.Equal((2, 5m), (day.Suggestions.Single().Task.Id, day.Suggestions.Single().Hours));
        Assert.Equal(1, day.LeftOut.Single().Task.Id);
    }

    [Fact]
    public void Hours_on_other_days_are_shown_but_do_not_rule_a_task_out()
    {
        var day = Day([Work(1, "Build order page", 12)], [Entry(5, task: "10", daysLater: -3), Entry(4, task: "10", daysLater: 1)]);
        Assert.Equal((8m, 9m), (day.Suggestions.Single().Hours, day.Suggestions.Single().LoggedElsewhere));
        Assert.Empty(day.Entries);
    }

    [Fact]
    public void A_task_whose_estimate_is_already_logged_is_filled()
    {
        var day = Day([Work(1, "Build order page", 12), Work(2, "Fix invoice", 4)],
            [Entry(8, LineStatus.Approved, "10", -3), Entry(4, task: "10", daysLater: -2)]);
        Assert.Equal((2, 8m), (day.Suggestions.Single().Task.Id, day.Suggestions.Single().Hours));
        Assert.Contains("Already filled", day.LeftOut.Single().Reason);
    }

    [Fact]
    public void A_task_with_no_estimate_is_never_assumed_to_be_filled() =>
        Assert.Single(Day([Work(1, "Build order page")], [Entry(40, task: "10", daysLater: -7)]).Suggestions);

    [Fact]
    public void Tasks_are_matched_by_id_so_a_new_name_does_not_matter() =>
        Assert.Equal(Orders, Day([Work(1, "Renamed since")]).Suggestions.Single().Target);

    [Fact]
    public void A_task_that_leads_nowhere_twice_or_to_a_closed_project_is_left_out()
    {
        var day = Day([Work(1, "Twice"), Work(2, "Closed"), Work(3, "Unknown")],
            tasks: [Orders, Orders with { ProjectNo = "P2" }, Invoice with { Open = false }]);
        Assert.Empty(day.Suggestions);
        Assert.Contains("more than one", day.LeftOut[0].Reason);
        Assert.Contains("closed or blocked", day.LeftOut[1].Reason);
        Assert.Contains("not in Business Central", day.LeftOut[2].Reason);
    }

    [Theory]
    [InlineData("2026-12-23", "2026-12-14", "2026-12-22")] // Wednesday
    [InlineData("2026-12-21", "2026-12-14", "2026-12-20")] // Monday
    [InlineData("2026-12-27", "2026-12-14", "2026-12-26")] // Sunday
    public void The_usual_period_is_monday_of_last_week_to_yesterday(string today, string from, string to) =>
        Assert.Equal((DateOnly.Parse(from), DateOnly.Parse(to)), Period.Default(DateOnly.Parse(today)));

    [Fact]
    public void Bad_periods_are_refused()
    {
        var today = new DateOnly(2026, 12, 23);
        Assert.NotNull(Period.Problem(today, today.AddDays(-1), today));
        Assert.NotNull(Period.Problem(today, today.AddDays(1), today));
        Assert.NotNull(Period.Problem(new(2026, 11, 22), today, today));
        Assert.Null(Period.Problem(new(2026, 11, 23), today, today));
    }
}
