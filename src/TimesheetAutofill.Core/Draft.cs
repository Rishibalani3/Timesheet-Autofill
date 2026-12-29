using System.Globalization;

namespace TimesheetAutofill.Core;

/// <summary>Hours the person wants to add for one task on one day.</summary>
public sealed record Addition(int TaskId, DateOnly Date, decimal Hours);

/// <summary>
/// What a person wants to add to one week. Nothing here changes a line that is already on the
/// timesheet. Every change gives a new draft, so one being shown cannot change.
/// </summary>
/// <param name="Texts">Descriptions the person changed, by DevOps ID.</param>
/// <param name="Targets">Project tasks for DevOps tasks that have none of their own, by DevOps ID.</param>
public sealed record Draft(
    Guid Id, WeekReport Week, IReadOnlyList<Addition> Additions, IReadOnlyDictionary<int, string> Texts,
    IReadOnlyDictionary<int, BcTask> Targets)
{
    public const decimal MaxHours = 24;

    /// <summary>Seven of these, one for each day, still fit on one line in Business Central.</summary>
    public const int MaxText = 250;

    /// <param name="targets">Choices made in other weeks.</param>
    public static Draft From(WeekReport week, IReadOnlyDictionary<int, BcTask>? targets = null) =>
        new(Guid.NewGuid(), week, [], new Dictionary<int, string>(), targets ?? new Dictionary<int, BcTask>());

    // ---------------- what it holds ----------------

    public Offer? Offer(int taskId) => Week.Offers.Concat(Week.Regular).FirstOrDefault(o => o.Task.Id == taskId);

    /// <summary>What a message calls a task: its DevOps number, or the name of a regular task.</summary>
    public string Label(int taskId) => Offer(taskId) is { Regular: true } offer ? offer.Task.Title : $"#{taskId}";

    /// <summary>Hours on a day, counting what is on the timesheet and what would be added.</summary>
    public decimal Total(WeekDay day) => day.Logged + Additions.Where(a => a.Date == day.Date).Sum(a => a.Hours);

    /// <summary>Hours a day still needs. Days that have not come yet need none.</summary>
    public decimal Missing(WeekDay day) => day.State == DayState.Working ? Math.Max(0, day.Target - Total(day)) : 0;

    public decimal Added(int taskId) => Additions.Where(a => a.TaskId == taskId).Sum(a => a.Hours);

    /// <summary>The number comes first, so it survives when a long title is cut.</summary>
    public string Text(int taskId)
    {
        if (Texts.TryGetValue(taskId, out var own)) return own;
        var usual = Offer(taskId) is { Regular: true } offer ? offer.Task.Title : $"#{taskId} {Offer(taskId)?.Task.Title}".Trim();
        return usual.Length <= MaxText ? usual : usual[..MaxText].TrimEnd();
    }

    /// <summary>Where the hours go. Null when the person still has to choose.</summary>
    public BcTask? Target(int taskId) => Offer(taskId) is { } offer
        ? offer.Target ?? Targets.GetValueOrDefault(taskId) ?? offer.Before ?? offer.Suggested : null;

    /// <summary>The project tasks to choose from. Only those of its own project, when that is known.</summary>
    public IReadOnlyList<BcTask> Choices(int taskId)
    {
        var own = Offer(taskId)?.Project is { } project
            ? Week.Choices.Where(c => string.Equals(c.ProjectNo, project.ProjectNo, StringComparison.OrdinalIgnoreCase)).ToList() : [];
        return own.Count > 0 ? own : Week.Choices;
    }

    private bool HasHours(Offer offer, DateOnly date) =>
        Week.Lines.Any(l => l.Line.IsFor(offer, date))
        || Additions.Any(a => a.TaskId == offer.Task.Id && a.Date == date);

    /// <summary>What is still to be logged for a task. Below 0 when more was logged.</summary>
    private decimal Left(Offer offer, Func<int, decimal> notLeft) =>
        offer.Task.Goal - offer.Logged - Added(offer.Task.Id) - notLeft(offer.Task.Id);

    /// <summary>The completed hours of that day, if any, but never more than what is left.</summary>
    private static decimal OnDay(Offer offer, DateOnly date, decimal left) =>
        offer.Completed.TryGetValue(date, out var done) ? Math.Min(done, left) : left;

    // ---------------- changes ----------------

    /// <summary>
    /// Adds the completed hours of the task that are not on a timesheet yet, even if that is more than a
    /// full day. A task without any gets what the day is missing, up to what is left of its estimate.
    /// A regular task gets the hours it had the last time.
    /// </summary>
    /// <param name="notLeft">Hours that are not to be added here, by DevOps ID: those in the drafts of other weeks, and those skipped by marking the task as done.</param>
    public (Draft Draft, string Message) Add(int taskId, DateOnly date, Func<int, decimal> notLeft)
    {
        if (Offer(taskId) is not { } offer || Week.Days.FirstOrDefault(d => d.Date == date) is not { } day)
            return (this, "That task or day is not available. Nothing was added.");
        if (HasHours(offer, date))
            return (this, $"{Label(taskId)} already has hours on {Name(date)}. Nothing was added.");

        var gap = day.Target - Total(day);
        var left = Left(offer, notLeft);
        var exact = offer.Task.CompletedHours > 0 && left > 0;
        var hours = offer.Regular ? gap > 0 ? Math.Min(offer.Usual ?? 1, gap) : offer.Usual ?? 1
            : exact ? Math.Min(left, MaxHours) : gap <= 0 ? 1 : left > 0 ? Math.Min(gap, left) : gap;

        var note = gap > 0 ? "" : day.State switch
        {
            DayState.Weekend => " That is a weekend, so check the hours.",
            DayState.Holiday => " That is a holiday, so check the hours.",
            _ => " That day was already full, so check the hours."
        };
        if (gap > 0 && hours > gap) note = " That is more than a full day, so check the hours.";
        if (gap > 0 && left <= 0 && offer.Task.CompletedHours > 0)
            note = " All its completed hours are on the timesheet already, so check the hours.";
        if (offer is { Regular: true, Usual: null }) note += " Type the right hours.";
        if (offer.Regular && MayBeThere(offer, date)) note += $" {offer.Target!.TaskName} has other hours that day, so check that it is not there twice.";
        var draft = this with { Additions = [.. Additions, new(taskId, date, hours)] };
        if (offer.Target is null && offer.Before is null && !Targets.ContainsKey(taskId))
        {
            // Tasks of one story often go to the same project task, so the last choice is offered again.
            var last = Additions.Where(a => Offer(a.TaskId) is { Regular: false }).Select(a => Target(a.TaskId)).Concat(Targets.Values).LastOrDefault(t => Choices(taskId).Any(c => c == t));
            if (last is not null) draft = draft with { Targets = new Dictionary<int, BcTask>(Targets) { [taskId] = last } };
            note += (last ?? offer.Suggested) is { } used ? $" It goes to {used.TaskName}, so check that." : " Choose its project task.";
        }

        return (draft, $"Added {Hours(hours)} for {Label(taskId)} on {Name(date)}.{note}");
    }

    /// <summary>
    /// Fills each short day, without the tasks that are hidden. Completed hours written on a day go first, on that day. What is still
    /// missing is shared between the tasks worked on that day, by the hours each has left or by
    /// estimate. Days that are partly with the approver are left for the person.
    /// </summary>
    public (Draft Draft, string Message) Fill(Func<int, decimal> notLeft, Func<Offer, bool>? hidden = null)
    {
        var draft = this;
        var estimated = false;
        var days = Week.Days.Where(d => !d.PartlySent).ToList();

        // Every day's own hours are placed before anything is shared, so that sharing cannot use them up.
        foreach (var day in days)
        {
            var gap = draft.Missing(day);
            var known = Usable(day).Where(o => o.Completed.ContainsKey(day.Date))
                .Select(o => (o.Task.Id, Hours: OnDay(o, day.Date, draft.Left(o, notLeft)))).ToList();
            Put(day, known.Sum(k => k.Hours) <= gap ? known
                : known.Zip(HourSplitter.Split(gap, known.Select(k => k.Hours).ToList()), (k, share) => (k.Id, share)));
        }

        foreach (var day in days)
        {
            var usable = Usable(day);
            var shares = HourSplitter.Split(draft.Missing(day), usable.Select(o => o.Task.CompletedHours > 0
                ? draft.Left(o, notLeft) : o.Task.EstimateHours).ToList());
            var parts = usable.Zip(shares, (o, share) => (Offer: o, Hours: o.Task.CompletedHours > 0
                ? Math.Min(share, draft.Left(o, notLeft)) : share)).ToList();
            estimated |= parts.Any(p => p.Hours > 0 && p.Offer.Task.CompletedHours <= 0);
            Put(day, parts.Select(p => (p.Offer.Task.Id, p.Hours)));
        }

        List<Offer> Usable(WeekDay day) => draft.Missing(day) <= 0 ? [] : Week.Offers.Where(o =>
            o.Worked.ContainsKey(day.Date) && hidden?.Invoke(o) != true && !draft.HasHours(o, day.Date)
            && (o.Task.Goal <= 0 || draft.Left(o, notLeft) > 0)).ToList();

        void Put(WeekDay day, IEnumerable<(int Id, decimal Hours)> parts) => draft = draft with
        {
            Additions = [.. draft.Additions, .. parts.Where(p => p.Hours > 0).Select(p => new Addition(p.Id, day.Date, p.Hours)).ToList()]
        };

        var count = draft.Additions.Count - Additions.Count;
        var message = count == 0 ? "Nothing could be filled for you."
            : $"Filled {count} {(count == 1 ? "entry" : "entries")} from your DevOps tasks. " +
              (estimated ? "Some have no completed hours, so those are estimates. Check the hours." : "Check the hours.");

        var left = Week.Days.Where(d => draft.Missing(d) > 0).ToList();
        if (left.Any(d => d.PartlySent)) message += " Days that are partly submitted are left for you.";
        if (left.Any(d => !d.PartlySent)) message += " Some days have no tasks you worked on, so add those yourself.";
        return (draft, message);
    }

    /// <summary>
    /// Adds a task to every day that is still short, such as a daily call. Days that have it already
    /// and days that are partly with the approver are left alone.
    /// </summary>
    public (Draft Draft, string Message) AddDaily(int taskId)
    {
        if (Offer(taskId) is not { } offer) return (this, "That task is not available. Nothing was added.");
        var days = Week.Days.Where(d => Missing(d) > 0 && !d.PartlySent && !HasHours(offer, d.Date)).ToList();
        if (days.Count == 0) return (this, $"No day needs {Label(taskId)}. Nothing was added.");

        var draft = days.Aggregate(this, (draft, day) => draft.Add(taskId, day.Date, _ => 0).Draft);
        var twice = days.Where(d => MayBeThere(offer, d.Date)).Select(d => Name(d.Date)).ToList();
        return (draft, $"Added {Label(taskId)} to {string.Join(", ", days.Select(d => Name(d.Date)))}. Check the hours."
            + (twice.Count == 0 ? "" : $" {offer.Target!.TaskName} has other hours on {string.Join(", ", twice)}, so check that it is not there twice."));
    }

    /// <summary>Whether its project task has hours that day with another text, which could be the same work.</summary>
    private bool MayBeThere(Offer offer, DateOnly date) => Week.Lines.Any(l => l.Line.IsFor(offer.Target!) && l.Line.On(date) > 0);

    public Draft Without(int taskId) => this with { Additions = Additions.Where(a => a.TaskId != taskId).ToList() };

    /// <summary>
    /// Applies what was typed. Emptying the hours removes them. A value that cannot be used is
    /// reported and the old one stays, so one mistake does not lose the other changes.
    /// </summary>
    public (Draft Draft, IReadOnlyList<string> Problems) WithTyped(
        IReadOnlyDictionary<(DateOnly, int), string> hours, IReadOnlyDictionary<int, string> texts,
        IReadOnlyDictionary<int, string>? targets = null)
    {
        var problems = new List<string>();
        var additions = new List<Addition>();

        foreach (var a in Additions)
        {
            if (!hours.TryGetValue((a.Date, a.TaskId), out var typed)) additions.Add(a);
            else if (ParseHours(typed) is { } value) additions.Add(a with { Hours = value });
            else if (!string.IsNullOrWhiteSpace(typed))
            {
                additions.Add(a);
                problems.Add($"{Label(a.TaskId)} on {Name(a.Date)}: enter more than 0 and at most {MaxHours} hours, " +
                             "with up to 2 decimals. Clear the box to remove it.");
            }
        }

        var kept = new Dictionary<int, string>(Texts);
        foreach (var (id, typed) in texts)
        {
            // A description is one line, so line breaks from pasted text become spaces.
            var text = string.Join(' ', typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text == "") kept.Remove(id);
            else if (text.Length > MaxText) problems.Add($"The description of {Label(id)} is longer than {MaxText} characters.");
            else if (text.Count(char.IsLetterOrDigit) < RegularTask.MinLetters) problems.Add($"The description of {Label(id)} needs at least {RegularTask.MinLetters} letters or numbers.");
            else kept[id] = text;
        }

        var chosen = new Dictionary<int, BcTask>(Targets);
        foreach (var (id, key) in targets ?? new Dictionary<int, string>())
            if (Week.Choices.FirstOrDefault(c => c.Key == key) is { } choice) chosen[id] = choice;

        return (this with { Additions = additions, Texts = kept, Targets = chosen }, problems);
    }

    /// <summary>
    /// Moves the additions to a newer reading of the same week. Those that are on the timesheet by
    /// now, or whose task is no longer offered, are dropped.
    /// </summary>
    public (Draft Draft, int Dropped) MovedTo(WeekReport newer)
    {
        var empty = From(newer, Targets) with { Texts = Texts };
        var kept = Additions.Where(a => empty.Offer(a.TaskId) is { } offer && !empty.HasHours(offer, a.Date)).ToList();
        return (empty with { Additions = kept }, Additions.Count - kept.Count);
    }

    /// <summary>The DevOps tasks that cannot be saved until a project task is chosen.</summary>
    public IReadOnlyList<int> Undecided => Additions.Select(a => a.TaskId).Distinct().Where(id => Target(id) is null).ToList();

    // ---------------- wording ----------------

    public static string Name(DateOnly date) => date.ToString("ddd d MMM", CultureInfo.InvariantCulture);
    public static string Hours(decimal hours) => hours.ToString("0.##", CultureInfo.InvariantCulture) + "h";

    private static decimal? ParseHours(string text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
            CultureInfo.InvariantCulture, out var hours)
        && hours is > 0 and <= MaxHours && decimal.Round(hours, 2) == hours
            ? hours : null;
}

