using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Clients;

/// <param name="EmployeeNo">
/// Selects whose timesheet is read. It is NOT an access check: whoever holds the client secret can change it.
/// </param>
public sealed record BcOptions(
    string TenantId, string Environment, string Company, string ClientId, string ClientSecret, string EmployeeNo,
    BcServices Services);

/// <summary>The current Business Central access token. Held in memory only.</summary>
public sealed class BcTokenCache
{
    public (string Value, DateTimeOffset Expires)? Token { get; set; }
}

/// <summary>
/// Reads one employee's timesheets straight from Business Central's OData web services.
/// Every call to Business Central is a GET, so this version cannot change a timesheet.
/// </summary>
public sealed class BcClient(HttpClient http, BcOptions options, BcTokenCache cache, TimeProvider clock) : ITimesheetSource
{
    private const string Host = "api.businesscentral.dynamics.com";
    private const int FilterBatch = 20;
    private const int Attempts = 3;

    private sealed record Person(string ResourceNo, string? Email, string? TimeZone, string? HolidayZone);

    private readonly BcServices _bc = options.Services;
    private Task<Person>? _person;
    private readonly HashSet<string> _ownTimesheets = new(StringComparer.OrdinalIgnoreCase);

    // ---------------- the employee ----------------

    public async Task<EmployeeInfo> GetEmployeeAsync(CancellationToken ct)
    {
        var person = await PersonAsync(ct);
        return new EmployeeInfo(options.EmployeeNo, person.Email, person.TimeZone, await WorkingHoursAsync(person, ct));
    }

    private Task<Person> PersonAsync(CancellationToken ct) => _person ??= ReadPersonAsync(ct);

    private async Task<Person> ReadPersonAsync(CancellationToken ct)
    {
        var s = _bc.Employees;
        var rows = await ReadAsync(s, $"{s["number"]} eq {Quoted(options.EmployeeNo)}", ct);

        var row = rows.Where(r => Same(Json.Text(r, s["number"]), options.EmployeeNo)).Cast<JsonElement?>().FirstOrDefault()
            ?? throw new UserFacingException("Business Central has no employee with this number. Check BC_EMPLOYEE_NO.");

        if (!Same(Json.Text(row, s["status"]), "Active"))
            throw new UserFacingException("This employee is not active in Business Central. Check BC_EMPLOYEE_NO.");

        return new Person(
            Json.Text(row, s["resource"])
                ?? throw new UserFacingException("This employee has no resource number in Business Central, so they have no timesheets."),
            Json.Text(row, s["email"]), Json.Text(row, s["time zone"]), Json.Text(row, s["holiday zone"]));
    }

    private async Task<decimal?> WorkingHoursAsync(Person person, CancellationToken ct)
    {
        if (person.HolidayZone is null) return null;
        var s = _bc.WorkingHours;
        var rows = await TryReadAsync(s, $"{s["zone"]} eq {Quoted(person.HolidayZone)}", ct);
        return rows is { Count: > 0 } ? Json.Number(rows[0], s["hours"]) : null;
    }

    public async Task<IReadOnlySet<DateOnly>?> GetHolidaysAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        if ((await PersonAsync(ct)).HolidayZone is not { } zone) return null;

        var calendar = _bc.Calendars;
        var years = AnyOf(calendar["year"], Enumerable.Range(from.Year, to.Year - from.Year + 1).Select(y => $"{y}"));
        var calendars = await TryReadAsync(calendar, $"{calendar["zone"]} eq {Quoted(zone)} and ({years})", ct);
        if (calendars is null) return null;

        var codes = calendars.Select(c => Json.Text(c, calendar["code"])).OfType<string>().Distinct().ToList();
        if (codes.Count == 0) return new HashSet<DateOnly>();

