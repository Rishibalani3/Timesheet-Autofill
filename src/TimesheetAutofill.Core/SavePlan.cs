using System.Globalization;

namespace TimesheetAutofill.Core;

/// <summary>
/// Works out what to send for one timesheet. No network calls.
///
/// Business Central deletes every open line, and every open day, that a save leaves out. So a save
/// always holds all open lines exactly as they were read, and the new hours go only into empty days.
/// </summary>
public static class SavePlan
{
    /// <summary>The kinds of line Business Central takes back in a save.</summary>
    private static readonly HashSet<string> KnownTypes = [SheetLine.ProjectType, "Absence", "Resource", "Service"];

    private const int MaxDescription = 100;

    /// <returns>Every open line the timesheet should have.</returns>
    public static IReadOnlyList<SheetLine> Build(SheetContent sheet, Draft draft, IEnumerable<Addition> additions)
    {
        var lines = sheet.Lines.Where(l => l.Status == LineStatus.Open).ToList();
        if (lines.FirstOrDefault(l => l.LineNo == 0 || !KnownTypes.Contains(l.Type ?? "")) is { } unknown)
            throw new UserFacingException(
                $"The open line \"{unknown.Description}\" is of a kind the app cannot send back safely, so nothing was saved.");

        foreach (var a in additions.OrderBy(a => a.Date).ThenBy(a => a.TaskId))
        {
            var target = draft.Target(a.TaskId) ?? throw new UserFacingException($"Choose a project task for {draft.Label(a.TaskId)} first.");
            if (a.Date < sheet.Sheet.Start || a.Date > sheet.Sheet.End) throw new ArgumentException("The day is not on this timesheet.");

            var text = draft.Text(a.TaskId);
            var place = lines.FindIndex(l => l.Type == SheetLine.ProjectType && string.IsNullOrWhiteSpace(l.AbsenceCode)
                && l.IsFor(target) && l.On(a.Date) == 0 && DayNotes.With(l.Notes, a.Date, text) is not null);

            if (place < 0)
            {
                var name = target.TaskName.Length <= MaxDescription ? target.TaskName : target.TaskName[..MaxDescription];
                lines.Add(new SheetLine(sheet.Sheet.TimesheetNo, target.ProjectNo, target.TaskNo, name, LineStatus.Open,
                    new Dictionary<DateOnly, decimal>()) { Type = SheetLine.ProjectType });
                place = lines.Count - 1;
            }

            var line = lines[place];
            lines[place] = line with
            {
                Notes = DayNotes.With(line.Notes, a.Date, text),
                Hours = new Dictionary<DateOnly, decimal>(line.Hours) { [a.Date] = a.Hours }
            };
        }

        return lines;
    }

    /// <summary>
    /// Whether two readings hold the same. A line with no number yet matches any line with the same
    /// content, because Business Central gives the number.
    /// </summary>
    public static bool Same(IReadOnlyList<SheetLine> expected, IReadOnlyList<SheetLine> actual)
    {
        var rest = actual.ToList();
        foreach (var line in expected.OrderByDescending(l => l.LineNo))
        {
            var place = rest.FindIndex(l => (line.LineNo == 0 || l.LineNo == line.LineNo) && Content(l) == Content(line));
            if (place < 0) return false;
            rest.RemoveAt(place);
        }
        return rest.Count == 0;
    }

    private static string Content(SheetLine line) => string.Join('\u001f',
        [line.Status.ToString(), .. new[] { line.Type, line.ProjectNo, line.TaskNo, line.AbsenceCode, line.Description, line.Notes }
                .Select(t => (t ?? "").ReplaceLineEndings("\n").Trim()),
         .. line.Hours.Where(h => h.Value != 0).OrderBy(h => h.Key)
                .Select(h => $"{h.Key:yyyy-MM-dd}={h.Value.ToString("0.#####", CultureInfo.InvariantCulture)}")]);
}
