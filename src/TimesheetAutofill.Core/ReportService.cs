namespace TimesheetAutofill.Core;

/// <summary>Settings that replace what Business Central says about the employee. All optional.</summary>
public sealed record ReportOptions(string? DevOpsEmail, string? TimeZoneId, decimal? FullDayHours);

/// <summary>Reads both sides and builds a week. Changes nothing.</summary>
public sealed class ReportService(
    ITimesheetSource timesheets, IActivitySource activity, ReportOptions options, TimeProvider clock)
{
    private const decimal DefaultFullDay = 8m;

    /// <summary>How far before the week to look for hours already logged on the same tasks.</summary>
    public const int HistoryDays = 56;

    private const int SheetsAtOnce = 4;

    /// <param name="week">Any day of the week to read. The current week when null.</param>
    /// <param name="regular">The person's regular tasks.</param>
    public async Task<WeekReport> RunAsync(DateOnly? week, CancellationToken ct, IReadOnlyList<RegularTask>? regular = null)
    {
        var warnings = new List<string>();
        var employee = await timesheets.GetEmployeeAsync(ct);

        var zone = FindZone(options.TimeZoneId ?? employee.TimeZoneId, warnings);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).Date);

        var first = Period.Monday(week ?? today);
        var last = first.AddDays(6);
        if (Period.Problem(first, today) is { } problem) throw new UserFacingException(problem);

        var email = options.DevOpsEmail ?? employee.Email
            ?? throw new UserFacingException(
                "Your employee record has no company email, so your DevOps work cannot be found. Set DEVOPS_EMAIL.");

        if (options.DevOpsEmail is null) await CheckSamePersonAsync(email, warnings, ct);

        var fullDay = options.FullDayHours ?? employee.WorkingHours ?? 0;
        if (fullDay <= 0)
        {
            fullDay = DefaultFullDay;
            warnings.Add("Your working hours could not be read, so a full day is taken as 8 hours.");
        }

        var holidays = await timesheets.GetHolidaysAsync(first, last, ct);
        if (holidays is null)
            warnings.Add("Your holiday calendar could not be read. Check that none of these days was a holiday.");
        else
            foreach (var year in new[] { first.Year, last.Year }.Distinct().Where(y => holidays.All(h => h.Year != y)))
                warnings.Add($"There is no holiday calendar for {year}. Check that none of its days was a holiday.");

        // Up to the current week, even for an older one, so that hours logged since are counted.
        var sheets = await timesheets.GetWeeksAsync(first.AddDays(-HistoryDays), Period.Monday(today).AddDays(6), ct);
        var lines = new List<SheetLine>();
        foreach (var some in sheets.Chunk(SheetsAtOnce))
            foreach (var sheet in await Task.WhenAll(some.Select(s => timesheets.GetLinesAsync(s.TimesheetNo, ct))))
                lines.AddRange(sheet);

        var shown = ReportBuilder.LinesOf(first, sheets, lines).ToList();
        var names = await timesheets.GetNamesAsync(shown, ct);
        if (names is null) warnings.Add("Project names could not be read, so their numbers are shown.");

        // Work from the week before is offered too, because it is often logged late.
        var worked = await activity.GetActivityAsync(email, first.AddDays(-7), last < today ? last : today, zone, ct);
        var ids = worked.ByDay.Values.SelectMany(d => d).Concat(worked.Assigned).Select(t => t.Id).Distinct().ToList();
        var tasks = await timesheets.GetTasksAsync(ids, ct);

        var parents = await ParentsAsync(ids.Except(tasks.Select(t => t.DevOpsId)).ToList(), warnings, ct);

        // What a person can choose from: the projects they log time on, and those their DevOps and regular tasks belong to.
        var projects = lines.Select(l => l.ProjectNo).Concat(parents?.Projects.Select(p => p.ProjectNo) ?? [])
            .Concat(regular?.Select(r => r.ProjectNo) ?? []).Where(p => p.Trim() != "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        IReadOnlyList<BcTask> choices = [];
        try { choices = projects.Count == 0 ? [] : await timesheets.GetProjectTasksAsync(projects, ct); }
        catch (UserFacingException) { warnings.Add("The list of project tasks could not be read, so tasks that are not in Business Central cannot be added."); }

        var report = ReportBuilder.Build(new ReportInput(
            first, today, fullDay, holidays ?? new HashSet<DateOnly>(), sheets, lines, names, tasks, worked, parents, choices));

        return (report with { Warnings = [.. warnings, .. report.Warnings] }).With(regular ?? []);
    }

    /// <summary>Only narrows the choice of a project, so a failure here must not stop the week.</summary>
    private async Task<ParentLinks?> ParentsAsync(List<int> missing, List<string> warnings, CancellationToken ct)
    {
        if (missing.Count == 0) return null;
        try
        {
            var parents = await activity.GetParentsAsync(missing, ct);
            var above = parents.Values.SelectMany(p => p).Distinct().ToList();
            var links = new ParentLinks(parents, above.Count == 0 ? [] : await timesheets.GetProjectsAsync(above, ct));
            if (!timesheets.KnowsProjectLinks && parents.Values.Any(p => p.Count > 0 && links.Projects.All(l => !p.Contains(l.DevOpsId))))
                warnings.Add("Some tasks could not be linked to a project. Add the field with the DevOps ID of the epic or feature " +
                             "to the end of BC_SERVICE_PROJECTS, and the app will find their projects by itself.");
            return links;
        }
        catch (UserFacingException ex)
        {
            warnings.Add($"The projects of tasks that are not in Business Central could not be found. {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Catches a mistyped employee number, which would mix one person's timesheet with another's
    /// work. It is not protection against misuse.
    /// </summary>
    private async Task CheckSamePersonAsync(string email, List<string> warnings, CancellationToken ct)
    {
        var account = await activity.GetAccountEmailAsync(ct);
        if (account is null)
            warnings.Add("The app could not check that your DevOps account and your employee number belong to the same person.");
        else if (!string.Equals(account.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new UserFacingException(
                "Your DevOps account and this employee have different email addresses. Check BC_EMPLOYEE_NO. " +
                "If both are you, set DEVOPS_EMAIL to your DevOps address.");
    }

    /// <summary>Accepts Windows and IANA names, on any operating system.</summary>
    private static TimeZoneInfo FindZone(string? id, List<string> warnings)
    {
        if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var zone))
            return zone;

        warnings.Add($"Your time zone could not be read, so this computer's is used ({TimeZoneInfo.Local.Id}). " +
                     "Set APP_TIME_ZONE to change it.");
        return TimeZoneInfo.Local;
    }
}
