using TimesheetAutofill.Clients;
using TimesheetAutofill.Core;
using TimesheetAutofill.Web;

namespace TimesheetAutofill.Tests;

public class AppTests
{
    private static AppSettings Load(params (string Name, string Value)[] set) =>
        AppSettings.Load(name => set.FirstOrDefault(s => s.Name == name).Value);

    [Fact]
    public void Everything_missing_is_listed_at_once()
    {
        var message = Assert.Throws<UserFacingException>(() => Load()).Message;
        Assert.All(["BC_TENANT_ID", "BC_ENVIRONMENT", "BC_COMPANY", "BC_CLIENT_ID", "BC_CLIENT_SECRET", "BC_EMPLOYEE_NO", "BC_SERVICE_TASKS", "DEVOPS_ORGANIZATION", "DEVOPS_PAT"], name => Assert.Contains(name, message));
    }

    [Fact]
    public void A_hosted_copy_needs_an_access_key()
    {
        Assert.Throws<UserFacingException>(() => Load(("DEMO_MODE", "true"), ("APP_HOSTED", "true"), ("APP_ACCESS_KEY", "short")));
        Assert.True(Load(("DEMO_MODE", "true"), ("APP_HOSTED", "true"), ("APP_ACCESS_KEY", "0123456789abcdef")).Hosted);
    }

    /// <summary>Every required setting, with one of them replaced.</summary>
    internal static AppSettings LoadWith(string name, string value)
    {
        var all = new Dictionary<string, string>(BcClientTests.Settings)
        {
            ["BC_TENANT_ID"] = "t", ["BC_ENVIRONMENT"] = "e", ["BC_COMPANY"] = "c", ["BC_CLIENT_ID"] = "i",
            ["BC_CLIENT_SECRET"] = "s", ["BC_EMPLOYEE_NO"] = "E1", ["DEVOPS_ORGANIZATION"] = "o", ["DEVOPS_PAT"] = "p",
            [name] = value
        };
        return AppSettings.Load(all.GetValueOrDefault);
    }

    [Theory]
    [InlineData("example.onmicrosoft.com", true)]
    [InlineData("https://example.com/x", false)]
    [InlineData("../other", false)]
    public void The_tenant_must_be_an_id_or_a_domain(string tenant, bool accepted)
    {
        if (accepted) Assert.Equal(tenant, LoadWith("BC_TENANT_ID", tenant).Bc!.TenantId);
        else Assert.Throws<UserFacingException>(() => LoadWith("BC_TENANT_ID", tenant));
    }

    [Fact]
    public void Business_central_names_come_from_the_settings()
    {
        var holidays = LoadWith("BC_SERVICE_HOLIDAYS", " Days : A , B_2 ").Bc!.Services.Holidays;
        Assert.Equal(("Days", "A", "B_2"), (holidays.Name, holidays["code"], holidays["date"]));
    }

    [Theory]
    [InlineData("Days")]
    [InlineData("Days: A")]
    [InlineData("Days: A, B, C")]
    [InlineData("Days: A, B&$top=1")]
    [InlineData("../Days: A, B")]
    public void A_service_with_missing_or_unsafe_names_is_explained(string value) =>
        Assert.Contains("BC_SERVICE_HOLIDAYS must be a service name, a colon, then the names of these fields: code, date",
            Assert.Throws<UserFacingException>(() => LoadWith("BC_SERVICE_HOLIDAYS", value)).Message);

    [Fact]
    public void Saving_needs_its_own_settings()
    {
        AppSettings With(params (string, string)[] set)
        {
            var all = new Dictionary<string, string>(BcClientTests.Settings)
            {
                ["BC_TENANT_ID"] = "t", ["BC_ENVIRONMENT"] = "Test", ["BC_COMPANY"] = "c", ["BC_CLIENT_ID"] = "i",
                ["BC_CLIENT_SECRET"] = "s", ["BC_EMPLOYEE_NO"] = "E1", ["DEVOPS_ORGANIZATION"] = "o", ["DEVOPS_PAT"] = "p"
            };
            foreach (var (name, value) in set) all[name] = value;
            return AppSettings.Load(all.GetValueOrDefault);
        }

        Assert.Null(With().Bc!.SaveTo);
        var error = Assert.Throws<UserFacingException>(() => With(("BC_SAVE_TO", "Test"))).Message;
        Assert.Contains("BC_SERVICE_SAVE", error);
        Assert.Contains("BC_SERVICE_LINES", error);
        Assert.Equal("Post", With(("BC_SAVE_TO", "Test"), ("BC_SERVICE_SAVE", BcClientTests.SaveNames),
            ("BC_SERVICE_LINES", BcClientTests.AllLineNames)).Bc!.Saving!.Name);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("name/")]
    [InlineData("name/project")]
    [InlineData("https://dev.azure.com/name/project/_workitems")]
    [InlineData("dev.azure.com/name")]
    [InlineData("https://name.visualstudio.com/project")]
    public void An_organization_can_be_given_as_its_address(string value) =>
        Assert.Equal("name", LoadWith("DEVOPS_ORGANIZATION", value).DevOps!.Organization);

