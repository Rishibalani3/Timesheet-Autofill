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
    private static AppSettings LoadWith(string name, string value)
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
    public async Task The_demo_shows_one_of_each_situation()
    {
        var clock = new Fixed(new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        var demo = new DemoData(clock);
        var report = await new ReportService(demo, demo, new ReportOptions(null, null, null), clock).RunAsync(null, null, default);

        Assert.Empty(report.Warnings);
        Assert.Equal([6m, 2m], report.Days[0].Suggestions.Select(s => s.Hours));
        Assert.Equal(5m, report.Days[1].Suggested);
        Assert.Equal(2m, report.Days[1].Suggestions.Single().LoggedElsewhere);
        Assert.Contains(report.Days[1].LeftOut, l => l.Reason.Contains("Already filled"));
        Assert.Equal(DayState.Locked, report.Days[2].State);
        Assert.Equal(DayState.Holiday, report.Days[4].State);
    }

    [Fact]
    public async Task Missing_employee_details_are_reported_not_hidden()
    {
        var clock = new Fixed(new(2027, 1, 5, 12, 0, 0, TimeSpan.Zero));
        var report = await new ReportService(new Bare(), new DemoData(clock), new ReportOptions("me@x.com", null, null), clock)
            .RunAsync(null, null, default);

        Assert.Equal(8, report.Days[0].FullDay);
        Assert.False(report.Days[0].HasTimesheet);
        Assert.Contains(report.Warnings, w => w.Contains("working hours"));
        Assert.Contains(report.Warnings, w => w.Contains("time zone"));
        Assert.Contains(report.Warnings, w => w.Contains("no holiday calendar for 2026"));
        Assert.DoesNotContain(report.Warnings, w => w.Contains("no holiday calendar for 2027"));
    }

    [Fact]
    public async Task A_devops_account_of_someone_else_stops_the_report()
    {
        var clock = new Fixed(new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        Task<Report> Run(string? devOpsEmail) => new ReportService(
                new Bare("other@example.com"), new DemoData(clock), new ReportOptions(devOpsEmail, null, null), clock)
            .RunAsync(null, null, default);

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
        public Task<IReadOnlyList<DayEntry>> GetEntriesAsync(string no, CancellationToken ct) => Task.FromResult<IReadOnlyList<DayEntry>>([]);
        public Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<BcTask>>([]);
    }
}
