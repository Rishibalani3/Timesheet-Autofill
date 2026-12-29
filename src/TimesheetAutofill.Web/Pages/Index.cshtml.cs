using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Web.Pages;

public class IndexModel(ReportService reports, SaveService saving, DraftStore store, TaskHistory history, RegularTasks regular, AppSettings settings, TimeProvider clock) : PageModel
{
    private const string DateFormat = "yyyy-MM-dd";
    private const string HoursPrefix = "hours:";
    private const string TextPrefix = "text:";
    private const string TargetPrefix = "target:";

    public Draft? Draft { get; private set; }
    public IReadOnlyList<string> Errors { get; private set; } = [];
    public string? Message { get; private set; }
    public bool Reviewing { get; private set; }

    /// <summary>The week in the heading, even when nothing has been read yet.</summary>
    public DateOnly Week { get; private set; }

    public void OnGet() => Show();

    /// <summary>Opens a week. It is read only the first time, or when <paramref name="again"/> is set.</summary>
    public async Task<IActionResult> OnGetOpenAsync(DateOnly? week, bool again, CancellationToken ct)
    {
        if (!ModelState.IsValid) return Show("That is not a week.");
        store.Reviewing = false;

        var start = week is { } day ? Period.Monday(day) : (DateOnly?)null;
        var known = start is { } monday ? store.Find(monday) : null;
        if (known is not null && !again)
        {
            store.Show(known);
            return RedirectToPage(null, "");
        }

        try
        {
            var read = await reports.RunAsync(start, ct, regular.All);

            // Looked up again, because it may have been changed while Business Central was answering.
            if (store.Find(read.Start) is { } before)
            {
                var (moved, dropped) = before.MovedTo(read);
                store.Show(moved);
                store.Message = "Read again." + (dropped == 0 ? ""
                    : $" {dropped} of your {(before.Additions.Count == 1 ? "entry" : "entries")} left your draft, because the time is on your timesheet now or the task is no longer offered.");
            }
            else store.Show(Draft.From(read, store.Current?.Targets));
        }
        catch (UserFacingException ex) { return Show(ex.Message); }

        // Leaves an address that can be refreshed without reading again.
        return RedirectToPage(null, "");
    }

    /// <summary>
    /// Every button sends the whole draft, so nothing typed elsewhere on the page is lost.
    /// <paramref name="action"/> is "add:day:task", "remove:task", "fill", "review", "close",
    /// "daily:task", "keep", "forget:task", "done:task", "undo:task", "save:list" or "update".
    /// </summary>
    public async Task<IActionResult> OnPostEditAsync(Guid draftId, string? action, CancellationToken ct)
    {
        ModelState.Clear();
        if (store.Current is not { } draft || draft.Id != draftId)
            return Show("This page was out of date, so your last change was not made. This is the newest version.");

        var (hours, texts, targets) = Typed();
        var (changed, found) = draft.WithTyped(hours, texts, targets);
        var problems = found.ToList();
        string? message = null;

        switch ((action ?? "").Split(':'))
        {
            case ["add", var on, var id] when TryDay(on, out var day) && int.TryParse(id, out var task):
                (changed, message) = changed.Add(task, day, NotLeft);
                break;
            case ["remove", var id] when int.TryParse(id, out var task):
                changed = changed.Without(task);
                message = $"Removed your new hours for {draft.Label(task)}.";
                break;
            case ["fill"]:
                (changed, message) = changed.Fill(NotLeft, history.Hides);
                break;
            case ["daily", var id] when int.TryParse(id, out var task):
                (changed, message) = changed.AddDaily(task);
                break;
            case ["keep"]:
                (message, var refused) = Keep(changed);
                if (refused is not null) problems.Add(refused);
                changed = changed with { Week = changed.Week.With(regular.All) };
                store.Use(regular.All);
                break;
            case ["forget", var id] when int.TryParse(id, out var task):
                var name = changed.Label(task);
                if (changed.Added(task) + store.AddedElsewhere(task) > 0)
                    message = $"{name} has new hours that are not saved yet. Save or remove them first.";
                else if (regular.Remove(task))
                {
                    message = $"Took {name} off your regular tasks.";
                    changed = changed with { Week = changed.Week.With(regular.All) };
                    store.Use(regular.All);
                }
                break;
            case ["done", var id] when int.TryParse(id, out var task):
                message = changed.Added(task) + store.AddedElsewhere(task) > 0 ? $"#{task} has new hours that are not saved yet. Save or remove them first."
                    : history.Mark(task, changed.Offer(task), true) ? $"#{task} is done, so it is no longer offered. You can bring it back under Filled tasks." : null;
                break;
            case ["undo", var id] when int.TryParse(id, out var task):
                message = history.Mark(task, changed.Offer(task), false) ? $"#{task} is no longer marked as done." : null;
                break;
            case ["review"]:
                problems.AddRange(changed.Undecided.Select(id => $"Choose a project task for #{id}."));
                break;
            case ["save", var list] when problems.Count == 0:
                store.Show(changed);
                // Only what was on the screen is saved, even if this is an old tab.
                if (list == Stamp(changed)) return await SaveAsync(changed, ct);
                store.Reviewing = true;
                return Show("The list has changed since you opened it, so nothing was saved. Check it once more.");
        }

        store.Show(changed);
        store.Message = message;
        store.Reviewing = action == "review" && problems.Count == 0 && changed.Additions.Count > 0;
        return problems.Count > 0 ? Show([.. problems]) : RedirectToPage(null, "");
    }

