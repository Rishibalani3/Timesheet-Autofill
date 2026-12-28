using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

public class ReportTests
{
    private static readonly DateOnly Mon = new(2026, 11, 2);

    private static readonly BcTask Orders = new(1, "P1", "Portal", "10", "Build order page");
    private static readonly BcTask Invoice = new(2, "P1", "Portal", "20", "Fix invoice");

    private static WorkedTask Work(int id, decimal estimate = 0) => new(id, $"T{id}", estimate, Evidence.Commit);

    private static SheetLine Line(string task, LineStatus status, params (int Day, decimal Hours)[] hours) =>
        new("TS1", task == "" ? "" : "P1", task, "Text", status, hours.ToDictionary(h => Mon.AddDays(h.Day), h => h.Hours));

    private static WeekReport Build(
        SheetLine[]? lines = null, WorkedTask[]? worked = null, WorkedTask[]? assigned = null, BcTask[]? tasks = null, LineNames? names = null,
        int today = 6, int[]? holidays = null) =>
        ReportBuilder.Build(new ReportInput(Mon, Mon.AddDays(today), 8,
            (holidays ?? []).Select(d => Mon.AddDays(d)).ToHashSet(),
            [new WeekSheet("TS1", Mon, Mon.AddDays(6))], lines ?? [], names, tasks ?? [Orders, Invoice],
            new DevOpsActivity(new Dictionary<DateOnly, IReadOnlyList<WorkedTask>> { [Mon] = worked ?? [] }, assigned ?? [], [])));

    [Fact]
    public void Each_day_has_its_state_and_hours()
    {
        var week = Build([Line("10", LineStatus.Open, (0, 3)), Line("20", LineStatus.Submitted, (0, 2), (1, 8))], today: 2, holidays: [1]);
        Assert.Equal(
            [DayState.Working, DayState.Holiday, DayState.Working, DayState.Later, DayState.Later, DayState.Weekend, DayState.Weekend],
            week.Days.Select(d => d.State));
        Assert.Equal((5m, true, 8m), (week.Days[0].Logged, week.Days[0].PartlySent, week.Days[0].Target));
        Assert.Equal(0, week.Days[1].Target);
        Assert.False(week.Days[2].PartlySent);
    }

    [Fact]
    public void Every_line_of_the_week_is_shown_with_its_names()
    {
        var names = new LineNames(new Dictionary<string, string> { ["P1"] = "Portal" }, [Orders]);
        var week = Build(
            [Line("10", LineStatus.Approved, (0, 3)), Line("99", LineStatus.Open), Line("", LineStatus.Open, (1, 4)), Line("20", LineStatus.Open, (-3, 4))],
            names: names);
        Assert.Equal([("Portal", "Build order page"), ("Portal", "99"), ("Leave or other time", null)],
            week.Lines.Select(l => (l.Project, l.Task)));
    }