        var holiday = _bc.Holidays;
        var days = await TryReadAsync(holiday, AnyOf(holiday["code"], codes.Select(Quoted)), ct);
        return days?.Select(d => Json.Date(d, holiday["date"])).OfType<DateOnly>().ToHashSet();
    }

    // ---------------- timesheets ----------------

    public async Task<IReadOnlyList<WeekSheet>> GetWeeksAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var resource = (await PersonAsync(ct)).ResourceNo;
        var s = _bc.Timesheets;
        var rows = await ReadAsync(s,
            $"{s["resource"]} eq {Quoted(resource)} and {s["first day"]} le {Day(to)} and {s["last day"]} ge {Day(from)}", ct);

        var weeks = new List<WeekSheet>();
        foreach (var row in rows)
        {
            // Business Central does not check whose timesheet this is, so the app does.
            if (!Same(Json.Text(row, s["resource"]), resource)) throw NotYours();

            if (Json.Text(row, s["number"]) is not { } no
                || Json.Date(row, s["first day"]) is not { } start || Json.Date(row, s["last day"]) is not { } end) continue;

            _ownTimesheets.Add(no);
            weeks.Add(new WeekSheet(no, start, end));
        }

        return weeks.OrderBy(w => w.Start).ToList();
    }

    public async Task<IReadOnlyList<DayEntry>> GetEntriesAsync(string timesheetNo, CancellationToken ct)
    {
        if (!_ownTimesheets.Contains(timesheetNo)) throw NotYours();

        var (l, h) = (_bc.Lines, _bc.LineHours);
        var lines = await ReadAsync(l, $"{l["timesheet"]} eq {Quoted(timesheetNo)}", ct);
        if (lines.Count == 0) return [];
        var hours = await ReadAsync(h, $"{h["timesheet"]} eq {Quoted(timesheetNo)}", ct);

        var entries = new List<DayEntry>();
        foreach (var line in lines)
        {
            var status = Enum.TryParse<LineStatus>(Json.Text(line, l["status"]), ignoreCase: true, out var known)
                ? known
                : throw new UserFacingException($"Timesheet {timesheetNo} has a line whose status is not recognised.");

            foreach (var day in hours.Where(d => Json.Number(d, h["line"]) == Json.Number(line, l["line"])))
                if (Json.Date(day, h["date"]) is { } date)
                    entries.Add(new DayEntry(date, Json.Text(line, l["project"]) ?? "", Json.Text(line, l["task"]) ?? "",
                        Json.Number(day, h["hours"]) ?? 0, status, Json.Text(line, l["description"])));
        }

        return entries;
    }

    // ---------------- tasks ----------------

    public async Task<IReadOnlyList<BcTask>> GetTasksAsync(IReadOnlyCollection<int> devOpsIds, CancellationToken ct)
    {
        var (k, p) = (_bc.Tasks, _bc.Projects);
        var tasks = new List<JsonElement>();
        foreach (var batch in devOpsIds.Where(id => id > 0).Distinct().Chunk(FilterBatch))
            tasks.AddRange(await ReadAsync(k,
                AnyOf(k["DevOps ID"], batch.Select(id => $"{id}")), ct));

        // Only "Posting" tasks accept time. The others are headings and totals.
        var usable = tasks.Where(t => Same(Json.Text(t, k["type"]), "Posting")
            && Json.Text(t, k["project"]) != null && Json.Text(t, k["number"]) != null).ToList();

        var projects = new Dictionary<string, (string Name, bool Open)>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in usable.Select(t => Json.Text(t, k["project"])!).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(FilterBatch))
            foreach (var row in await ReadAsync(p, AnyOf(p["number"], batch.Select(Quoted)), ct))
                if (Json.Text(row, p["number"]) is { } no)
                    projects[no] = (Json.Text(row, p["name"]) ?? no,
                        IsBlank(Json.Text(row, p["blocked"])) && Same(Json.Text(row, p["status"]), "Open"));

        return usable.Select(t =>
        {
            var project = Json.Text(t, k["project"])!;
            var (name, open) = projects.GetValueOrDefault(project, (project, false));
            return new BcTask((int)(Json.Number(t, k["DevOps ID"]) ?? 0), project, name,
                Json.Text(t, k["number"])!, Json.Text(t, k["name"]) ?? "", open);
        }).ToList();
    }

    // ---------------- plumbing ----------------

    /// <summary>For answers the report can do without.</summary>
    private async Task<List<JsonElement>?> TryReadAsync(BcService service, string filter, CancellationToken ct)
    {
        try { return await ReadAsync(service, filter, ct); }
        catch (UserFacingException) { return null; }
    }

    private async Task<List<JsonElement>> ReadAsync(BcService service, string filter, CancellationToken ct)
    {
        var rows = new List<JsonElement>();
        var company = Uri.EscapeDataString(options.Company.Replace("'", "''"));
        var next = new Uri($"https://{Host}/v2.0/{Uri.EscapeDataString(options.TenantId)}/{Uri.EscapeDataString(options.Environment)}" +
                           $"/ODataV4/Company('{company}')/{service.Name}?$select={service.AllFields}&$filter={Uri.EscapeDataString(filter)}");

        // Fields are always named, because some records, such as employees, hold very private details.
        // A long answer comes in pages.
        while (true)
        {
            using var page = await GetAsync(next, service.Name, ct);
            rows.AddRange(Json.Items(page.RootElement, "value").Select(r => r.Clone()));

            if (Json.Text(page.RootElement, "@odata.nextLink") is not { } link) return rows;

            // The token goes with every request, so it must never follow a link to another place.
            if (!Uri.TryCreate(link, UriKind.Absolute, out next!) || next.Scheme != Uri.UriSchemeHttps || !Same(next.Host, Host))
                throw new UserFacingException("Business Central gave an unexpected address for its next page.");
        }
    }

    private async Task<JsonDocument> GetAsync(Uri address, string service, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
            using var response = await SendAsync(request, "Business Central", ct);

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && attempt < Attempts)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
                await Task.Delay(wait < TimeSpan.FromSeconds(30) ? wait : TimeSpan.FromSeconds(30), clock, ct);
                continue;
            }

            if (response.IsSuccessStatusCode) return await ParseAsync(response, "Business Central", ct);

            throw new UserFacingException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    $"Business Central did not allow the app to read \"{service}\". The Entra app must be enabled there, with permission for it.",
                HttpStatusCode.NotFound =>
                    $"Business Central could not find \"{service}\". Check BC_ENVIRONMENT and BC_COMPANY, and that this web service is published.",
                _ => $"Business Central answered with an error ({(int)response.StatusCode}) for \"{service}\"."
            });
        }
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (cache.Token is { } known && known.Expires > clock.GetUtcNow().AddMinutes(2)) return known.Value;

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://login.microsoftonline.com/{Uri.EscapeDataString(options.TenantId)}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["scope"] = $"https://{Host}/.default"
            })
        };
        using var response = await SendAsync(request, "Microsoft sign-in", ct);
        using var body = await ParseAsync(response, "Microsoft sign-in", ct);

        if (!response.IsSuccessStatusCode || Json.Text(body.RootElement, "access_token") is not { } token)
            throw new UserFacingException(SignInProblem(body.RootElement));

        cache.Token = (token, clock.GetUtcNow().AddSeconds((double)(Json.Number(body.RootElement, "expires_in") ?? 300)));
        return token;
    }

    /// <summary>Microsoft's own text is not shown, because it repeats IDs from the settings.</summary>
    private static string SignInProblem(JsonElement body)
    {
        var code = Json.Items(body, "error_codes").Select(c => c.GetRawText()).FirstOrDefault();
        return code switch
        {
            "7000222" => "The Business Central client secret has expired. Ask its owner for a new BC_CLIENT_SECRET.",
            "7000215" => "Microsoft did not accept BC_CLIENT_SECRET.",
            "700016" => "Microsoft does not know this app. Check BC_CLIENT_ID and BC_TENANT_ID.",
            "90002" => "Microsoft does not know this tenant. Check BC_TENANT_ID.",
            _ => "Microsoft did not sign the app in. Check BC_TENANT_ID, BC_CLIENT_ID and BC_CLIENT_SECRET" +
                 (code is null ? "." : $" (error {code}).")
        };
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string who, CancellationToken ct)
    {
        try { return await http.SendAsync(request, ct); }
        catch (HttpRequestException ex) { throw new UserFacingException($"{who} could not be reached.", ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new UserFacingException($"{who} took too long to answer.", ex); }
    }

    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response, string who, CancellationToken ct)
    {
        try { return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)); }
        catch (JsonException ex) { throw new UserFacingException($"{who} gave an answer that could not be read.", ex); }
    }

    private static UserFacingException NotYours() =>
        new("Business Central returned a timesheet that belongs to someone else, so the app stopped.");

    private static string Quoted(string text) => $"'{text.Replace("'", "''")}'";
    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string AnyOf(string field, IEnumerable<string> values) => string.Join(" or ", values.Select(v => $"{field} eq {v}"));
    private static bool Same(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Business Central can write an empty choice as an encoded space.</summary>
    private static bool IsBlank(string? choice) => string.IsNullOrWhiteSpace(choice?.Replace("_x0020_", " "));
}
