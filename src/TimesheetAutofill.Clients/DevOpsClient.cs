using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Clients;

/// <param name="TaskEstimateFields">Tried in order. The first field with a value is used.</param>
/// <param name="BugEstimateFields">As above, for bugs.</param>
/// <param name="PatSource">Where the token was set, to help when it is refused.</param>
public sealed record DevOpsOptions(
    string Organization, string Pat,
    IReadOnlyList<string> TaskEstimateFields, IReadOnlyList<string> BugEstimateFields,
    string PatSource = "the settings")
{
    /// <summary>Tried in order, for completed hours. When empty, the app looks for them by name.</summary>
    public IReadOnlyList<string> CompletedFields { get; init; } = [];
}

/// <summary>
/// What someone worked on, read from Azure DevOps. Read only.
///
/// Evidence for a day is one of two things done BY the person: an update to a task, or a commit
/// linked to it. Tasks that are only assigned to them are given separately.
/// </summary>
public sealed partial class DevOpsClient(HttpClient http, DevOpsOptions options) : IActivitySource
{
    private const int MaxWorkItems = 200;
    private const int MaxCommitsPerRepository = 200;
    private const int UpdatesPerPage = 200;
    private const int Parallel = 8;
    private const int MaxParents = 10;
    private const int MaxOpenTasks = 100;

    [GeneratedRegex(@"(?<!\w)#(\d{1,9})\b")]
    private static partial Regex MentionedId();

    private const string StandardCompleted = "Microsoft.VSTS.Scheduling.CompletedWork";

    /// <summary>Names such as Dev Completed, Completed Hours, Actual Effort and Time Spent.</summary>
    [GeneratedRegex(@"^(?!.*(estimat|remain|percent|%|date|point|count)).*(complet|actual.*(hour|hrs|work|effort|time)|(hour|time|effort).*spent)", RegexOptions.IgnoreCase)]
    private static partial Regex CompletedName();

    /// <summary>Who the access token belongs to.</summary>
    public async Task<string?> GetAccountEmailAsync(CancellationToken ct)
    {
        try
        {
            using var result = await SendAsync(HttpMethod.Get, "_apis/connectionData", null, ct);
            var account = Json.Get(result.RootElement, "authenticatedUser") is { } user
                && Json.Get(user, "properties") is { } properties ? Json.Get(properties, "Account") : null;
            var email = account is { } found ? Json.Text(found, "$value") : null;
            return email?.Contains('@') == true ? email : null;
        }
        catch (UserFacingException)
        {
            return null; // A bad token is reported by the reads that follow.
        }
    }

    public async Task<DevOpsActivity> GetActivityAsync(
        string email, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var found = new Dictionary<DateOnly, Dictionary<int, Evidence>>();
        var warnings = new List<string>();

        void Add(DateTimeOffset when, int id, Evidence evidence)
        {
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(when, zone).Date);
            if (date < from || date > to) return;
            if (!found.TryGetValue(date, out var tasks)) found[date] = tasks = [];
            tasks[id] = tasks.GetValueOrDefault(id) | evidence;
        }