    /// <summary>Adds the task that was picked to the regular tasks.</summary>
    private (string? Message, string? Problem) Keep(Draft draft)
    {
        (NewTask, NewName) = (Request.Form["new-task"].ToString(), string.Join(' ', Request.Form["new-name"].ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        if (draft.Week.Choices.FirstOrDefault(c => c.Key == NewTask) is not { } target) return (null, "Choose the project task of the new regular task.");
        var name = NewName == "" ? target.TaskName.Trim() : NewName;
        if (RegularTask.Problem(name) is { } problem) return (null, problem);
        return regular.Add(new RegularTask(name, target.ProjectNo, target.TaskNo))
            ? ($"Added {name} to your regular tasks.", null) : (null, $"{name} is one of your regular tasks already.");
    }

    private async Task<IActionResult> SaveAsync(Draft draft, CancellationToken ct)
    {
        if (!store.StartSaving()) return Show("Your time is already being saved.");
        try
        {
            store.Reviewing = false;
            var result = await saving.SaveAsync(draft, ct);
            if (result.Saved.Count == 0) return Show(result.Problem!);

            foreach (var task in result.Saved.Where(a => draft.Offer(a.TaskId) is { Regular: false }).GroupBy(a => a.TaskId)) history.Filled(draft.Offer(task.Key)!.Task, task);
            draft = draft with { Additions = draft.Additions.Except(result.Saved).ToList() };
            store.Show(draft);
            store.Message = $"Saved {Draft.Hours(result.Saved.Sum(a => a.Hours))} to your timesheet. It is not submitted yet.";

            // The time is saved whatever happens here, so a failure must not look like a failed save.
            try { store.Show(draft.MovedTo(await reports.RunAsync(draft.Week.Start, CancellationToken.None, regular.All)).Draft); }
            catch (UserFacingException) { store.Message += " Press Read again to see it."; }

            return result.Problem is null ? RedirectToPage(null, "") : Show(result.Problem);
        }
        finally { store.EndSaving(); }
    }

    private (Dictionary<(DateOnly, int), string> Hours, Dictionary<int, string> Texts, Dictionary<int, string> Targets) Typed()
    {
        var targets = new Dictionary<int, string>();
        var hours = new Dictionary<(DateOnly, int), string>();
        var texts = new Dictionary<int, string>();

        foreach (var (name, value) in Request.Form)
        {
            if (name.StartsWith(TextPrefix) && int.TryParse(name[TextPrefix.Length..], out var line)) texts[line] = value.ToString();
            if (name.StartsWith(TargetPrefix) && int.TryParse(name[TargetPrefix.Length..], out var chosen)) targets[chosen] = value.ToString();
            if (!name.StartsWith(HoursPrefix)) continue;

            var key = name[HoursPrefix.Length..].Split(':');
            if (key.Length == 2 && TryDay(key[0], out var day) && int.TryParse(key[1], out var task))
                hours[(day, task)] = value.ToString();
        }

        return (hours, texts, targets);
    }

    private PageResult Show(params string[] errors)
    {
        Errors = errors;
        Draft = store.Current;
        Week = Draft?.Week.Start ?? Today;
        (Message, store.Message) = (store.Message, null);
        Reviewing = store.Reviewing && Draft is not null;
        return Page();
    }

    private static bool TryDay(string text, out DateOnly day) =>
        DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    // ---------------- weeks ----------------

    /// <summary>This computer's own week, which is close enough for the buttons.</summary>
    private DateOnly Today => Period.Monday(Now);
    private DateOnly Now => DateOnly.FromDateTime(clock.GetLocalNow().Date);

    public bool HasEarlier => Week > Period.First(Now);
    public bool HasLater => Week < Today;
    public bool IsKnown(DateOnly week) => store.Find(week) is not null;

    public string WeekName
    {
        get
        {
            var end = Week.AddDays(6);
            var first = Week.Month == end.Month ? $"{Week.Day}" : Format(Week, "d MMM");
            return $"{first} to {Format(end, "d MMM yyyy")}";
        }
    }

    // ---------------- rows ----------------

    /// <param name="Name">The form name of the box for hours that can still be changed. Null for fixed hours.</param>
    public sealed record Cell(WeekDay Day, string? Name, decimal Hours);

    /// <param name="Line">Null for a line that is not on the timesheet yet.</param>
    /// <param name="TaskId">The DevOps task with new hours on this row. Null when it has none.</param>
    public sealed record Row(string Project, string? Task, string Text, NamedLine? Line, int? TaskId, IReadOnlyList<Cell> Cells)
    {
        public decimal Total => Cells.Sum(c => c.Hours);
    }

    public IEnumerable<Row> Rows()
    {
        var draft = Draft!;
        foreach (var line in draft.Week.Lines)
            yield return new Row(line.Project, line.Task, line.Line.Description ?? line.Task ?? line.Project, line, null,
                draft.Week.Days.Select(day => new Cell(day, null, line.Line.On(day.Date))).ToList());

        foreach (var id in draft.Additions.Select(a => a.TaskId).Distinct())
            yield return new Row(draft.Target(id)?.ProjectName ?? draft.Offer(id)!.Project?.ProjectName ?? "Not chosen yet",
                draft.Target(id)?.TaskName, draft.Text(id), null, id,
                draft.Week.Days.Select(day => draft.Additions.FirstOrDefault(a => a.TaskId == id && a.Date == day.Date) is { } added
                    ? new Cell(day, $"{HoursPrefix}{Key(day.Date)}:{id}", added.Hours) : new Cell(day, null, 0)).ToList());
    }

    /// <summary>The project tasks to choose from, by project, with the project used last at the top.</summary>
    public IEnumerable<IGrouping<string, BcTask>> Choices(int task) => Draft!.Choices(task).GroupBy(c => c.ProjectName);

    // ---------------- tasks ----------------

    /// <summary>The tasks beside the week, without those marked as done. Done tasks with extra hours come first.</summary>
    public IReadOnlyList<Offer> Offers => Draft!.Week.Offers.Where(o => !history.Hides(o)).OrderByDescending(o => Extra(o) > 0).ToList();

    private decimal NotLeft(int task) => store.AddedElsewhere(task) + history.Skipped(task);

    public string? HistoryProblem => history.Problem;
    public string? RegularProblem => regular.Problem;
    public bool CanRemove(int task) => regular.CanRemove(task);

    /// <summary>What was filled in for a new regular task, when it could not be added.</summary>
    public string? NewTask { get; private set; }
    public string? NewName { get; private set; }

    /// <summary>Hours completed after the task was marked as done, and not on a timesheet yet.</summary>
    public decimal Extra(Offer offer) => history.Extra(offer);

    /// <param name="Done">Null when it needs no mark, because all its hours are on the timesheet.</param>
    public sealed record Filled(WorkedTask Task, string Text, bool? Done);

    /// <summary>
    /// Every task that has hours on a timesheet or was marked as done: those of this reading, and
    /// those remembered from earlier. The latest come first, and the done ones last.
    /// </summary>
    public IReadOnlyList<Filled> FilledTasks()
    {
        var known = history.All.ToDictionary(t => t.Id);
        var now = Draft!.Week.Offers.Where(o => o.Logged > 0 || history.Hides(o)).ToDictionary(o => o.Task.Id);
        var complete = Draft.Week.LeftOut.ToDictionary(l => l.Task.Id);

        return known.Keys.Union(now.Keys).Union(complete.Keys).Select(id =>
        {
            var last = known.GetValueOrDefault(id)?.Hours.Keys.DefaultIfEmpty().Max() ?? default;
            var from = last == default ? "" : $" Last filled from here for {Draft.Name(last)}.";
            var filled = complete.TryGetValue(id, out var all) ? new Filled(all.Task, all.Reason + from, null)
                : now.TryGetValue(id, out var offer) ? new Filled(offer.Task, Progress(offer) + "." + from, history.Hides(offer))
                : new Filled(new WorkedTask(id, known[id].Title, 0, Evidence.None),
                    $"{Draft.Hours(known[id].Hours.Values.Sum())} filled from here.{from}", known[id].Done && Draft.Offer(id) is null);
            return (Filled: filled, Last: last);
        }).OrderBy(x => x.Filled.Done == true).ThenByDescending(x => x.Last).ThenByDescending(x => x.Filled.Task.Id).Select(x => x.Filled).ToList();
    }

    // ---------------- wording ----------------

    public static string TextName(int task) => $"{TextPrefix}{task}";
    public static string TargetName(int task) => $"{TargetPrefix}{task}";
    public static string Key(DateOnly day) => Format(day, DateFormat);
    public static string Number(decimal hours) => hours.ToString("0.##", CultureInfo.InvariantCulture);
    public static string Format(DateOnly day, string format) => day.ToString(format, CultureInfo.InvariantCulture);

    public string? TaskLink(int id) => settings.DevOps is { } devOps
        ? $"https://dev.azure.com/{Uri.EscapeDataString(devOps.Organization)}/_workitems/edit/{id}" : null;

    public string Summary
    {
        get
        {
            var missing = Draft!.Week.Days.Sum(Draft.Missing);
            return $"{Draft.Hours(Draft.Week.Days.Sum(Draft.Total))} filled, " +
                   (missing > 0 ? $"{Draft.Hours(missing)} missing" : "nothing missing so far");
        }
    }

    /// <summary>The words under a day's date, and how they should look.</summary>
    public (string Text, string Look) Note(WeekDay day)
    {
        var over = Draft!.Total(day) - day.Target;
        return day switch
        {
            { State: DayState.Holiday } => ("Holiday", "quiet"),
            { State: DayState.Weekend } when over == 0 => ("Off", "quiet"),
            _ when over == 0 => ("Full", "good"),
            _ when over > 0 => ($"{Draft.Hours(over)} over", "bad"),
            { State: DayState.Later } => ("Later", "quiet"),
            _ => ($"{Draft.Hours(-over)} short", "bad")
        };
    }

    /// <summary>The words on a day's button, when choosing where to add a task.</summary>
    public string Room(WeekDay day) =>
        Draft!.Missing(day) is > 0 and var hours ? $"{Draft.Hours(hours)} free" : Note(day).Text;

    public string Progress(Offer offer)
    {
        var filled = offer.Logged + Draft!.Added(offer.Task.Id) + store.AddedElsewhere(offer.Task.Id);
        var goal = offer.Task.Goal;
        var left = goal - filled - history.Skipped(offer.Task.Id);
        return (offer.Task.CompletedHours > 0 ? $"{Draft.Hours(goal)} completed" : goal > 0 ? $"No completed hours, {Draft.Hours(goal)} estimated" : "No hours in DevOps")
            + (goal > 0 || filled > 0 ? $", {Draft.Hours(filled)} filled" : "")
            + (left > 0 ? $", {Draft.Hours(left)} left" : "");
    }

    public static string Because(Offer offer)
    {
        if (offer.Worked.Count == 0) return "Assigned to you, no work by you found";

        string On(Evidence kind) => string.Join(", ",
            offer.Worked.Where(w => w.Value.HasFlag(kind)).Select(w => w.Key).Order().Select(Draft.Name));
        var (updated, committed) = (On(Evidence.TaskUpdate), On(Evidence.Commit));
        return updated == "" ? $"You made commits on {committed}"
            : committed == "" ? $"You updated it on {updated}"
            : $"You updated it on {updated}, with commits on {committed}";
    }

    /// <summary>The completed hours the person entered, by day. Null when there are none.</summary>
    public static string? Entered(Offer offer) => offer.Completed.Count == 0 ? null
        : "You entered " + string.Join(", ", offer.Completed.OrderBy(c => c.Key).Select(c => $"{Draft.Hours(c.Value)} on {Draft.Name(c.Key)}"));

    public sealed record ReviewItem(string Day, string Text, string Where, string Hours);

    public IReadOnlyList<ReviewItem> Review() => Review(Draft!);

    private static IReadOnlyList<ReviewItem> Review(Draft draft) => draft.Additions.OrderBy(a => a.Date).ThenBy(a => a.TaskId)
        .Select(a => new ReviewItem(Draft.Name(a.Date), draft.Text(a.TaskId),
            draft.Target(a.TaskId) is { } target ? $"{target.ProjectName}, {target.TaskName} ({target.TaskNo})" : "", Draft.Hours(a.Hours))).ToList();

    /// <summary>Why the Save button is not there. Null when it is.</summary>
    public string? CannotSave => saving.CannotSave;

    /// <summary>Where a save goes, so that nobody has to guess.</summary>
    public string SavesTo => settings.Bc is { } bc ? $"\"{bc.Environment}\"" : "made-up data";

    /// <summary>A short code for the list being shown.</summary>
    public static string Stamp(Draft draft) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Review(draft)) + draft.Id)))[..16];

    public string ReviewText() => string.Join("\n", Review().Select(r => $"{r.Day}\t{r.Hours}\t{r.Where}\t{r.Text}"));

    public IEnumerable<string> ReviewWarnings()
    {
        foreach (var day in Draft!.Week.Days.Where(d => Draft.Additions.Any(a => a.Date == d.Date)))
            if (Draft.Total(day) > day.Target)
                yield return day.Target == 0
                    ? $"{Draft.Name(day.Date)} is a {(day.State == DayState.Weekend ? "weekend" : "holiday")}."
                    : $"{Draft.Name(day.Date)} would have {Draft.Hours(Draft.Total(day))}, more than a full day of {Draft.Hours(day.Target)}.";
    }
}