/// <summary>The weeks opened in this run of the app. Held in memory only, for the one person using it.</summary>
public sealed class DraftStore
{
    private readonly Dictionary<DateOnly, Draft> _weeks = [];

    public Draft? Current { get; private set; }

    /// <summary>What the last change did. Shown once.</summary>
    public string? Message { get; set; }

    public bool Reviewing { get; set; }

    private int _saving;

    /// <summary>False when a save is already running, such as after a double click.</summary>
    public bool StartSaving() => Interlocked.Exchange(ref _saving, 1) == 0;

    public void EndSaving() => Interlocked.Exchange(ref _saving, 0);

    public Draft? Find(DateOnly week) => _weeks.GetValueOrDefault(week);

    public void Show(Draft draft) => Current = _weeks[draft.Week.Start] = draft;

    /// <summary>Uses another list of regular tasks in every open week.</summary>
    public void Use(IReadOnlyList<RegularTask> regular)
    {
        foreach (var (week, draft) in _weeks.ToList()) _weeks[week] = draft with { Week = draft.Week.With(regular) };
        if (Current is { } current) Current = _weeks[current.Week.Start];
    }

    /// <summary>Hours a task has in the drafts of the other weeks.</summary>
    public decimal AddedElsewhere(int taskId) =>
        _weeks.Where(w => w.Key != Current?.Week.Start).Sum(w => w.Value.Added(taskId));
}