    [Fact]
    public void Env_files_allow_notes_quotes_and_equals_signs() =>
        Assert.Equal([("A", "1"), ("B", "x y"), ("C", "p=q"), ("D", ""), ("E", "abc"), ("F", "a #b"), ("G", "a#b"), ("H", "")],
            EnvFile.Parse(["# note", "", "A=1", " B = \"x y\"", "C=p=q", "D=", "E=abc # my token", "F='a #b' # note", "G=a#b", "H= # note"]));

    [Fact]
    public void Env_files_say_which_value_was_used_and_never_show_it()
    {
        var computer = new Dictionary<string, string> { ["OLD"] = "from-computer", ["SAME"] = "same", ["EMPTY"] = "" };
        var file = EnvFile.Apply(
            ["OLD=from-file", "SAME=same", "EMPTY=filled", "TWICE=first", "TWICE=second", "TWICE="],
            computer.GetValueOrDefault, (name, value) => computer[name] = value);

        Assert.Equal(("from-computer", "filled", "second"), (computer["OLD"], computer["EMPTY"], computer["TWICE"]));
        Assert.Contains("replaced a different value in .env", file.SourceOf("OLD"));
        Assert.Equal("the .env file", file.SourceOf("EMPTY"));
        Assert.Equal(2, file.Warnings.Count);
        Assert.DoesNotContain(file.Warnings, w => w.Contains("from-") || w.Contains("second"));
    }

    [Fact]
    public async Task The_demo_shows_a_week_that_can_be_filled()
    {
        var clock = new Fixed(new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var demo = new DemoData(clock);
        var week = await new ReportService(demo, demo, new ReportOptions(null, null, null), clock).RunAsync(null, default);

        Assert.Empty(week.Warnings);
        Assert.True(week.HasTimesheet);
        Assert.Equal(["Harbour Portal", "Northwind Stock", "Northwind Stock"], week.Lines.Select(l => l.Project));
        Assert.Equal([8m, 4m, 0m, 0m], week.Days.Take(4).Select(d => d.Logged));
        Assert.Equal([2417, 2436, 2444, 2425, 2431, 2440], week.Offers.Select(o => o.Task.Id));
        Assert.Equal(DayState.Holiday, week.Days[4].State);

        var draft = Draft.From(week).Fill(_ => 0).Draft;
        Assert.All(week.Days, d => Assert.Equal(0, draft.Missing(d)));
    }

    [Fact]
    public async Task Missing_employee_details_are_reported_not_hidden()
    {
        var clock = new Fixed(new(2027, 1, 5, 12, 0, 0, TimeSpan.Zero));
        var week = await new ReportService(new Bare(), new DemoData(clock), new ReportOptions("me@x.com", null, null), clock)
            .RunAsync(new(2026, 12, 30), default);

        Assert.Equal((new DateOnly(2026, 12, 28), 8m), (week.Start, week.Days[0].FullDay));
        Assert.False(week.HasTimesheet);
        Assert.Contains(week.Warnings, w => w.Contains("working hours"));
        Assert.Contains(week.Warnings, w => w.Contains("time zone"));
        Assert.Contains(week.Warnings, w => w.Contains("Project names"));
        Assert.Contains(week.Warnings, w => w.Contains("no holiday calendar for 2026"));
        Assert.DoesNotContain(week.Warnings, w => w.Contains("no holiday calendar for 2027"));
    }

    [Fact]
    public async Task A_devops_account_of_someone_else_stops_the_report()
    {
        var clock = new Fixed(new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        Task<WeekReport> Run(string? devOpsEmail) => new ReportService(
                new Bare("other@example.com"), new DemoData(clock), new ReportOptions(devOpsEmail, null, null), clock)
            .RunAsync(null, default);

        Assert.Contains("BC_EMPLOYEE_NO", (await Assert.ThrowsAsync<UserFacingException>(() => Run(null))).Message);
        Assert.NotEmpty((await Run("demo@example.com")).Days);
    }

    private sealed class Fixed(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Bare(string? email = null) : ITimesheetSource
    {
        public Task<EmployeeInfo> GetEmployeeAsync(CancellationToken ct) => Task.FromResult(new EmployeeInfo("E1", email, null, null));
        public Task<IReadOnlySet<DateOnly>?> GetHolidaysAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<DateOnly>?>(new HashSet<DateOnly> { new(2027, 1, 1) });
        public Task<IReadOnlyList<WeekSheet>> GetWeeksAsync(DateOnly from, DateOnly to, CancellationToken ct) => Task.FromResult<IReadOnlyList<WeekSheet>>([]);
        public Task<IReadOnlyList<SheetLine>> GetLinesAsync(string no, CancellationToken ct) => Task.FromResult<IReadOnlyList<SheetLine>>([]);
        public Task<LineNames?> GetNamesAsync(IReadOnlyCollection<SheetLine> lines, CancellationToken ct) => Task.FromResult<LineNames?>(null);
        public Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<BcTask>>([]);
        public Task<IReadOnlyList<BcTask>> GetProjectTasksAsync(IReadOnlyCollection<string> nos, CancellationToken ct) => Task.FromResult<IReadOnlyList<BcTask>>([]);
        public string? CannotSave => "No.";
        public bool KnowsProjectLinks => true;
        public Task SaveAsync(string no, IReadOnlyList<SheetLine> lines, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<LinkedProject>> GetProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<LinkedProject>>([]);
    }
}
