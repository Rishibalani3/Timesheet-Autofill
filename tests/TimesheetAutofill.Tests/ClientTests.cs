using System.Net;
using System.Text;
using TimesheetAutofill.Clients;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

/// <summary>Answers requests by the first path fragment that fits, and remembers what was asked.</summary>
public sealed class FakeServer(params (string Path, HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
{
    public List<string> Asked { get; } = [];
    public string? LastBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
        lock (Asked) Asked.Add($"{request.Method} {url}");
        var (_, status, body) = answers.First(a => url.Contains(a.Path));
        if (request.Content is not null) LastBody = await request.Content.ReadAsStringAsync(ct);
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, body.StartsWith('<') ? "text/html" : "application/json")
        };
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

    public const string AllLineNames = "Lines: Sheet, Line, Status, Description, Project, Task, Kind, LongText, Absence";
    public const string SaveNames = "Post: json, no, rows, Line, Kind, Text, LongText, Project, Task, Absence, days, Date, Hours";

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

    [Theory]
    [InlineData("Projects: No, Description, Blocked, Status", 1)]
    [InlineData("Projects: No, Description, Blocked, Status, EpicId", 2)]
    public async Task Projects_are_found_by_story_and_by_epic_when_its_field_is_set(string setting, int found)
    {
        var server = new FakeServer(Ok("/oauth2/", """{"access_token":"t","expires_in":3600}"""),
            Ok("/Tasks?", """{"value":[{"Project":"P1","TaskNo":"00100","Name":"Story","Kind":"Begin-Total","DevOpsId":70}]}"""),
            Ok("EpicId eq", """{"value":[{"No":"P2","Description":"Stock","Status":"Open","EpicId":90}]}"""),
            Ok("/Projects?", """{"value":[{"No":"P1","Description":"Portal","Status":"Open"}]}"""));
        var names = BcServices.Load((name, words) => new BcService(name == "BC_SERVICE_PROJECTS" ? setting : Settings[name], words));
        var bc = new BcClient(new HttpClient(server), new BcOptions("tenant", "Test", "X", "id", "secret", "E1", names), new BcTokenCache(), TimeProvider.System);

        LinkedProject[] both = [new(70, "P1", "Portal"), new(90, "P2", "Stock")];
        Assert.Equal(both.Take(found), await bc.GetProjectsAsync([70, 90], default));
    }

    private static (BcClient, FakeServer) Saver(string environment, string saveTo, params (string, HttpStatusCode, string)[] answers)
    {
        var server = new FakeServer([.. answers, Ok("/oauth2/", """{"access_token":"t","expires_in":3600}"""), Ok("/People?", Me), Ok("/Sheets?", Sheets)]);
        var names = BcServices.Load((name, words) => new BcService(name == "BC_SERVICE_LINES" ? AllLineNames : Settings[name], words));
        return (new BcClient(new HttpClient(server), new BcOptions("tenant", environment, "X", "id", "secret", "E1", names)
            { SaveTo = saveTo, Saving = BcServices.LoadSaving((_, words) => new BcService(SaveNames, words)) },
            new BcTokenCache(), TimeProvider.System), server);
    }

    [Fact]
    public async Task A_save_sends_every_field_in_the_form_business_central_expects()
    {
        var (bc, server) = Saver("Test", "test", Ok("/Sheets('TS1')/NAV.Post", """{"value":"ok"}"""),
            Ok("/Lines?", """{"value":[{"Sheet":"TS1","Line":10000,"Status":"Open","Kind":"Project","Description":"Dev","LongText":"Tue: a \"b\"","Project":"P1","Task":"10","Absence":""}]}"""),
            Ok("/LineHours?", """{"value":[{"Sheet":"TS1","Line":10000,"Date":"2026-12-01","Hours":3.5},{"Sheet":"TS1","Line":10000,"Date":"2026-12-02","Hours":0}]}"""));
        await bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default);
        await bc.SaveAsync("TS1", await bc.GetLinesAsync("TS1", default), default);

        var outer = System.Text.Json.JsonDocument.Parse(server.LastBody!).RootElement.GetProperty("json").GetString()!;
        var inner = System.Text.Json.JsonDocument.Parse(outer).RootElement.GetProperty("json").GetString()!;
        var sent = System.Text.Json.Nodes.JsonNode.Parse(inner);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(sent, System.Text.Json.Nodes.JsonNode.Parse("""
            {"no":"TS1","rows":[{"Line":"10000","Kind":"Project","Text":"Dev","LongText":"Tue: a \"b\"","Project":"P1","Task":"10","Absence":"",
              "days":[{"Date":"2026-12-01","Hours":3.5},{"Date":"2026-12-02","Hours":0}]}]}
            """)), inner);
    }

    [Theory]
    [InlineData("Production", "Production")]
    [InlineData("Live", "Test")]
    public async Task Nothing_is_sent_to_an_environment_that_is_not_allowed(string environment, string saveTo)
    {
        var (bc, server) = Saver(environment, saveTo);
        await bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default);
        Assert.NotNull(bc.CannotSave);
        await ErrorAsync(() => bc.SaveAsync("TS1", [], default));
        Assert.DoesNotContain(server.Asked, a => a.Contains("NAV."));
    }

    [Fact]
    public async Task A_refused_save_gives_the_reason_and_is_never_repeated()
    {
        var (bc, server) = Saver("Test", "Test",
            ("NAV.Post", HttpStatusCode.ServiceUnavailable, """{"error":{"message":"Project P1 is closed.  CorrelationId:  abc."}}"""));
        Assert.Contains("someone else", await ErrorAsync(() => bc.SaveAsync("TS1", [], default)));
        await bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default);
        Assert.EndsWith("Project P1 is closed.", await ErrorAsync(() => bc.SaveAsync("TS1", [], default)));
        Assert.Single(server.Asked, a => a.Contains("NAV."));
    }

    [Fact]
    public async Task Another_persons_timesheet_is_refused()
    {
        var (bc, server) = Bc(Ok("/Sheets?", Sheets.Replace("R1", "R2")));
        Assert.Contains("someone else", await ErrorAsync(() => bc.GetWeeksAsync(new(2026, 12, 1), new(2026, 12, 8), default)));

        // Nor can one be opened by its number alone.
        Assert.Contains("someone else", await ErrorAsync(() => bc.GetLinesAsync("TS1", default)));
        Assert.DoesNotContain(server.Asked, a => a.Contains("/Lines?"));
    }

    [Fact]
    public async Task Lines_are_joined_to_their_hours_and_leave_is_kept()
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
        var lines = await bc.GetLinesAsync(week.TimesheetNo, default);
        Assert.Equal([("P1", "10", "Build", LineStatus.Submitted), ("", "", "Vacation", LineStatus.Open)],
            lines.Select(l => (l.ProjectNo, l.TaskNo, l.Description!, l.Status)));
        Assert.Equal((3.5m, 0m, 4m), (lines[0].On(new(2026, 12, 1)), lines[0].On(new(2026, 12, 2)), lines[1].On(new(2026, 12, 2))));
        Assert.Contains(server.Asked, a => a.Contains("Resource eq 'R1' and FirstDay le 2026-12-08 and LastDay ge 2026-12-01"));
        Assert.All(server.Asked, a => Assert.True(a.StartsWith("GET") || a.Contains("/oauth2/")));
    }

    [Fact]
    public async Task Names_are_read_one_project_at_a_time_and_leave_needs_none()
    {
        SheetLine Line(string project, string task) => new("TS1", project, task, null, LineStatus.Open, new Dictionary<DateOnly, decimal>());
        var (bc, server) = Bc(
            Ok("/Tasks?", """{"value":[{"Project":"P1","TaskNo":"10","Name":"Meetings","Kind":"Posting"}]}"""),
            Ok("/Projects?", """{"value":[{"No":"P1","Description":"Portal","Status":"Open"},{"No":"P2","Description":"Stock","Status":"Completed"}]}"""));

        var names = await bc.GetNamesAsync([Line("P1", "10"), Line("P1", "11"), Line("P2", "20"), Line("", "")], default);
        Assert.Equal("Stock", names!.Projects["p2"]);
        Assert.Contains(names.Tasks, t => t == new BcTask(0, "P1", "Portal", "10", "Meetings"));
        Assert.Contains(server.Asked, a => a.EndsWith("Project eq 'P1' and (TaskNo eq '10' or TaskNo eq '11')"));
        Assert.Contains(server.Asked, a => a.EndsWith("Project eq 'P2' and (TaskNo eq '20')"));

        var (refused, _) = Bc(("/Projects?", HttpStatusCode.Forbidden, "{}"));
        Assert.Null(await refused.GetNamesAsync([Line("P1", "10")], default));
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

    private static readonly (string, HttpStatusCode, string) Fields = Ok("/fields?", """
        {"value":[{"name":"Completed Work","referenceName":"Microsoft.VSTS.Scheduling.CompletedWork","type":"double"},
                  {"name":"Estimated hours to complete","referenceName":"Custom.Left","type":"double"},
                  {"name":"Completed Work Date","referenceName":"Custom.Date","type":"dateTime"},
                  {"name":"Completed Hours","referenceName":"Custom.Done","type":"double"}]}
        """);

    private static Task<DevOpsActivity> RunAsync(params (string, HttpStatusCode, string)[] answers) =>
        new DevOpsClient(new HttpClient(new FakeServer([.. answers, Fields])), new DevOpsOptions("org", "pat", ["Custom.Hours"], ["Custom.BugHours"]))
            .GetActivityAsync("me@x.com", new(2026, 12, 14), new(2026, 12, 18),
                TimeZoneInfo.FindSystemTimeZoneById("America/Toronto"), default);

    [Fact]
    public async Task Parents_are_followed_to_the_top_and_shared_ones_are_read_once()
    {
        var server = new FakeServer(
            Ok("ids=1,2,3&", """{"value":[{"id":1,"fields":{"System.Parent":10}},{"id":2,"fields":{"System.Parent":10}},{"id":3,"fields":{}}]}"""),
            Ok("ids=10&", """{"value":[{"id":10,"fields":{"System.Parent":100}}]}"""),
            Ok("ids=100&", """{"value":[{"id":100,"fields":{}}]}"""));

        var parents = await new DevOpsClient(new HttpClient(server), new DevOpsOptions("org", "pat", [], [])).GetParentsAsync([1, 2, 3], default);
        Assert.Equal([10, 100], parents[1]);
        Assert.Equal([10, 100], parents[2]);
        Assert.Empty(parents[3]);
        Assert.Equal(3, server.Asked.Count);
    }

    [Fact]
    public async Task Only_my_updates_and_my_commits_count_on_my_local_day()
    {
        var activity = await RunAsync(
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
                """));

        var day = Assert.Single(activity.ByDay);
        Assert.Equal(new DateOnly(2026, 12, 15), day.Key);
        Assert.Equal(
            [new(1, "T1", 12, Evidence.TaskUpdate | Evidence.Commit), new WorkedTask(2, "B2", 4.5m, Evidence.Commit)], day.Value);
        Assert.Contains("Two", activity.Warnings[0]);
    }

    [Fact]
    public async Task Completed_hours_are_read_for_each_day_i_entered_them()
    {
        static string Update(int rev, string who, string day, string hours) =>
            $$$"""{"rev":{{{rev}}},"revisedBy":{"uniqueName":"{{{who}}}@x.com"},"fields":{"System.ChangedDate":{"newValue":"2026-12-{{{day}}}T15:00:00Z"},{{{hours}}}}}""";

        var activity = await RunAsync(
            Ok("/wiql", """{"workItems":[{"id":1},{"id":2}]}"""),
            Ok("/workItems/1/updates", $$"""
                {"value":[{{Update(1, "me", "14", "\"Custom.Done\":{\"newValue\":2}")}},
                          {{Update(2, "me", "15", "\"Custom.Done\":{\"oldValue\":2,\"newValue\":6}")}},
                          {{Update(3, "me", "15", "\"Custom.Done\":{\"oldValue\":6,\"newValue\":5}")}},
                          {{Update(4, "other", "16", "\"Custom.Done\":{\"oldValue\":5,\"newValue\":9}")}}]}
                """),
            Ok("/workItems/2/updates", $$"""{"value":[{{Update(2, "me", "16", "\"Microsoft.VSTS.Scheduling.CompletedWork\":{\"newValue\":1.5}")}}]}"""),
            Ok("/commits", """{"value":[]}"""),
            Ok("/repositories?", Repositories),
            Ok("/workitems?ids", """
                {"value":[{"id":1,"fields":{"System.WorkItemType":"Task","System.Title":"T1","Custom.Done":9,"Custom.Hours":4}},
                          {"id":2,"fields":{"System.WorkItemType":"Bug","System.Title":"B2","Microsoft.VSTS.Scheduling.CompletedWork":1.5}}]}
                """));

        Assert.Empty(activity.Warnings);
        Assert.Equal(
            [(14, 1, 9m, 2m), (15, 1, 9m, 3m), (16, 2, 1.5m, 1.5m)],
            activity.ByDay.OrderBy(d => d.Key).SelectMany(d => d.Value.Select(t => (d.Key.Day, t.Id, t.CompletedHours, t.CompletedThatDay))));
    }

    [Theory]
    [InlineData("Dev Completed", 6)]
    [InlineData("Percent completed", 2)]
    [InlineData("Completed Date", 2)]
    public async Task A_field_for_completed_hours_is_recognised_by_its_name(string name, int hours)
    {
        var activity = await RunAsync(
            Ok("/fields?", $$"""{"value":[{"name":"Completed by QA","referenceName":"Custom.Qa","type":"double"},{"name":"{{name}}","referenceName":"Custom.X","type":"double"}]}"""),
            Ok("/wiql", """{"workItems":[{"id":1}]}"""), Ok("/updates", """{"value":[]}"""), Ok("/commits", """{"value":[]}"""), Ok("/repositories?", Repositories),
            Ok("/workitems?ids", """
                {"value":[{"id":1,"fields":{"System.WorkItemType":"Task","System.Title":"T","System.AssignedTo":{"uniqueName":"me@x.com"},"Custom.X":6,"Custom.Qa":2}}]}
                """));
        Assert.Equal(hours, Assert.Single(activity.Assigned).CompletedHours);
    }

    [Fact]
    public async Task Tasks_assigned_to_me_with_no_work_by_me_are_given_separately()
    {
        var activity = await RunAsync(
            Ok("/wiql", """{"workItems":[{"id":1},{"id":2},{"id":3}]}"""),
            Ok("/updates", """{"value":[]}"""),
            Ok("/commits", """{"value":[]}"""),
            Ok("/repositories?", Repositories),
            Ok("/workitems?ids", """
                {"value":[
                  {"id":1,"fields":{"System.WorkItemType":"Task","System.Title":"T1","System.State":"New","System.AssignedTo":{"uniqueName":"Me@x.com"},"Custom.Hours":3}},
                  {"id":2,"fields":{"System.WorkItemType":"Task","System.Title":"T2","System.State":"New","System.AssignedTo":{"uniqueName":"other@x.com"}}},
                  {"id":3,"fields":{"System.WorkItemType":"Task","System.Title":"T3","System.State":"Removed","System.AssignedTo":{"uniqueName":"me@x.com"}}}]}
                """));

        Assert.Empty(activity.ByDay);
        Assert.Equal(new WorkedTask(1, "T1", 3, Evidence.None), Assert.Single(activity.Assigned));
    }

    [Fact]
    public async Task Missing_hours_are_pointed_out()
    {
        var activity = await RunAsync(
            Ok("/wiql", """{"workItems":[]}"""),
            Ok("/commits", """{"value":[{"author":{"email":"me@x.com","date":"2026-12-15T15:00:00Z"},"comment":"#1"}]}"""),
            Ok("/repositories?", Repositories),
            Ok("/workitems?ids", """{"value":[{"id":1,"fields":{"System.WorkItemType":"Task","System.Title":"T1"}}]}"""));

        Assert.Contains("DEVOPS_COMPLETED_FIELDS", activity.Warnings[0]);
        Assert.Contains("DEVOPS_TASK_ESTIMATE_FIELDS", activity.Warnings[1]);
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
        var error = await RefusalAsync(Pat, Fields, Ok("/wiql", """{"workItems":[]}"""), ("/repositories?", HttpStatusCode.Forbidden, "{}"));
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
