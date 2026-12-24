namespace TimesheetAutofill.Core;

/// <summary>Settings that replace what Business Central says about the employee. All optional.</summary>
public sealed record ReportOptions(string? DevOpsEmail, string? TimeZoneId, decimal? FullDayHours);

/// <summary>Reads both sides and builds the report. Never writes.</summary>
public sealed class ReportService(
    ITimesheetSource timesheets, IActivitySource activity, ReportOptions options, TimeProvider clock)
{
    private const decimal DefaultFullDay = 8m;

    /// <summary>How far before the period to look for hours already logged on the same tasks.</summary>
    public const int HistoryDays = 56;

    private const int WeeksAtOnce = 4;

    /// <summary>With no dates, uses the default period.</summary>
    public async Task<Report> RunAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var warnings = new List<string>();
        var employee = await timesheets.GetEmployeeAsync(ct);

        var zone = FindZone(options.TimeZoneId ?? employee.TimeZoneId, warnings);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).Date);

        var usual = Period.Default(today);
        var first = from ?? usual.From;
        var last = to ?? usual.To;
        if (Period.Problem(first, last, today) is { } problem) throw new UserFacingException(problem);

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

        var weeks = await timesheets.GetWeeksAsync(first.AddDays(-HistoryDays), today, ct);
        var entries = new List<DayEntry>();
        foreach (var some in weeks.Chunk(WeeksAtOnce))
            foreach (var week in await Task.WhenAll(some.Select(w => timesheets.GetEntriesAsync(w.TimesheetNo, ct))))
                entries.AddRange(week);

        var worked = await activity.GetActivityAsync(email, first, last, zone, ct);
        var ids = worked.ByDay.Values.SelectMany(d => d).Select(t => t.Id).Distinct().ToList();
        var tasks = await timesheets.GetTasksAsync(ids, ct);

        var report = ReportBuilder.Build(new ReportInput(
            first, last, fullDay, holidays ?? new HashSet<DateOnly>(), weeks, entries, tasks, worked));

        return report with { Warnings = [.. warnings, .. report.Warnings], Employee = employee };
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
