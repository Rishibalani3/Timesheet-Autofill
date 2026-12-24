using System.Net;
using System.Text;
using TimesheetAutofill.Clients;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

/// <summary>Answers requests by the first path fragment that fits, and remembers what was asked.</summary>
public sealed class FakeServer(params (string Path, HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
{
    public List<string> Asked { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
        lock (Asked) Asked.Add($"{request.Method} {url}");
        var (_, status, body) = answers.First(a => url.Contains(a.Path));
        return Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, body.StartsWith('<') ? "text/html" : "application/json")
        });
    }
}

public class BcClientTests
{
    private const string Me = """{"value":[{"No":"E1","Resource":"R1","Email":"me@x.com","Status":"Active","TimeZone":"America/Toronto","HolidayZone":"ON"}]}""";
    private const string Sheets = """{"value":[{"SheetNo":"TS1","FirstDay":"2026-11-30","LastDay":"2026-12-06","Resource":"R1"}]}""";

    /// <summary>Made-up names, in the form used by the settings.</summary>
    public static readonly Dictionary<string, string> Settings = new()
    {
        ["BC_SERVICE_EMPLOYEES"] = "People: No, Resource, Email, Status, TimeZone, HolidayZone",
        ["BC_SERVICE_TIMESHEETS"] = "Sheets: SheetNo, FirstDay, LastDay, Resource",
        ["BC_SERVICE_LINES"] = "Lines: Sheet, Line, Status, Description, Project, Task",
        ["BC_SERVICE_LINE_HOURS"] = "LineHours: Sheet, Line, Date, Hours",
        ["BC_SERVICE_TASKS"] = "Tasks: Project, TaskNo, Name, Kind, DevOpsId",
        ["BC_SERVICE_PROJECTS"] = "Projects: No, Description, Blocked, Status",
        ["BC_SERVICE_CALENDARS"] = "Calendars: Code, Year, Zone",
        ["BC_SERVICE_HOLIDAYS"] = "Holidays: Code, Date",
        ["BC_SERVICE_WORKING_HOURS"] = "DayLengths: Zone, Length"
    };

    private static readonly BcServices Names = BcServices.Load((name, words) => new BcService(Settings[name], words));

    private static (string, HttpStatusCode, string) Ok(string path, string body) => (path, HttpStatusCode.OK, body);

    private static (BcClient, FakeServer) Bc(params (string, HttpStatusCode, string)[] answers)
    {
        var server = new FakeServer(
            [.. answers, Ok("/oauth2/", """{"access_token":"t","expires_in":3600}"""), Ok("/People?", Me)]);
        return (new BcClient(new HttpClient(server), new BcOptions("tenant", "Test", "O'Neil Ltd", "id", "secret", "E1", Names),
            new BcTokenCache(), TimeProvider.System), server);
    }

    private static async Task<string> ErrorAsync(Func<Task> act) => (await Assert.ThrowsAsync<UserFacingException>(act)).Message;

    [Fact]
    public async Task The_employee_is_read_with_only_the_needed_fields_and_one_sign_in()
    {
        var (bc, server) = Bc(Ok("/DayLengths?", """{"value":[{"Zone":"ON","Length":7.5}]}"""));

        Assert.Equal(new EmployeeInfo("E1", "me@x.com", "America/Toronto", 7.5m), await bc.GetEmployeeAsync(default));

        Assert.Single(server.Asked, a => a.StartsWith("POST"));
        var asked = Assert.Single(server.Asked, a => a.Contains("/People?"));
        Assert.Contains("Company('O''Neil Ltd')", asked);
        Assert.Contains("$select=No,Resource,Email,Status,TimeZone,HolidayZone&", asked);
        Assert.Contains("No eq 'E1'", asked);
    }

