using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

public class SaveTests
{
    private static readonly DateOnly Mon = new(2026, 11, 2), Tue = Mon.AddDays(1);
    private static readonly BcTask Dev = new(0, "P", "Project", "430", "Development"), Synced = new(1, "P", "Project", "100.1", "Search");

    private static SheetLine Line(int no, string task, LineStatus status, string? notes, params (int Day, decimal Hours)[] hours) =>
        new("TS1", "P", task, "Mine", status, hours.ToDictionary(h => Mon.AddDays(h.Day), h => h.Hours)) { LineNo = no, Type = "Project", Notes = notes };

    private static Draft With(IReadOnlyList<SheetLine> lines, params Addition[] additions)
    {
        var sheet = new WeekSheet("TS1", Mon, Mon.AddDays(6));
        Offer Task(int id, BcTask target) => new(new WorkedTask(id, $"Title {id}", 0, Evidence.None), target, 0, new Dictionary<DateOnly, Evidence>());
        var week = new WeekReport(Mon, [], [], [Task(1, Synced), Task(2, Dev), Task(3, Dev)], [], true, []) { Sheets = [new SheetContent(sheet, lines)] };
        return Draft.From(week) with { Additions = additions };
    }

    private static IReadOnlyList<SheetLine> Plan(IReadOnlyList<SheetLine> lines, params Addition[] additions)
    {
        var draft = With(lines, additions);
        return SavePlan.Build(draft.Week.Sheets[0], draft, additions);
    }

    // ---------------- what is sent ----------------

    [Fact]
    public void Every_open_line_is_sent_back_untouched_and_sent_ones_are_left_out()
    {
        var leave = new SheetLine("TS1", "", "", "Vacation", LineStatus.Open, new Dictionary<DateOnly, decimal> { [Mon] = 4, [Tue] = 0 })
            { LineNo = 30000, Type = "Absence", AbsenceCode = "VAC" };
        var open = Line(20000, "14", LineStatus.Open, "Mon: Break", (0, 1));
        var sent = Plan([Line(10000, "430", LineStatus.Approved, null, (0, 1)), open, leave], new Addition(1, Tue, 3));

        Assert.Equal(3, sent.Count);
        Assert.Same(open, sent[0]);
        Assert.Same(leave, sent[1]);
        Assert.Equal((0, "Project", "100.1", "Search", "Tue: #1 Title 1", 3m),
            (sent[2].LineNo, sent[2].Type, sent[2].TaskNo, sent[2].Description, sent[2].Notes, sent[2].On(Tue)));
    }

    [Fact]
    public void New_hours_join_an_open_line_only_on_an_empty_day()
    {
        var line = Line(10000, "430", LineStatus.Open, "Mon: Report", (0, 5), (1, 0));
        var sent = Plan([line], new Addition(2, Mon, 1), new Addition(2, Tue, 2), new Addition(3, Tue, 4));

        Assert.Equal(2, sent.Count);
        Assert.Equal((10000, "Mon: Report\nTue: #2 Title 2", 5m, 2m), (sent[0].LineNo, sent[0].Notes, sent[0].On(Mon), sent[0].On(Tue)));
        Assert.Equal((0, "Mon: #2 Title 2\nTue: #3 Title 3", 1m, 4m), (sent[1].LineNo, sent[1].Notes, sent[1].On(Mon), sent[1].On(Tue)));
    }

    [Fact]
    public void A_line_whose_text_is_not_split_by_day_is_not_joined() =>
        Assert.Equal(2, Plan([Line(10000, "430", LineStatus.Open, "General work", (0, 5))], new Addition(2, Tue, 2)).Count);

    [Theory]
    [InlineData(null)]
    [InlineData("Assembly Order")]
    public void A_line_that_cannot_be_sent_back_stops_the_save(string? type) =>
        Assert.Throws<UserFacingException>(() => Plan([Line(10000, "14", LineStatus.Open, null, (0, 1)) with { Type = type }], new Addition(1, Tue, 3)));

    [Fact]
    public void Notes_are_read_and_added_by_day()
    {
        Assert.Equal("b\nc", DayNotes.On("Mon: a\nTue: b\nc\nWed: d", Tue));
        Assert.True(DayNotes.Mentions("Mon: a\nTue: #12 x", Tue, 12));
        Assert.False(DayNotes.Mentions("Mon: #12\nTue: #123 x", Tue, 12));
        Assert.Equal("Tue: see Mon notes", DayNotes.With(null, Tue, "see Mon: notes"));
        Assert.Null(DayNotes.With("Tue: a", Tue, "b"));
        Assert.Null(DayNotes.With("Mon: " + new string('x', 2040), Tue, "too long now"));
    }

