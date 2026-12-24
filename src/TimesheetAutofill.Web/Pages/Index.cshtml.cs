using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Web.Pages;

public class IndexModel(ReportService reports, DraftStore drafts, AppSettings settings) : PageModel
{
    private const string DateFormat = "yyyy-MM-dd";
    private const string HoursPrefix = "hours:";

    [BindProperty(SupportsGet = true)] public DateOnly? From { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? To { get; set; }

    /// <summary>Set by the button, so that opening the page does not start a slow read.</summary>
    [BindProperty(SupportsGet = true)] public bool Check { get; set; }

    public Draft? Draft { get; private set; }
    public IReadOnlyList<string> Errors { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid) return Show("Enter both dates as a day, month and year.");
        if (!Check) return Show();

        try { drafts.Current = Draft.From(await reports.RunAsync(From, To, ct)); }
        catch (UserFacingException ex) { return Show(ex.Message); }

        // Leaves an address that can be refreshed without reading again and losing changes.
        return RedirectToPage();
    }

    /// <summary>
    /// Every button sends the whole draft, so hours typed on another day are never lost.
    /// <paramref name="action"/> is "update:day", "remove:day:task" or "reset:day".
    /// </summary>
    public IActionResult OnPostEdit(Guid draftId, string? action)
    {
        ModelState.Clear();
        if (drafts.Current is not { } draft || draft.Id != draftId)
            return Show("This draft was replaced by a newer check, so your last change was not made.");

        var (changed, problems) = draft.WithHours(TypedHours());

        var parts = (action ?? "").Split(':');
        DateOnly? day = parts.Length > 1 && TryDay(parts[1], out var date) ? date : null;
        if (day is { } on)
        {
            if (parts[0] == "remove" && parts.Length > 2 && int.TryParse(parts[2], out var task)) changed = changed.Without(on, task);
            if (parts[0] == "reset") changed = changed.Reset(on);
        }

        drafts.Current = changed;
        return problems.Count > 0 ? Show([.. problems]) : RedirectToPage(null, null, null, day?.ToString(DateFormat));
    }

    private Dictionary<(DateOnly, int), string> TypedHours()
    {
        var typed = new Dictionary<(DateOnly, int), string>();

        foreach (var (name, value) in Request.Form)
        {
            if (!name.StartsWith(HoursPrefix)) continue;
            var key = name[HoursPrefix.Length..].Split(':');
            if (key.Length == 2 && TryDay(key[0], out var day) && int.TryParse(key[1], out var task))
                typed[(day, task)] = value.ToString();
        }

        return typed;
    }

    private PageResult Show(params string[] errors)
    {
        Errors = errors;
        Draft = drafts.Current;

        if (From is null && To is null)
            (From, To) = Draft is { } draft
                ? (draft.Report.From, draft.Report.To)
                : Period.Default(DateOnly.FromDateTime(DateTime.Now));

        return Page();
    }

    private static bool TryDay(string text, out DateOnly day) =>
        DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    // ---------------- wording ----------------

    public static string HoursName(DateOnly day, int task) => $"{HoursPrefix}{Key(day)}:{task}";
    public static string Key(DateOnly day) => day.ToString(DateFormat, CultureInfo.InvariantCulture);

    public string? TaskLink(int id) => settings.DevOps is { } devOps
        ? $"https://dev.azure.com/{Uri.EscapeDataString(devOps.Organization)}/_workitems/edit/{id}" : null;

    public static string Number(decimal hours) => hours.ToString("0.##", CultureInfo.InvariantCulture);
    public static string Hours(decimal hours) => Number(hours) + "h";

    public static string Because(Suggestion s)
    {
        var why = s.Task.Evidence switch
        {
            Evidence.TaskUpdate => "You updated it.",
            Evidence.Commit => "You made a commit.",
            _ => "You updated it and made a commit."
        };
        if (s.Task.EstimateHours > 0) why += $" Estimate {Hours(s.Task.EstimateHours)}.";
        if (s.LoggedElsewhere > 0) why += $" {Hours(s.LoggedElsewhere)} already logged on other days.";
        return why;
    }

    public static string LeftOutText(IReadOnlyList<LeftOut> tasks)
    {
        var text = $"{tasks.Count} {(tasks.Count == 1 ? "task" : "tasks")} left out";
        var filled = tasks.Count(t => t.AlreadyFilled);
        return filled == 0 ? text : $"{text}, {filled} already filled";
    }

    public static string EntryName(DayEntry entry) =>
        entry.Description ?? (entry.TaskNo == "" ? "Leave or other time" : $"{entry.ProjectNo} / {entry.TaskNo}");

    // ---------------- calendar ----------------

    /// <summary>0 for Monday to 6 for Sunday.</summary>
    public static int Column(DateOnly day) => ((int)day.DayOfWeek + 6) % 7;

    public static string Kind(DraftDay day) => day.Report.State switch
    {
        DayState.Weekend or DayState.Holiday => "off",
        DayState.Complete => "done",
        DayState.Locked => "locked",
        _ => day.Remaining <= 0 ? "ready" : "short"
    };

    public static string CellText(DraftDay day) => day.Report.State switch
    {
        DayState.Weekend => day.Report.Logged > 0 ? Hours(day.Report.Logged) : "",
        DayState.Holiday => "Holiday",
        DayState.Complete => Hours(day.Report.Logged),
        _ => $"\u2212{Hours(day.Report.Gap)}"
    };

    public static string KindText(DraftDay day) => day.Report.State switch
    {
        DayState.Weekend => "weekend",
        DayState.Holiday => "holiday",
        DayState.Complete => $"{Hours(day.Report.Logged)} logged, complete",
        DayState.Locked => $"{Hours(day.Report.Gap)} missing, already with the approver",
        _ => $"{Hours(day.Report.Gap)} missing, {Hours(day.Drafted)} in your draft"
    };

    /// <summary>Why a day has nothing in the draft, or null when there is nothing to explain.</summary>
    public static string? Note(DraftDay day) => day.Report switch
    {
        { State: DayState.Locked } => "Part of this day was already submitted, approved or rejected, so it is left alone.",
        { State: DayState.Short, Suggestions.Count: 0, LeftOut.Count: 0 } => "No DevOps activity was found. Fill this day in yourself.",
        { State: DayState.Short, Suggestions.Count: 0 } => "None of the tasks below could be used. Fill this day in yourself.",
        _ when day.Report.Suggestions.Count > 0 && day.Lines.Count == 0 => "You removed every suggestion for this day.",
        _ => null
    };

    /// <summary>How the draft compares with a full day.</summary>
    public static string Balance(DraftDay day) => day.Remaining switch
    {
        0 => "This fills the day.",
        > 0 => $"{Hours(day.Remaining)} still missing.",
        _ => $"This is {Hours(-day.Remaining)} more than a full day. You can keep it if that is right."
    };
}