    [Theory]
    [InlineData("""{"value":[]}""", "no employee")]
    [InlineData("""{"value":[{"No":"E1","Resource":"R1","Status":"Inactive"}]}""", "not active")]
    [InlineData("""{"value":[{"No":"E1","Resource":"","Status":"Active"}]}""", "no resource number")]
    public async Task An_employee_that_cannot_be_used_stops_the_app(string answer, string reason)
    {
        var (bc, _) = Bc(Ok("/People?", answer));
        Assert.Contains(reason, await ErrorAsync(() => bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default)));
    }

    [Fact]
    public async Task Another_persons_timesheet_is_refused()
    {
        var (bc, server) = Bc(Ok("/Sheets?", Sheets.Replace("R1", "R2")));
        Assert.Contains("someone else", await ErrorAsync(() => bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default)));

        // Nor can one be opened by its number alone.
        Assert.Contains("someone else", await ErrorAsync(() => bc.GetEntriesAsync("TS1", default)));
        Assert.DoesNotContain(server.Asked, a => a.Contains("/Lines?"));
    }

    [Fact]
    public async Task Entries_join_lines_to_their_hours_and_keep_leave()
    {
        var (bc, server) = Bc(
            Ok("/Sheets?", Sheets),
            Ok("/Lines?", """
                {"value":[{"Sheet":"TS1","Line":10000,"Status":"Submitted","Description":"Build","Project":"P1","Task":"10"},
                          {"Sheet":"TS1","Line":20000,"Status":"Open","Description":"Vacation","Project":"","Task":""}]}
                """),
            Ok("/LineHours?", """
                {"value":[{"Sheet":"TS1","Line":10000,"Date":"2026-12-01","Hours":3.5},
                          {"Sheet":"TS1","Line":20000,"Date":"2026-12-02","Hours":4}]}
                """));

        var week = Assert.Single(await bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default));
        Assert.Equal(
            [new(new(2026, 12, 1), "P1", "10", 3.5m, LineStatus.Submitted, "Build"),
             new DayEntry(new(2026, 12, 2), "", "", 4, LineStatus.Open, "Vacation")],
            await bc.GetEntriesAsync(week.TimesheetNo, default));
        Assert.Contains(server.Asked, a => a.Contains("Resource eq 'R1' and FirstDay le 2026-12-08 and LastDay ge 2026-12-01"));
        Assert.All(server.Asked, a => Assert.True(a.StartsWith("GET") || a.Contains("/oauth2/")));
    }

    [Fact]
    public async Task Tasks_are_found_by_devops_id_with_headings_dropped_and_closed_projects_marked()
    {
        var (bc, server) = Bc(
            Ok("/Tasks?", """
                {"value":[{"Project":"P1","TaskNo":"10","Name":"Build","Kind":"Posting","DevOpsId":7},
                          {"Project":"P1","TaskNo":"09","Name":"Story","Kind":"Begin-Total","DevOpsId":7},
                          {"Project":"P2","TaskNo":"20","Name":"Old","Kind":"Posting","DevOpsId":8},
                          {"Project":"P3","TaskNo":"30","Name":"Held","Kind":"Posting","DevOpsId":9}]}
                """),
            Ok("/Projects?", """
                {"value":[{"No":"P1","Description":"Portal","Blocked":"_x0020_","Status":"Open"},
                          {"No":"P2","Description":"Done","Blocked":" ","Status":"Completed"},
                          {"No":"P3","Description":"Hold","Blocked":"All","Status":"Open"}]}
                """));

        Assert.Equal(
            [new(7, "P1", "Portal", "10", "Build"), new(8, "P2", "Done", "20", "Old", false), new BcTask(9, "P3", "Hold", "30", "Held", false)],
            await bc.GetTasksAsync([7, 8, 9], default));
        Assert.Contains(server.Asked, a => a.Contains("DevOpsId eq 7 or DevOpsId eq 8"));
        Assert.Empty(await bc.GetTasksAsync([], default));
    }

    [Fact]
    public async Task Long_answers_are_read_to_the_end_but_never_from_another_site()
    {
        string First(string host) => $$"""{"value":[],"@odata.nextLink":"https://{{host}}/page2"}""";

        var (bc, _) = Bc(Ok("/Sheets?", First("api.businesscentral.dynamics.com")), Ok("/page2", Sheets));
        Assert.Single(await bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default));

        (bc, var server) = Bc(Ok("/Sheets?", First("evil.test")), Ok("/page2", Sheets));
        await ErrorAsync(() => bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default));
        Assert.DoesNotContain(server.Asked, a => a.Contains("page2"));
    }

    [Fact]
    public async Task Holidays_come_from_every_year_of_the_period()
    {
        var (bc, server) = Bc(
            Ok("/Calendars?", """{"value":[{"Code":"C26"},{"Code":"C27"}]}"""),
            Ok("/Holidays?", """{"value":[{"Date":"2026-12-25"},{"Date":"2027-01-01"},{"Date":"0001-01-01"}]}"""));

        Assert.Equal([new(2026, 12, 25), new DateOnly(2027, 1, 1)],
            (await bc.GetHolidaysAsync(new(2026, 12, 21), new(2027, 1, 5), default))!.Order());
        Assert.Contains(server.Asked, a => a.Contains("Zone eq 'ON' and (Year eq 2026 or Year eq 2027)"));
    }

    [Fact]
    public async Task An_unreadable_calendar_is_not_an_empty_one()
    {
        var (bc, _) = Bc(("/Calendars?", HttpStatusCode.NotFound, "{}"));
        Assert.Null(await bc.GetHolidaysAsync(new(2026, 12, 1), new(2026, 12, 8), default));
    }

    [Theory]
    [InlineData(7000222, "expired")]
    [InlineData(700016, "BC_CLIENT_ID")]
    public async Task A_refused_sign_in_is_explained_without_repeating_microsofts_text(int code, string reason)
    {
        var (bc, _) = Bc(("/oauth2/", HttpStatusCode.Unauthorized, $$"""{"error_codes":[{{code}}],"error_description":"private-id"}"""));
        var error = await ErrorAsync(() => bc.GetEmployeeAsync(default));
        Assert.Contains(reason, error);
        Assert.DoesNotContain("private-id", error);
    }

    [Fact]
    public async Task Missing_permission_in_business_central_is_explained()
    {
        var (bc, _) = Bc(("/People?", HttpStatusCode.Forbidden, "{}"));
        Assert.Contains("permission", await ErrorAsync(() => bc.GetEmployeeAsync(default)));
    }
}

