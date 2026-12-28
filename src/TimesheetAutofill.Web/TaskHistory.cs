using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Web;

/// <summary>A DevOps task that was filled in from this app, or marked as done.</summary>
/// <param name="Completed">Its completed hours when it was marked as done, or else when it was last filled.</param>
/// <param name="Done">Marked by the person, so only completed hours added later are offered.</param>
/// <param name="Skipped">Completed hours that were not on a timesheet when it was marked as done. They are never offered.</param>
public sealed record FilledTask(
    int Id, string Title, decimal Completed, bool Done, IReadOnlyDictionary<DateOnly, decimal> Hours, decimal Skipped = 0);

/// <summary>
/// Remembers filled and done tasks after the app closes, in one small file on this computer. The
/// file holds task numbers, titles and hours, so it is kept outside the project folder.
/// </summary>
/// <param name="path">Null to remember nothing after closing, as with made-up data.</param>
public sealed class TaskHistory(string? path)
{
    private readonly Lock _lock = new();
    private Dictionary<int, FilledTask>? _tasks;

    /// <summary>Why the list may be incomplete. Null when all is well.</summary>
    public string? Problem { get; private set; }

    /// <summary>Each environment, company and employee has its own file, so a test never hides real tasks.</summary>
    public static string? PathFor(AppSettings settings)
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (settings.Bc is not { } bc || folder == "") return null;
        var owner = string.Join('\n', bc.TenantId, bc.Environment, bc.Company, bc.EmployeeNo, settings.DevOps?.Organization).ToLowerInvariant();
        return Path.Combine(folder, "TimesheetAutofill",
            $"filled-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)))[..12]}.json");
    }

    public IReadOnlyList<FilledTask> All { get { lock (_lock) return [.. Tasks.Values]; } }

    /// <summary>Marked as done, with no extra hours to add.</summary>
    public bool Hides(Offer offer)
    {
        lock (_lock) return Tasks.GetValueOrDefault(offer.Task.Id) is { Done: true } && Extra(offer) == 0;
    }

    /// <summary>
    /// Completed hours added after the task was marked as done that are not on a timesheet yet.
    /// 0 when it is not marked.
    /// </summary>
    public decimal Extra(Offer offer)
    {
        lock (_lock)
            return Tasks.GetValueOrDefault(offer.Task.Id) is { Done: true } known && offer.Task.CompletedHours > known.Completed
                ? Math.Max(0, offer.Task.CompletedHours - known.Skipped - offer.Logged) : 0;
    }

    /// <summary>Completed hours the person chose not to log, by marking the task as done.</summary>
    public decimal Skipped(int id)
    {
        lock (_lock) return Tasks.GetValueOrDefault(id)?.Skipped ?? 0;
    }

    /// <summary>Remembers saved hours. A done task stays done, so its next extra hours are recognized too.</summary>
    public void Filled(WorkedTask task, IEnumerable<Addition> saved) => Change(task.Id, known =>
    {
        var hours = new Dictionary<DateOnly, decimal>(known?.Hours ?? new Dictionary<DateOnly, decimal>());
        foreach (var a in saved) hours[a.Date] = a.Hours;
        return known is { Done: true } ? known with { Title = task.Title, Hours = hours }
            : new FilledTask(task.Id, task.Title, task.CompletedHours, false, hours);
    });

    /// <param name="offer">As it is now. Null when it was not read this time.</param>
    public bool Mark(int id, Offer? offer, bool done)
    {
        lock (_lock) if (offer is null && !Tasks.ContainsKey(id)) return false;
        Change(id, known =>
        {
            var hours = known?.Hours ?? new Dictionary<DateOnly, decimal>();
            var completed = offer?.Task.CompletedHours ?? known!.Completed;
            var logged = offer?.Logged ?? hours.Values.Sum();
            return new FilledTask(id, offer?.Task.Title ?? known!.Title, completed, done, hours, done ? Math.Max(0, completed - logged) : 0);
        });
        return true;
    }

    private void Change(int id, Func<FilledTask?, FilledTask> change)
    {
        lock (_lock)
        {
            Tasks[id] = change(Tasks.GetValueOrDefault(id));
            if (path is null) return;
            try
            {
                // Written beside the old file and then swapped, so a crash cannot leave half a file.
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".new", JsonSerializer.Serialize(Tasks.Values));
                File.Move(path + ".new", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Problem = "The list of filled tasks could not be saved on this computer, so it is lost when the app closes.";
            }
        }
    }

    private Dictionary<int, FilledTask> Tasks => _tasks ??= Read();

    private Dictionary<int, FilledTask> Read()
    {
        if (path is null || !File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<FilledTask>>(File.ReadAllText(path))!.ToDictionary(t => t.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NullReferenceException)
        {
            Problem = "The earlier list of filled tasks could not be read, so a new one was started.";
            try { File.Copy(path, path + ".unreadable", overwrite: true); }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            return [];
        }
    }
}
