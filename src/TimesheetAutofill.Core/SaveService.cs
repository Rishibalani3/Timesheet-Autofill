namespace TimesheetAutofill.Core;

/// <param name="Saved">What is on the timesheet now.</param>
/// <param name="Problem">Why the rest is not. Null when everything was saved.</param>
public sealed record SaveResult(IReadOnlyList<Addition> Saved, string? Problem);

/// <summary>Puts a draft on the timesheet, and checks that nothing else changed.</summary>
public sealed class SaveService(ITimesheetSource timesheets)
{
    public string? CannotSave => timesheets.CannotSave;

    /// <param name="ct">Only stops the checks. A save that has started is always followed to its end.</param>
    public async Task<SaveResult> SaveAsync(Draft draft, CancellationToken ct)
    {
        var saved = new List<Addition>();
        try
        {
            if (CannotSave is { } reason) throw new UserFacingException(reason);
            if (draft.Additions.Count == 0) throw new UserFacingException("There is nothing to save.");
            if (draft.Undecided.Count > 0)
                throw new UserFacingException($"Choose a project task for #{string.Join(", #", draft.Undecided)} first.");

            var bySheet = draft.Additions.GroupBy(a =>
                draft.Week.Sheets.FirstOrDefault(s => s.Sheet.Start <= a.Date && a.Date <= s.Sheet.End)?.Sheet.TimesheetNo
                ?? throw new UserFacingException(
                    $"Business Central has no timesheet for {Draft.Name(a.Date)}. It must be created there first. Nothing was saved.")).ToList();

            // Read again, for the employee named in the settings, so another person's can never be written to.
            var own = await timesheets.GetWeeksAsync(draft.Week.Start, draft.Week.Start.AddDays(6), ct);

            // Every timesheet is checked before the first one is written.
            var plans = new List<(SheetContent Now, List<Addition> Additions, IReadOnlyList<SheetLine> Open)>();
            foreach (var group in bySheet)
            {
                var sheet = own.FirstOrDefault(s => s.TimesheetNo == group.Key) ?? throw Changed();
                var now = new SheetContent(sheet, await timesheets.GetLinesAsync(sheet.TimesheetNo, ct));
                if (!SavePlan.Same(draft.Week.Sheets.First(s => s.Sheet.TimesheetNo == group.Key).Lines, now.Lines)) throw Changed();
                plans.Add((now, group.ToList(), SavePlan.Build(now, draft, group)));
            }

            foreach (var (now, additions, open) in plans)
            {
                await WriteAsync(now, open);
                saved.AddRange(additions);
            }

            return new SaveResult(saved, null);
        }
        catch (UserFacingException ex)
        {
            return new SaveResult(saved, saved.Count == 0 ? ex.Message : $"Only part of the week was saved. {ex.Message}");
        }
    }

    private async Task WriteAsync(SheetContent before, IReadOnlyList<SheetLine> open)
    {
        UserFacingException? refused = null;
        try { await timesheets.SaveAsync(before.Sheet.TimesheetNo, open, CancellationToken.None); }
        catch (UserFacingException ex) { refused = ex; }

        // The answer can get lost after Business Central has saved, so the timesheet itself decides.
        IReadOnlyList<SheetLine> after;
        try { after = await timesheets.GetLinesAsync(before.Sheet.TimesheetNo, CancellationToken.None); }
        catch (UserFacingException ex)
        {
            throw new UserFacingException(
                $"The app could not check whether your time was saved. Press Read again before you save once more. {refused?.Message ?? ex.Message}");
        }

        if (SavePlan.Same([.. before.Lines.Where(l => l.Status != LineStatus.Open), .. open], after)) return;
        if (SavePlan.Same(before.Lines, after))
            throw new UserFacingException($"Nothing was saved. {refused?.Message ?? "Business Central accepted the request but changed nothing."}");
        throw new UserFacingException(
            "The timesheet is not what the app expected after saving. Check this week in your usual timesheet portal, then press Read again.");
    }

    private static UserFacingException Changed() =>
        new("Your timesheet was changed since you opened it here. Press Read again and check the list once more. Nothing was saved.");
}