public class DevOpsClientTests
{
    private const string Repositories = """
        {"value":[{"id":"r1","name":"One","defaultBranch":"refs/heads/main"},
                  {"id":"r2","name":"Two","defaultBranch":"refs/heads/main"},
                  {"id":"r3","name":"Empty"}]}
        """;

    private static (string, HttpStatusCode, string) Ok(string path, string body) => (path, HttpStatusCode.OK, body);

    private static Task<DevOpsActivity> RunAsync(FakeServer server) =>
        new DevOpsClient(new HttpClient(server), new DevOpsOptions("org", "pat", ["Custom.Hours"], ["Custom.BugHours"]))
            .GetActivityAsync("me@x.com", new(2026, 12, 14), new(2026, 12, 18),
                TimeZoneInfo.FindSystemTimeZoneById("America/Toronto"), default);

    [Fact]
    public async Task Only_my_updates_and_my_commits_count_on_my_local_day()
    {
        var activity = await RunAsync(new FakeServer(
            Ok("/wiql", """{"workItems":[{"id":1}]}"""),
            // Created by me on the 14th, updated by me at 21:00 Toronto time on the 15th, then by someone else.
            Ok("/workItems/1/updates", """
                {"value":[
                  {"rev":1,"revisedBy":{"uniqueName":"me@x.com"},"fields":{"System.ChangedDate":{"newValue":"2026-12-14T15:00:00Z"}}},
                  {"rev":2,"revisedBy":{"uniqueName":"ME@x.com"},"fields":{"System.ChangedDate":{"newValue":"2026-12-16T02:00:00Z"}}},
                  {"rev":3,"revisedBy":{"uniqueName":"other@x.com"},"fields":{"System.ChangedDate":{"newValue":"2026-12-17T15:00:00Z"}}}]}
                """),
            Ok("/r1/commits", """
                {"value":[
                  {"author":{"email":"me@x.com","date":"2026-12-15T15:00:00Z"},"comment":"Fix #2","workItems":[{"id":"1"}]},
                  {"author":{"email":"other@x.com","date":"2026-12-16T15:00:00Z"},"comment":"#1"}]}
                """),
            ("/r2/commits", HttpStatusCode.InternalServerError, "{}"),
            Ok("/repositories?", Repositories),
            Ok("/workitems?ids", """
                {"value":[
                  {"id":1,"fields":{"System.WorkItemType":"Task","System.Title":"T1","Custom.Hours":12}},
                  {"id":2,"fields":{"System.WorkItemType":"Bug","System.Title":"B2","Custom.BugHours":"4.5"}},
                  null]}
                """)));

        var day = Assert.Single(activity.ByDay);
        Assert.Equal(new DateOnly(2026, 12, 15), day.Key);
        Assert.Equal(
            [new(1, "T1", 12, Evidence.TaskUpdate | Evidence.Commit), new WorkedTask(2, "B2", 4.5m, Evidence.Commit)], day.Value);
        Assert.Contains("Two", Assert.Single(activity.Warnings));
    }

