using TimesheetAutofill.Clients;
using TimesheetAutofill.Core;
using TimesheetAutofill.Web;

namespace TimesheetAutofill.Tests;

public sealed class RegularTests : IDisposable
{
    private static readonly DateOnly Mon = new(2026, 11, 2);
    private static readonly RegularTask Break = new("Break", "P", "14"), Call = new("Daily call", "P", "20"), Planning = new("Planning", "P", "20");
    private static readonly BcTask[] Choices = [new(0, "P", "Project", "14", "Breaks"), new(0, "P", "Project", "20", "Meetings")];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    private static SheetLine Line(string task, string notes, int day, decimal hours, LineStatus status = LineStatus.Open) =>
        new("TS1", "P", task, "Mine", status, new Dictionary<DateOnly, decimal> { [Mon.AddDays(day)] = hours }) { LineNo = 10000, Type = "Project", Notes = notes };

    /// <summary>Monday to Thursday have come. Days are 9 hours.</summary>
    private static Draft New(SheetLine[] lines, params RegularTask[] regular)
    {
        var undecided = new Offer(new(5, "Search", 3, Evidence.None), null, 0, new Dictionary<DateOnly, Evidence>());
        return Draft.From(new WeekReport(Mon, Enumerable.Range(0, 7).Select(i => new WeekDay(Mon.AddDays(i),
                i > 4 ? DayState.Weekend : i == 4 ? DayState.Later : DayState.Working, 9, lines.Sum(l => l.On(Mon.AddDays(i))),
                lines.Any(l => l.On(Mon.AddDays(i)) > 0 && l.Status != LineStatus.Open))).ToList(),
            lines.Select(l => new NamedLine(l, "Project", "T")).ToList(), [undecided], [], true, [])
        {
            Choices = Choices, Past = lines, Sheets = [new(new("TS1", Mon, Mon.AddDays(6)), lines)]
        }.With(regular));
    }

    private static decimal None(int task) => 0;

    [Fact]
    public void A_regular_task_gets_the_hours_of_the_last_time_and_its_own_name()
    {
        var (draft, message) = New([Line("14", "Mon: break", 0, 0.75m)], Break, Call).Add(Break.Id, Mon.AddDays(1), None);
        Assert.Equal(new Addition(Break.Id, Mon.AddDays(1), 0.75m), Assert.Single(draft.Additions));
        Assert.Equal("Added 0.75h for Break on Tue 3 Nov.", message);
        Assert.Equal("Break", draft.Text(Break.Id));

        (draft, message) = draft.Add(Call.Id, Mon.AddDays(1), None);
        Assert.Equal(1, draft.Additions[1].Hours);
        Assert.Contains("Type the right hours", message);

        Assert.Contains("Break already has hours", draft.Add(Break.Id, Mon, None).Message);
    }

    [Fact]
    public void Tasks_that_share_a_project_task_do_not_block_each_other_but_are_pointed_out()
    {
        var (draft, message) = New([Line("20", "Mon: Planning", 0, 2)], Call, Planning).Add(Call.Id, Mon, None);
        Assert.Single(draft.Additions);
        Assert.Contains("Meetings has other hours that day", message);
        Assert.Contains("already has hours", draft.Add(Planning.Id, Mon, None).Message);

        var sent = SavePlan.Build(draft.Week.Sheets[0], draft, draft.Additions);
        Assert.Equal(["Mon: Planning", "Mon: Daily call"], sent.Select(l => l.Notes));
    }

    [Fact]
    public void Every_day_means_the_short_days_that_do_not_have_it()
    {
        var (draft, message) = New([Line("14", "Mon: Break", 0, 1), Line("20", "Tue: Leave", 1, 9), Line("20", "Wed: Call", 2, 3, LineStatus.Submitted)], Break)
            .AddDaily(Break.Id);
        Assert.Equal([new Addition(Break.Id, Mon.AddDays(3), 1)], draft.Additions);
        Assert.Contains("Added Break to Thu 5 Nov.", message);
        Assert.Contains("No day needs Break", draft.AddDaily(Break.Id).Message);
    }

    [Fact]
    public void A_devops_task_is_never_sent_to_the_project_task_of_a_regular_one()
    {
        var draft = New([], Break).Add(Break.Id, Mon, None).Draft.Add(5, Mon, None).Draft;
        Assert.Equal([5], draft.Undecided);
        Assert.DoesNotContain(draft.Fill(None).Draft.Additions, a => a.TaskId == Break.Id && a.Date != Mon);
    }

    [Fact]
    public void A_break_logged_last_does_not_decide_where_devops_work_goes()
    {
        string? Suggested(params SheetLine[] lines)
        {
            var week = New(lines).Week;
            week = week with { Offers = [week.Offers[0] with { Suggested = Choices[0] }] };
            return week.With([Break, Call]).Offers[0].Suggested?.TaskNo;
        }

        // Both are for regular tasks, so only a DevOps number in the text shows where such work goes.
        Assert.Null(Suggested(Line("14", "Tue: Break", 1, 1), Line("20", "Mon: Planning", 0, 1)));
        Assert.Equal("20", Suggested(Line("14", "Tue: Break", 1, 1), Line("20", "Mon: #4 Search", 0, 1)));
    }

    [Fact]
    public void A_task_that_business_central_does_not_have_is_shown_apart()
    {
        var week = New([], Break, new("Old work", "P", "99")).Week;
        Assert.Equal("Break", Assert.Single(week.Regular).Task.Title);
        Assert.Equal("Old work", Assert.Single(week.Unknown).Name);
    }

    [Fact]
    public void The_list_joins_the_settings_and_what_was_picked_and_survives_a_restart()
    {
        var file = Path.Combine(_folder, "regular.json");
        var tasks = new RegularTasks([Break], file);
        Assert.True(tasks.Add(Call));
        Assert.False(tasks.Add(Call));
        Assert.False(tasks.Add(Break with { Name = "break" }));

        tasks = new RegularTasks([Break], file);
        Assert.Equal([Break, Call], tasks.All);
        Assert.False(tasks.CanRemove(Break.Id));
        Assert.False(tasks.Remove(Break.Id));
        Assert.True(tasks.Remove(Call.Id));
        Assert.Equal([Break], new RegularTasks([Break], file).All);
        Assert.True(Break.Id < 0 && Call.Id < 0 && Break.Id != Call.Id);
    }

    [Fact]
    public void The_setting_lists_names_with_a_project_and_a_project_task()
    {
        Assert.Equal([new("Break", "P1", "14"), new("Call: team", "P1", "100.1")],
            AppTests.LoadWith("REGULAR_TASKS", " Break: p1, 14 ; Call: team: P1,100.1; ").Regular);
        foreach (var wrong in new[] { "Break", "Break: P1", "Break: P1, ", ": P1, 14", "QA: P1, 14" })
            Assert.Contains("REGULAR_TASKS", Assert.Throws<UserFacingException>(() => AppTests.LoadWith("REGULAR_TASKS", wrong)).Message);
    }

    [Fact]
    public async Task Projects_of_regular_tasks_are_read_too()
    {
        var clock = new Clock();
        var demo = new DemoData(clock);
        var week = await new ReportService(demo, demo, new ReportOptions(null, null, 9), clock).RunAsync(null, default, DemoData.Regular);
        Assert.Equal(["Daily stand-ups", "Lunch break"], week.Regular.Select(o => o.Task.Title));
        Assert.Equal(1, week.Regular[0].Usual);
        Assert.Equal(9, week.Days[0].FullDay);
    }

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero); }
}
