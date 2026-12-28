using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

public class DraftTests
{
    private static readonly DateOnly Mon = new(2026, 11, 2);

    private static Offer Task(int id, decimal estimate = 0, decimal logged = 0, params int[] workedOn) => new(
        new WorkedTask(id, $"T{id}", estimate, Evidence.Commit), new BcTask(id, "P", "Project", $"{id}", $"T{id}"), logged,
        workedOn.ToDictionary(d => Mon.AddDays(d), _ => Evidence.Commit));

    private static NamedLine Line(int task, LineStatus status, int day, decimal hours) => new(
        new SheetLine("TS1", "P", $"{task}", "Mine", status, new Dictionary<DateOnly, decimal> { [Mon.AddDays(day)] = hours }), "Project", "T");

    /// <summary>Monday to Thursday have come, Friday has not. Days are 8 hours.</summary>
    private static Draft New(Offer[] offers, params NamedLine[] lines) => Draft.From(new WeekReport(Mon,
        Enumerable.Range(0, 7).Select(Mon.AddDays).Select((d, i) => new WeekDay(d,
            i > 4 ? DayState.Weekend : i == 4 ? DayState.Later : DayState.Working, 8,
            lines.Sum(l => l.Line.On(d)), lines.Any(l => l.Line.On(d) > 0 && l.Line.Status != LineStatus.Open))).ToList(),
        lines, offers, [], true, []));

    private static decimal None(int task) => 0;
    private static (int, int, decimal)[] Added(Draft draft) =>
        draft.Additions.Select(a => (a.TaskId, a.Date.DayNumber - Mon.DayNumber, a.Hours)).ToArray();

    private static (Draft Draft, IReadOnlyList<string> Problems) Type(Draft draft, params (int Id, string Text)[] typed) =>
        draft.WithTyped(typed.ToDictionary(t => (Mon, t.Id), t => t.Text), new Dictionary<int, string>());

    // ---------------- adding ----------------

    [Fact]
    public void A_dropped_task_gets_the_gap_up_to_what_is_left_of_its_estimate()
    {
        var draft = New([Task(1, 10, 4), Task(2)], Line(9, LineStatus.Open, 0, 1));
        draft = draft.Add(1, Mon, None).Draft;
        Assert.Equal([(1, 0, 6m)], Added(draft));
        Assert.Equal(1, draft.Missing(draft.Week.Days[0]));

        Assert.Equal((2, 0, 1m), Added(draft.Add(2, Mon, None).Draft)[1]);
        Assert.Equal((1, 1, 8m), Added(draft.Add(1, Mon.AddDays(1), None).Draft)[1]); // The estimate is used up.
    }

    [Fact]
    public void Hours_in_other_weeks_count_towards_the_estimate() =>
        Assert.Equal([(1, 0, 2m)], Added(New([Task(1, 6)]).Add(1, Mon, _ => 4).Draft));

    [Theory]
    [InlineData(LineStatus.Open)]
    [InlineData(LineStatus.Approved)]
    public void A_task_cannot_be_added_to_a_day_it_already_has(LineStatus status)
    {
        var (draft, message) = New([Task(1)], Line(1, status, 0, 2)).Add(1, Mon, None);
        Assert.Empty(draft.Additions);
        Assert.Contains("already has hours", message);

        var once = draft.Add(1, Mon.AddDays(1), None).Draft;
        Assert.Single(once.Add(1, Mon.AddDays(1), None).Draft.Additions);
    }

    [Fact]
    public void A_full_day_or_weekend_gets_one_hour_and_a_note()
    {
        var draft = New([Task(1)], Line(9, LineStatus.Open, 0, 8));
        Assert.Contains("already full", draft.Add(1, Mon, None).Message);
        var (weekend, message) = draft.Add(1, Mon.AddDays(5), None);
        Assert.Contains("weekend", message);
        Assert.Equal([(1, 5, 1m)], Added(weekend));
    }

    [Fact]
    public void Unknown_tasks_and_days_add_nothing()
    {
        Assert.Empty(New([Task(1)]).Add(2, Mon, None).Draft.Additions);
        Assert.Empty(New([Task(1)]).Add(1, Mon.AddDays(7), None).Draft.Additions);
    }

    // ---------------- choosing a project task ----------------

    private static readonly BcTask Dev = new(0, "P", "Project", "430", "Development"), Else = new(0, "Q", "Other", "1", "Testing");

    /// <summary>Tasks that are not in Business Central. The first number is known to belong to project Q.</summary>
    private static Draft Unsynced(params int[] ids)
    {
        var week = New(ids.Select(id => Task(id) with { Target = null }).ToArray()).Week;
        return Draft.From(week with
        {
            Choices = [Dev, Else],
            Offers = week.Offers.Select(o => o.Task.Id == ids[0] ? o with { Project = new LinkedProject(9, "q", "Other") } : o).ToList()
        });
    }