    [Fact]
    public async Task Missing_estimates_are_pointed_out()
    {
        var activity = await RunAsync(new FakeServer(
            Ok("/wiql", """{"workItems":[]}"""),
            Ok("/commits", """{"value":[{"author":{"email":"me@x.com","date":"2026-12-15T15:00:00Z"},"comment":"#1"}]}"""),
            Ok("/repositories?", Repositories),
            Ok("/workitems?ids", """{"value":[{"id":1,"fields":{"System.WorkItemType":"Task","System.Title":"T1"}}]}""")));

        Assert.Contains("DEVOPS_TASK_ESTIMATE_FIELDS", Assert.Single(activity.Warnings));
    }

    private static async Task<string> RefusalAsync(string pat, params (string, HttpStatusCode, string)[] answers)
    {
        var client = new DevOpsClient(new HttpClient(new FakeServer(answers)), new DevOpsOptions("org", pat, [], [], "the .env file"));
        return (await Assert.ThrowsAsync<UserFacingException>(() => client.GetActivityAsync(
            "me@x.com", new(2026, 12, 14), new(2026, 12, 18), TimeZoneInfo.Utc, default))).Message;
    }

    private static readonly string Pat = new('a', 84);

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "", "status 401)")]
    [InlineData(HttpStatusCode.Redirect, "", "status 302, sign-in page")]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation, "<html>Sign in</html>", "status 203, sign-in page")]
    [InlineData(HttpStatusCode.OK, "<html>Sign in</html>", "status 200, sign-in page")]
    public async Task A_refused_token_says_what_was_read_and_where_the_token_came_from(HttpStatusCode status, string body, string shown)
    {
        var error = await RefusalAsync(Pat, ("", status, body));
        Assert.All([shown, "work items", "Work Items (Read)", "the .env file"], text => Assert.Contains(text, error));
        Assert.DoesNotContain(Pat, error);
        Assert.DoesNotContain("length", error);
    }

    [Fact]
    public async Task A_token_that_may_not_read_code_is_told_apart()
    {
        var error = await RefusalAsync(Pat, Ok("/wiql", """{"workItems":[]}"""), ("/repositories?", HttpStatusCode.Forbidden, "{}"));
        Assert.Contains("code repositories (status 403)", error);
        Assert.Contains("Code (Read)", error);
    }

    /// <summary>Azure DevOps answers an unknown organization with a web page too.</summary>
    [Fact]
    public async Task A_wrong_organization_is_not_blamed_on_the_token()
    {
        var error = await RefusalAsync(Pat, ("", HttpStatusCode.NotFound, "<html>Not found</html>"));
        Assert.Contains("DEVOPS_ORGANIZATION", error);
        Assert.DoesNotContain("DEVOPS_PAT", error);
    }

    [Theory]
    [InlineData("abc", "part of it may be missing")]
    [InlineData("abc def", "a space or a symbol")]
    public async Task A_badly_copied_token_is_pointed_out_without_showing_it(string pat, string hint)
    {
        var error = await RefusalAsync(pat, ("", HttpStatusCode.Unauthorized, ""));
        Assert.Contains(hint, error);
        Assert.DoesNotContain(pat, error);
    }

    [Theory]
    [InlineData("""{"authenticatedUser":{"properties":{"Account":{"$type":"System.String","$value":"me@x.com"}}}}""", "me@x.com")]
    [InlineData("""{"authenticatedUser":{}}""", null)]
    public async Task The_owner_of_the_token_is_found_when_devops_says(string answer, string? email) =>
        Assert.Equal(email, await new DevOpsClient(new HttpClient(new FakeServer(Ok("/connectionData", answer))),
            new DevOpsOptions("org", "pat", [], [])).GetAccountEmailAsync(default));
}