        var completed = new Dictionary<(DateOnly, int), decimal>();
        void AddHours(DateTimeOffset when, int id, decimal hours)
        {
            var key = (DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(when, zone).Date), id);
            completed[key] = completed.GetValueOrDefault(key) + hours;
        }

        var completedFields = await FindCompletedFieldsAsync(ct);
        var changed = await ReadTaskUpdatesAsync(email, from, completedFields, Add, AddHours, warnings, ct);
        await ReadCommitsAsync(email, from, to, zone, Add, warnings, ct);

        var open = await ReadOpenTasksAsync(email, ct);
        var details = await ReadTasksAsync(found.Values.SelectMany(d => d.Keys).Concat(changed).Concat(open).Distinct().ToList(), email, completedFields, ct);

        var worked = found.Values.SelectMany(d => d.Keys).ToHashSet();
        var assigned = details.Values.Where(d => d.Mine && !worked.Contains(d.Task.Id)).Select(d => d.Task).ToList();

        if (details.Count > 0 && details.Values.All(d => d.Task.CompletedHours <= 0))
        {
            warnings.Add("None of your tasks has completed hours, so the hours are estimates. If they do have completed hours, " +
                         "put the name of that field in DEVOPS_COMPLETED_FIELDS.");
            if (details.Values.All(d => d.Task.EstimateHours <= 0))
                warnings.Add("None of your tasks has an estimate either, so time is shared evenly. If they do have estimates, " +
                             "check DEVOPS_TASK_ESTIMATE_FIELDS and DEVOPS_BUG_ESTIMATE_FIELDS.");
        }

        var byDay = found.ToDictionary(
            day => day.Key,
            day => (IReadOnlyList<WorkedTask>)day.Value
                .Where(t => details.ContainsKey(t.Key))
                .OrderBy(t => t.Key)
                .Select(t => details[t.Key].Task with
                {
                    Evidence = t.Value,
                    CompletedThatDay = Math.Max(0, completed.GetValueOrDefault((day.Key, t.Key)))
                })
                .ToList());

        return new DevOpsActivity(byDay, assigned, warnings);
    }

    // ---------------- completed hours ----------------

    /// <summary>
    /// The fields that can hold completed hours. Many organizations have their own field for them, so it
    /// is found by its name when the settings do not say. An organization's own field goes before the standard one.
    /// </summary>
    private async Task<IReadOnlyList<string>> FindCompletedFieldsAsync(CancellationToken ct)
    {
        if (options.CompletedFields.Count > 0) return options.CompletedFields;
        try
        {
            using var result = await SendAsync(HttpMethod.Get, "_apis/wit/fields?api-version=7.0", null, ct);
            var own = Json.Items(result.RootElement, "value")
                .Where(f => Json.Text(f, "type")?.ToLowerInvariant() is "double" or "integer" or "string" or "picklistdouble" or "picklistinteger")
                .Select(f => (Name: Json.Text(f, "name") ?? "", Reference: Json.Text(f, "referenceName") ?? ""))
                .Where(f => CompletedName().IsMatch(f.Name) && f.Reference.StartsWith("Custom.", StringComparison.OrdinalIgnoreCase))
                // Some organizations also keep the hours of testers, so those of developers go first.
                .OrderByDescending(f => f.Name.StartsWith("dev", StringComparison.OrdinalIgnoreCase)).ThenBy(f => f.Name)
                .Select(f => f.Reference);
            return [.. own, StandardCompleted];
        }
        catch (UserFacingException)
        {
            return [StandardCompleted]; // A bad token is reported by the reads that follow.
        }
    }

    /// <summary>How much one update changed the completed hours.</summary>
    private static decimal CompletedIn(JsonElement update, IReadOnlyList<string> completedFields)
    {
        if (Json.Get(update, "fields") is not { } fields) return 0;
        foreach (var name in completedFields)
            if (Json.Get(fields, name) is { } change && (Json.Number(change, "newValue") ?? Json.Number(change, "oldValue")) is not null)
                return (Json.Number(change, "newValue") ?? 0) - (Json.Number(change, "oldValue") ?? 0);
        return 0;
    }

    // ---------------- task updates ----------------

    /// <summary>Gives back every task that was looked at, whoever changed it.</summary>
    private async Task<List<int>> ReadTaskUpdatesAsync(
        string email, DateOnly from, IReadOnlyList<string> completedFields,
        Action<DateTimeOffset, int, Evidence> add, Action<DateTimeOffset, int, decimal> addHours, List<string> warnings, CancellationToken ct)
    {
        // Quotes are doubled because the value sits inside a query string. The start is a day early
        // because query dates are not in the person's time zone. Add makes the exact cut.
        var query =
            "SELECT [System.Id] FROM WorkItems WHERE [System.WorkItemType] IN ('Task', 'Bug') " +
            $"AND [System.AssignedTo] EVER '{email.Replace("'", "''")}' " +
            $"AND [System.ChangedDate] >= '{from.AddDays(-1):yyyy-MM-dd}' ORDER BY [System.ChangedDate] DESC";

        using var result = await SendAsync(HttpMethod.Post,
            $"_apis/wit/wiql?$top={MaxWorkItems}&api-version=7.0", new { query }, ct);

        var ids = Json.Items(result.RootElement, "workItems").Select(w => w.GetProperty("id").GetInt32()).ToList();
        if (ids.Count >= MaxWorkItems)
            warnings.Add($"You have many DevOps tasks, so only the {MaxWorkItems} changed most recently were checked.");

        var updates = await InParallelAsync(ids, async id => (Id: id, When: await UpdatesByAsync(id, email, completedFields, ct)), ct);

        foreach (var (id, when) in updates)
            foreach (var (moment, hours) in when)
            {
                add(moment, id, Evidence.TaskUpdate);
                addHours(moment, id, hours);
            }

        return ids;
    }

    /// <summary>Unfinished tasks assigned to this person, however long ago they were changed.</summary>
    private async Task<List<int>> ReadOpenTasksAsync(string email, CancellationToken ct)
    {
        var query =
            "SELECT [System.Id] FROM WorkItems WHERE [System.WorkItemType] IN ('Task', 'Bug') " +
            $"AND [System.AssignedTo] = '{email.Replace("'", "''")}' " +
            "AND [System.State] NOT IN ('Closed', 'Done', 'Completed', 'Resolved', 'Removed') ORDER BY [System.ChangedDate] DESC";

        using var result = await SendAsync(HttpMethod.Post,
            $"_apis/wit/wiql?$top={MaxOpenTasks}&api-version=7.0", new { query }, ct);
        return Json.Items(result.RootElement, "workItems").Select(w => w.GetProperty("id").GetInt32()).ToList();
    }

    /// <summary>
    /// When this person updated the task. The first update is the task being CREATED, which is often
    /// a batch of future work, so it counts only if completed hours were entered with it.
    /// </summary>
    private async Task<List<(DateTimeOffset When, decimal Hours)>> UpdatesByAsync(
        int id, string email, IReadOnlyList<string> completedFields, CancellationToken ct)
    {
        var when = new List<(DateTimeOffset, decimal)>();

        for (var skip = 0; ; skip += UpdatesPerPage)
        {
            using var page = await SendAsync(HttpMethod.Get,
                $"_apis/wit/workItems/{id}/updates?$top={UpdatesPerPage}&$skip={skip}&api-version=7.0", null, ct);
            var updates = Json.Items(page.RootElement, "value").ToList();

            foreach (var update in updates)
            {
                var hours = CompletedIn(update, completedFields);
                if (Json.Number(update, "rev") is not > 1 && hours <= 0) continue;
                if (Json.Get(update, "revisedBy") is not { } by || !Same(Json.Text(by, "uniqueName"), email)) continue;
                if (Json.Get(update, "fields") is not { } fields
                    || Json.Get(fields, "System.ChangedDate") is not { } changed) continue;
                if (Moment(Json.Text(changed, "newValue")) is { } moment) when.Add((moment, hours));
            }

            if (updates.Count < UpdatesPerPage) return when;
        }
    }

    // ---------------- commits ----------------

    private async Task ReadCommitsAsync(
        string email, DateOnly from, DateOnly to, TimeZoneInfo zone,
        Action<DateTimeOffset, int, Evidence> add, List<string> warnings, CancellationToken ct)
    {
        using var result = await SendAsync(HttpMethod.Get, "_apis/git/repositories?api-version=7.0", null, ct);

        // A disabled repository, or one with no default branch, has no commits to read.
        var repositories = Json.Items(result.RootElement, "value")
            .Where(r => Json.Get(r, "isDisabled") is not { ValueKind: JsonValueKind.True })
            .Where(r => Json.Text(r, "defaultBranch") != null)
            .Select(r => (Id: Json.Text(r, "id")!, Name: Json.Text(r, "name") ?? "a repository"))
            .ToList();

        var search =
            $"searchCriteria.author={Uri.EscapeDataString(email)}" +
            $"&searchCriteria.fromDate={Uri.EscapeDataString(StartOfDayUtc(from, zone))}" +
            $"&searchCriteria.toDate={Uri.EscapeDataString(StartOfDayUtc(to.AddDays(1), zone))}" +
            $"&searchCriteria.includeWorkItems=true&searchCriteria.$top={MaxCommitsPerRepository}&api-version=7.0";

        var found = await InParallelAsync(repositories, async repository =>
        {
            try
            {
                using var commits = await SendAsync(HttpMethod.Get,
                    $"_apis/git/repositories/{repository.Id}/commits?{search}", null, ct);
                return (repository.Name, Failed: false, Commits: CommitsBy(commits.RootElement, email));
            }
            catch (UserFacingException)
            {
                // One unreadable repository must not lose the rest of the period.
                return (repository.Name, Failed: true, Commits: []);
            }
        }, ct);

        foreach (var (when, id) in found.SelectMany(f => f.Commits)) add(when, id, Evidence.Commit);

        var failed = found.Where(f => f.Failed).Select(f => f.Name).ToList();
        if (failed.Count > 0)
            warnings.Add($"Commits could not be read in: {string.Join(", ", failed)}.");
    }

    /// <summary>The author filter matches loosely, so the address is checked again here.</summary>
    private static List<(DateTimeOffset When, int Id)> CommitsBy(JsonElement root, string email)
    {
        var found = new List<(DateTimeOffset, int)>();

        foreach (var commit in Json.Items(root, "value"))
        {
            if (Json.Get(commit, "author") is not { } author || !Same(Json.Text(author, "email"), email)) continue;
            if (Moment(Json.Text(author, "date")) is not { } when) continue;

            var ids = Json.Items(commit, "workItems").Select(w => Json.Text(w, "id"))
                .Concat(MentionedId().Matches(Json.Text(commit, "comment") ?? "").Select(m => m.Groups[1].Value))
                .Select(raw => int.TryParse(raw, out var id) ? id : 0)
                .Where(id => id > 0)
                .Distinct();

            found.AddRange(ids.Select(id => (when, id)));
        }

        return found;
    }

    // ---------------- task details ----------------

    /// <summary>Mine means it is assigned to this person now, and not removed.</summary>
    private async Task<Dictionary<int, (WorkedTask Task, bool Mine)>> ReadTasksAsync(
        List<int> ids, string email, IReadOnlyList<string> completedFields, CancellationToken ct)
    {
        var tasks = new Dictionary<int, (WorkedTask, bool)>();

        foreach (var batch in ids.Chunk(200))
        {
            // errorPolicy=omit: "#12" in a commit message may not be a work item at all.
            using var result = await SendAsync(HttpMethod.Get,
                $"_apis/wit/workitems?ids={string.Join(",", batch)}&errorPolicy=omit&api-version=7.0", null, ct);

            foreach (var item in Json.Items(result.RootElement, "value"))
            {
                if (Json.Get(item, "fields") is not { } fields) continue;

                var isBug = Same(Json.Text(fields, "System.WorkItemType"), "Bug");
                if (!isBug && !Same(Json.Text(fields, "System.WorkItemType"), "Task")) continue;

                var id = item.GetProperty("id").GetInt32();
                var estimate = (isBug ? options.BugEstimateFields : options.TaskEstimateFields)
                    .Select(name => Json.Number(fields, name))
                    .FirstOrDefault(value => value is not null) ?? 0;

                var completed = completedFields.Select(name => Json.Number(fields, name)).FirstOrDefault(value => value > 0) ?? 0;

                var mine = Json.Get(fields, "System.AssignedTo") is { } to && Same(Json.Text(to, "uniqueName"), email)
                    && !Same(Json.Text(fields, "System.State"), "Removed");
                tasks[id] = (new WorkedTask(id, Json.Text(fields, "System.Title") ?? "", Math.Max(0, estimate), Evidence.None) { CompletedHours = completed }, mine);
            }
        }

        return tasks;
    }

    // ---------------- parents ----------------

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetParentsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var parentOf = new Dictionary<int, int?>();

        // One level at a time, so tasks under the same epic share the reads.
        var level = ids.Distinct().ToList();
        for (var depth = 0; depth <= MaxParents && level.Count > 0; depth++)
        {
            foreach (var batch in level.Chunk(200))
            {
                using var result = await SendAsync(HttpMethod.Get,
                    $"_apis/wit/workitems?ids={string.Join(",", batch)}&fields=System.Parent&errorPolicy=omit&api-version=7.0", null, ct);

                foreach (var id in batch) parentOf[id] = null;
                foreach (var item in Json.Items(result.RootElement, "value"))
                    if (Json.Get(item, "fields") is { } fields && Json.Number(fields, "System.Parent") is { } parent)
                        parentOf[item.GetProperty("id").GetInt32()] = (int)parent;
            }

            level = level.Select(id => parentOf[id]).OfType<int>().Distinct().Where(id => !parentOf.ContainsKey(id)).ToList();
        }

        return ids.Distinct().ToDictionary(id => id, id =>
        {
            var above = new List<int>();
            for (var next = parentOf[id]; next is { } parent && above.Count < MaxParents; next = parentOf.GetValueOrDefault(parent))
                above.Add(parent);
            return (IReadOnlyList<int>)above;
        });
    }

    // ---------------- plumbing ----------------

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method,
            $"https://dev.azure.com/{Uri.EscapeDataString(options.Organization)}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($":{options.Pat}")));
        if (body != null) request.Content = JsonContent.Create(body);

        try
        {
            using var response = await http.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NonAuthoritativeInformation
                || response.Content.Headers.ContentType?.MediaType == "text/html")
                throw new UserFacingException(Refusal(response, path));

            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            throw new UserFacingException("Azure DevOps could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new UserFacingException("Azure DevOps took too long to answer.", ex);
        }
    }

    /// <summary>
    /// Says what was refused and why, without any part of the token. The status decides the reason:
    /// a wrong organization is also answered with a web page, so a page alone does not mean a bad token.
    /// </summary>
    private string Refusal(HttpResponseMessage response, string path)
    {
        var (what, permission) = path.StartsWith("_apis/git/") ? ("your code repositories", "Code (Read)")
            : path.StartsWith("_apis/wit/") ? ("your work items", "Work Items (Read)")
            : ("your account", "any permission");
        var status = (int)response.StatusCode;

        // A redirect, or a success with a web page, is Azure DevOps offering its sign-in page.
        var signInPage = status is >= 300 and < 400 or (>= 200 and < 300);
        if (signInPage || status == 401)
            return $"Azure DevOps did not accept the token when reading {what} (status {status}{(signInPage ? ", sign-in page" : "")}). " +
                   $"The app used DEVOPS_PAT from {options.PatSource}. {ShapeHint()}" +
                   "Check that this token was made for the organization in DEVOPS_ORGANIZATION, has not expired, and includes " +
                   $"{permission}. After changing it, restart the app.";

        return status switch
        {
            403 => $"Azure DevOps knows the token but does not allow reading {what} (status 403). It needs {permission}, " +
                   $"and your account needs access. The app used DEVOPS_PAT from {options.PatSource}.",
            404 => $"Azure DevOps has no such address when reading {what} (status 404). Check DEVOPS_ORGANIZATION. " +
                   "It is only the name after dev.azure.com/. The token was not the problem.",
            _ => $"Azure DevOps answered with an error when reading {what} (status {status})."
        };
    }

    /// <summary>Azure DevOps tokens have 84 characters, or 52 in the older form.</summary>
    private string ShapeHint() => options.Pat switch
    {
        var pat when !pat.All(char.IsAsciiLetterOrDigit) =>
            "It contains a space or a symbol, which these tokens never have, so something extra was probably copied. ",
        { Length: not (52 or 84) } => "Its length is not usual for a token, so part of it may be missing. ",
        _ => ""
    };

    private static async Task<TOut[]> InParallelAsync<TIn, TOut>(
        IEnumerable<TIn> items, Func<TIn, Task<TOut>> work, CancellationToken ct)
    {
        using var slots = new SemaphoreSlim(Parallel);
        return await Task.WhenAll(items.Select(async item =>
        {
            await slots.WaitAsync(ct);
            try { return await work(item); }
            finally { slots.Release(); }
        }));
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? Moment(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment)
            ? moment : null;

    private static string StartOfDayUtc(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }
}