    private static Draft Choose(Draft draft, int id, BcTask target) =>
        draft.WithTyped(new Dictionary<(DateOnly, int), string>(), new Dictionary<int, string>(), new Dictionary<int, string> { [id] = target.Key }).Draft;

    [Fact]
    public void A_task_that_is_not_synced_can_be_added_and_waits_for_a_choice()
    {
        var (draft, message) = Unsynced(1, 2).Add(2, Mon, None);
        Assert.Equal([2], draft.Undecided);
        Assert.Contains("Choose its project task", message);
        draft = Choose(draft, 2, Dev);
        Assert.Equal(Dev, draft.Target(2));
        Assert.Empty(draft.Undecided);
        Assert.Equal(Dev, Choose(draft, 2, new BcTask(0, "X", "X", "X", "X")).Target(2)); // Not one of the choices.
    }

    [Fact]
    public void The_last_choice_is_used_again_only_where_the_project_fits()
    {
        var draft = Choose(Unsynced(1, 2, 3).Add(2, Mon, None).Draft, 2, Dev);
        var (next, message) = draft.Add(3, Mon, None);
        Assert.Equal(Dev, next.Target(3));
        Assert.Contains("goes to Development", message);

        Assert.Equal([Else], draft.Choices(1));
        Assert.Null(draft.Add(1, Mon, None).Draft.Target(1));
    }

    [Fact]
    public void A_suggested_project_task_is_used_until_the_person_chooses_another()
    {
        var week = Unsynced(1, 2).Week;
        var draft = Draft.From(week with { Offers = week.Offers.Select(o => o with { Project = null, Suggested = Dev }).ToList() });
        var (added, message) = draft.Add(1, Mon, None);
        Assert.Contains("goes to Development", message);
        Assert.Equal(Dev, added.Target(1));
        Assert.Empty(added.Undecided);
        Assert.Equal(Else, Choose(added, 1, Else).Add(2, Mon, None).Draft.Target(2));
    }

    [Fact]
    public void A_shared_line_counts_only_for_the_task_in_its_note()
    {
        var line = Line(430, LineStatus.Open, 0, 2);
        line = line with { Line = line.Line with { Notes = "Mon: #2 T2" } };
        var draft = Draft.From(Unsynced(1, 2, 3).Week with { Lines = [line] });
        Assert.Contains("already has hours", draft.Add(2, Mon, None).Message);
        Assert.Single(draft.Add(3, Mon, None).Draft.Additions);
    }

    // ---------------- filling ----------------

    [Fact]
    public void Filling_shares_each_day_between_the_tasks_worked_on_that_day()
    {
        var (draft, message) = New([Task(1, 12, 0, 0), Task(2, 4, 0, 0), Task(3, 5, 0, 1)]).Fill(None);
        Assert.Equal([(1, 0, 6m), (2, 0, 2m), (3, 1, 8m)], Added(draft));
        Assert.Contains("Filled 3 entries", message);
        Assert.Contains("add those yourself", message); // Wednesday and Thursday.
    }

    [Fact]
    public void Filling_keeps_what_the_person_added()
    {
        var draft = Type(New([Task(1, 12, 0, 0), Task(2, 4, 0, 0)]).Add(1, Mon, None).Draft, (1, "3")).Draft;
        Assert.Equal([(1, 0, 3m), (2, 0, 5m)], Added(draft.Fill(None).Draft));
    }

    [Fact]
    public void Filling_leaves_partly_submitted_days_and_days_to_come()
    {
        var (draft, message) = New([Task(1, 0, 0, 0, 4)], Line(9, LineStatus.Submitted, 0, 2)).Fill(None);
        Assert.Empty(draft.Additions);
        Assert.Contains("partly submitted", message);
    }

    [Fact]
    public void Filling_skips_a_task_whose_estimate_is_used_up() =>
        Assert.Equal([(2, 0, 8m)], Added(New([Task(1, 6, 0, 0), Task(2, 4, 0, 0)]).Fill(id => id == 1 ? 6 : 0).Draft));

    // ---------------- completed hours ----------------

    /// <summary>A task with completed hours, and what was entered on which day.</summary>
    private static Offer Done(int id, decimal total, decimal logged, params (int Day, decimal Hours)[] entered)
    {
        var offer = Task(id, 40, logged, [0, 1, .. entered.Select(e => e.Day).Where(d => d > 1)]);
        return offer with
        {
            Task = offer.Task with { CompletedHours = total },
            Completed = entered.ToDictionary(e => Mon.AddDays(e.Day), e => e.Hours)
        };
    }