    // ---------------- saving ----------------

    /// <summary>A timesheet that can misbehave in the ways a real one might.</summary>
    private sealed class Server(IReadOnlyList<SheetLine> lines) : ITimesheetSource
    {
        public IReadOnlyList<SheetLine> Lines { get; set; } = lines;
        public int Saves { get; private set; }
        public Exception? Fails { get; init; }
        public bool SavesAnyway { get; init; }
        public bool LosesALine { get; init; }
        public bool Unowned { get; init; }
        public string? CannotSave { get; init; }

        public bool KnowsProjectLinks => true;

        public Task SaveAsync(string no, IReadOnlyList<SheetLine> open, CancellationToken ct)
        {
            Saves++;
            var next = 90000;
            if (Fails is null || SavesAnyway)
                Lines = [.. Lines.Where(l => l.Status != LineStatus.Open), .. open.Skip(LosesALine ? 1 : 0).Select(l => l.LineNo == 0 ? l with { LineNo = next++ } : l)];
            return Fails is null ? Task.CompletedTask : Task.FromException(Fails);
        }

        public Task<IReadOnlyList<SheetLine>> GetLinesAsync(string no, CancellationToken ct) => Task.FromResult(Lines);
        public Task<IReadOnlyList<WeekSheet>> GetWeeksAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WeekSheet>>(Unowned ? [] : [new("TS1", Mon, Mon.AddDays(6))]);
        public Task<EmployeeInfo> GetEmployeeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlySet<DateOnly>?> GetHolidaysAsync(DateOnly from, DateOnly to, CancellationToken ct) => throw new NotSupportedException();
        public Task<LineNames?> GetNamesAsync(IReadOnlyCollection<SheetLine> l, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<LinkedProject>> GetProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<BcTask>> GetProjectTasksAsync(IReadOnlyCollection<string> nos, CancellationToken ct) => throw new NotSupportedException();
    }

    private static readonly SheetLine[] Before = [Line(10000, "14", LineStatus.Open, "Mon: Break", (0, 1)), Line(20000, "720", LineStatus.Submitted, null, (0, 1))];
    private static readonly Addition New = new(1, Tue, 3);
    private static Task<SaveResult> SaveAsync(Server server, params Addition[] additions) =>
        new SaveService(server).SaveAsync(With(Before, additions), default);

    [Fact]
    public async Task A_save_adds_the_hours_and_keeps_the_rest()
    {
        var server = new Server(Before);
        var result = await SaveAsync(server, New);
        Assert.Null(result.Problem);
        Assert.Equal([New], result.Saved);
        Assert.Equal(3, server.Lines.Count);

        // Pressing Save on the old page again changes nothing.
        Assert.Contains("changed since you opened it", (await SaveAsync(server, New)).Problem);
        Assert.Equal(1, server.Saves);
    }

    [Fact]
    public async Task Nothing_is_sent_when_something_is_wrong_beforehand()
    {
        async Task Refused(Server server, string reason, params Addition[] additions)
        {
            var result = await SaveAsync(server, additions);
            Assert.Contains(reason, result.Problem);
            Assert.Empty(result.Saved);
            Assert.Equal(0, server.Saves);
        }

        await Refused(new Server(Before) { CannotSave = "Switched off." }, "Switched off.", New);
        await Refused(new Server(Before) { Unowned = true }, "changed", New);
        await Refused(new Server([Before[1]]), "changed", New);
        await Refused(new Server(Before), "nothing to save");
        await Refused(new Server(Before), "no timesheet for", New with { Date = Mon.AddDays(8) });
        await Refused(new Server(Before), "Choose a project task for #7", New with { TaskId = 7 });
    }

    [Fact]
    public async Task The_timesheet_decides_whether_a_failed_answer_was_a_save()
    {
        var lost = new UserFacingException("Business Central took too long to answer.");
        Assert.Null((await SaveAsync(new Server(Before) { Fails = lost, SavesAnyway = true }, New)).Problem);

        var refused = await SaveAsync(new Server(Before) { Fails = lost }, New);
        Assert.Contains("Nothing was saved. Business Central took too long", refused.Problem);
        Assert.Empty(refused.Saved);
    }

    [Fact]
    public async Task A_line_that_went_missing_is_reported() =>
        Assert.Contains("not what the app expected", (await SaveAsync(new Server(Before) { LosesALine = true }, New)).Problem);
}