    [Theory]
    [InlineData(new int[0], "no parent")]
    [InlineData(new[] { 90, 100 }, "belongs to Stock")]     // the nearest linked parent wins
    [InlineData(new[] { 80, 100 }, "belongs to Portal")]
    [InlineData(new[] { 70, 100 }, "more than one project")]
    [InlineData(new[] { 80 }, "No project was found")]
    public void The_parents_of_a_task_that_is_not_synced_name_its_project(int[] above, string reason)
    {
        LinkedProject[] projects = [new(100, "P1", "Portal"), new(90, "P2", "Stock"), new(90, "p2", "Stock"), new(70, "P1", "Portal"), new(70, "P2", "Stock")];
        var links = new ParentLinks(new Dictionary<int, IReadOnlyList<int>> { [5] = above }, projects);
        var (match, _, problem) = new TaskMatcher([Orders], links).Find(Work(5));
        Assert.Null(match);
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void Numbers_are_shown_when_names_are_missing() =>
        Assert.Equal(("P1", "10"), Build([Line("10", LineStatus.Open, (0, 1))]).Lines.Select(l => (l.Project, l.Task!)).Single());

    [Fact]
    public void A_week_not_fully_covered_by_timesheets_is_pointed_out()
    {
        Assert.True(Build().HasTimesheet);
        var input = new ReportInput(Mon.AddDays(7), Mon.AddDays(7), 8, new HashSet<DateOnly>(),
            [new WeekSheet("TS1", Mon.AddDays(6), Mon.AddDays(12))], [], null, [], new DevOpsActivity(new Dictionary<DateOnly, IReadOnlyList<WorkedTask>>(), [], []));
        Assert.False(ReportBuilder.Build(input).HasTimesheet);
    }

    [Fact]
    public void Tasks_are_offered_with_their_hours_from_every_week_and_worked_ones_first()
    {
        var week = Build([Line("20", LineStatus.Approved, (-7, 5), (0, 1))], worked: [Work(2, 12)], assigned: [Work(1)]);
        Assert.Equal([(2, 6m), (1, 0m)], week.Offers.Select(o => (o.Task.Id, o.Logged)));
        Assert.Equal([Mon], week.Offers[0].Worked.Keys);
        Assert.Empty(week.Offers[1].Worked);
    }

    [Fact]
    public void A_task_whose_estimate_is_already_logged_is_filled()
    {
        var lines = new[] { Line("10", LineStatus.Approved, (-3, 8), (1, 4)) };
        Assert.Contains("Already filled: 12h logged of 12h estimated", Assert.Single(Build(lines, [Work(1, 12)]).LeftOut).Reason);
        Assert.Contains("12h logged of 10h completed", Assert.Single(Build(lines, [Work(1, 40) with { CompletedHours = 10 }]).LeftOut).Reason);
        Assert.Equal([5m], Build(lines, [Work(1, 12) with { CompletedHours = 20, CompletedThatDay = 5 }]).Offers.Single().Completed.Values);
        Assert.Single(Build(lines, [Work(1, 13)]).Offers);
        Assert.Single(Build(lines, [Work(1)]).Offers); // With no estimate it is never assumed to be filled.
    }

    [Fact]
    public void A_task_that_leads_nowhere_twice_or_to_a_closed_project_is_offered_with_the_reason()
    {
        var week = Build(worked: [Work(1), Work(2), Work(3)],
            tasks: [Orders, Orders with { ProjectNo = "P2" }, Invoice with { Open = false }]);
        Assert.Empty(week.LeftOut);
        Assert.All(week.Offers, o => Assert.Null(o.Target));
        Assert.Contains("more than one", week.Offers[0].Problem);
        Assert.Contains("closed or blocked", week.Offers[1].Problem);
        Assert.Contains("Not in Business Central", week.Offers[2].Problem);
    }

    [Theory]
    [InlineData("  t7 ", true, null)]        // the same name in its own project is the task
    [InlineData("Other", false, "2")]        // otherwise the one used last there
    public void A_task_not_synced_finds_its_place_in_the_project_of_its_epic(string name, bool found, string? suggested)
    {
        BcTask In(string project, string no, string text) => new(0, project, "Portal", no, text);
        var week = ReportBuilder.Build(new ReportInput(Mon, Mon, 8, new HashSet<DateOnly>(), [], [Line("2", LineStatus.Approved, (-7, 3))], null, [],
            new DevOpsActivity(new Dictionary<DateOnly, IReadOnlyList<WorkedTask>>(), [Work(7)], []),
            new ParentLinks(new Dictionary<int, IReadOnlyList<int>> { [7] = [50, 40] }, [new(40, "p1", "Portal")]),
            [In("P1", "1", name), In("P1", "2", "Development"), In("P2", "3", "T7")]));

        var offer = Assert.Single(week.Offers);
        Assert.Equal(found ? "1" : null, offer.Target?.TaskNo);
        Assert.Equal(suggested, offer.Suggested?.TaskNo);
    }

    [Fact]
    public void Two_tasks_with_the_same_name_or_a_project_never_used_are_not_guessed()
    {
        Offer Only(params BcTask[] choices) => ReportBuilder.Build(new ReportInput(Mon, Mon, 8, new HashSet<DateOnly>(), [], [], null, [],
            new DevOpsActivity(new Dictionary<DateOnly, IReadOnlyList<WorkedTask>>(), [Work(7)], []),
            new ParentLinks(new Dictionary<int, IReadOnlyList<int>> { [7] = [9] }, [new(9, "P1", "Portal")]), choices)).Offers.Single();

        BcTask a = new(0, "P1", "Portal", "1", "T7"), b = a with { TaskNo = "2" };
        var offer = Only(a, b);
        Assert.Null(offer.Target ?? offer.Suggested);
        Assert.Equal(b with { TaskName = "Work" }, Only(b with { TaskName = "Work" }).Suggested); // The only one there.
    }

    [Fact]
    public void Time_logged_on_a_shared_line_is_recognised_by_the_task_number_in_its_note()
    {
        var shared = Line("430", LineStatus.Approved, (-7, 3), (-6, 5)) with { Notes = "Mon: #7 Search\nTue: #77 Other" };
        var week = ReportBuilder.Build(new ReportInput(Mon, Mon, 8, new HashSet<DateOnly>(), [], [shared], null, [],
            new DevOpsActivity(new Dictionary<DateOnly, IReadOnlyList<WorkedTask>>(), [Work(7, 4)], []),
            Choices: [Orders, new BcTask(0, "P1", "Portal", "430", "Development")]));
        Assert.Equal((3m, "430"), (week.Offers[0].Logged, week.Offers[0].Before!.TaskNo));
        Assert.Equal(["430", "10"], week.Choices.Select(c => c.TaskNo)); // The one used lately comes first.
    }

    [Theory]
    [InlineData("2026-12-23", "2026-12-21")] // Wednesday
    [InlineData("2026-12-21", "2026-12-21")] // Monday
    [InlineData("2026-12-27", "2026-12-21")] // Sunday
    public void A_week_starts_on_monday(string day, string monday) =>
        Assert.Equal(DateOnly.Parse(monday), Period.Monday(DateOnly.Parse(day)));

    [Fact]
    public void Only_the_last_month_can_be_opened()
    {
        var today = new DateOnly(2026, 12, 23);
        Assert.Null(Period.Problem(new(2026, 12, 21), today));
        Assert.Null(Period.Problem(new(2026, 11, 23), today));
        Assert.NotNull(Period.Problem(new(2026, 11, 16), today));
        Assert.NotNull(Period.Problem(new(2026, 12, 28), today));
    }
}