    [Fact]
    public void A_dropped_task_gets_all_its_completed_hours_that_are_not_logged_yet()
    {
        var draft = New([Done(1, 5, 0, (0, 3))]);
        Assert.Equal([(1, 0, 5m)], Added(draft.Add(1, Mon, None).Draft));
        Assert.Equal([(1, 1, 5m)], Added(draft.Add(1, Mon.AddDays(1), None).Draft));
        Assert.Equal([(1, 0, 1m)], Added(New([Done(1, 5, 4, (0, 3))]).Add(1, Mon, None).Draft));
        Assert.Contains("completed hours are on the timesheet already",
            draft.Add(1, Mon, None).Draft.Add(1, Mon.AddDays(1), None).Message);

        var (over, message) = New([Done(1, 10, 0)]).Add(1, Mon, None);
        Assert.Equal([(1, 0, 10m)], Added(over));
        Assert.Contains("more than a full day", message);
    }

    [Fact]
    public void Filling_uses_completed_hours_and_leaves_the_rest_of_the_day_missing()
    {
        var (draft, message) = New([Done(1, 5, 0, (0, 3), (1, 2)), Done(2, 1.1m, 0, (1, 1.1m))]).Fill(None);
        Assert.Equal([(1, 0, 3m), (1, 1, 2m), (2, 1, 1.1m)], Added(draft));
        Assert.DoesNotContain("estimates", message);
    }

    [Fact]
    public void Filling_leaves_out_hidden_tasks() =>
        Assert.Equal([(2, 0, 3m)], Added(New([Done(1, 5, 0, (0, 5)), Done(2, 3, 0, (0, 3))]).Fill(None, o => o.Task.Id == 1).Draft));

    [Fact]
    public void Hours_entered_at_the_end_for_several_days_are_spread_over_the_days_worked() =>
        Assert.Equal([(1, 2, 8m), (1, 0, 8m), (1, 1, 4m)], Added(New([Done(1, 20, 0, (2, 20))]).Fill(None).Draft));

    [Fact]
    public void A_task_with_no_completed_hours_takes_only_what_is_still_missing_and_is_called_an_estimate()
    {
        var (draft, message) = New([Done(1, 3, 0, (0, 3)), Task(2, 6, 0, 0)]).Fill(None);
        Assert.Equal([(1, 0, 3m), (2, 0, 5m)], Added(draft));
        Assert.Contains("those are estimates", message);
    }

    // ---------------- changing ----------------

    [Fact]
    public void Emptying_the_hours_removes_them()
    {
        var draft = New([Task(1), Task(2)]).Add(1, Mon, None).Draft.Add(2, Mon, None).Draft;
        var (changed, problems) = Type(draft, (1, " "), (2, "2.5"), (3, "5"));
        Assert.Empty(problems);
        Assert.Equal([(2, 0, 2.5m)], Added(changed));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("24.5")]
    [InlineData("1.234")]
    [InlineData("1,5")]
    [InlineData("two")]
    public void A_bad_value_is_reported_and_the_other_changes_are_kept(string text)
    {
        var draft = New([Task(1), Task(2)]).Add(1, Mon, None).Draft.Add(2, Mon, None).Draft;
        var (changed, problems) = Type(draft, (1, text), (2, "3"));
        Assert.Contains("#1", Assert.Single(problems));
        Assert.Equal([(1, 0, 8m), (2, 0, 3m)], Added(changed));
    }

    [Fact]
    public void Descriptions_start_with_the_task_number_and_fit_the_limit()
    {
        var long1 = Task(1) with { Task = new WorkedTask(1, new string('x', 300), 0, Evidence.None) };
        var draft = New([long1, Task(2)]);
        Assert.Equal((Draft.MaxText, "#2 T2"), (draft.Text(1).Length, draft.Text(2)));
        Assert.StartsWith("#1 x", draft.Text(1));

        (Draft, IReadOnlyList<string>) Say(string text) =>
            draft.WithTyped(new Dictionary<(DateOnly, int), string>(), new Dictionary<int, string> { [2] = text });
        Assert.Equal("#2 my words", Say("#2 my\r\n words ").Item1.Text(2));
        Assert.Equal("#2 T2", Say("  ").Item1.Text(2));
        Assert.Single(Say(new string('y', Draft.MaxText + 1)).Item2);
        Assert.Contains("at least 5", Assert.Single(Say("ok").Item2));
    }

    [Fact]
    public void Reading_again_drops_what_is_on_the_timesheet_by_now()
    {
        var draft = New([Task(1), Task(2), Task(3)]).Add(1, Mon, None).Draft.Add(2, Mon, None).Draft.Add(3, Mon, None).Draft;
        var (moved, dropped) = draft.MovedTo(New([Task(1), Task(2)], Line(1, LineStatus.Open, 0, 8)).Week);
        Assert.Equal(2, dropped);
        Assert.Equal([(2, 0, 1m)], Added(moved));
        Assert.NotEqual(draft.Id, moved.Id);
    }

    [Fact]
    public void The_store_counts_only_the_other_weeks()
    {
        var store = new DraftStore();
        var first = New([Task(1)]).Add(1, Mon, None).Draft;
        store.Show(first);
        Assert.Equal(0, store.AddedElsewhere(1));
        store.Show(Draft.From(first.Week with { Start = Mon.AddDays(7) }));
        Assert.Equal(8, store.AddedElsewhere(1));
    }
}
