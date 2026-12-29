using System.Text.Json;

namespace TimesheetAutofill.Web;

/// <summary>
/// A list kept on this computer after the app closes. It can hold names and hours, so it is outside
/// the project folder. Callers make sure that only one change happens at a time.
/// </summary>
/// <param name="path">Null to keep nothing after closing, as with made-up data.</param>
/// <param name="what">What the list is, for messages.</param>
public sealed class LocalFile<T>(string? path, string what)
{
    /// <summary>Why the list may be incomplete. Null when all is well.</summary>
    public string? Problem { get; private set; }

    /// <summary>Null when the computer has no folder for it.</summary>
    public static string? PathFor(string name) =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } folder
            ? Path.Combine(folder, "TimesheetAutofill", name) : null;

    public void Write(IEnumerable<T> items)
    {
        if (path is null) return;
        try
        {
            // Written beside the old file and then swapped, so a crash cannot leave half a file.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".new", JsonSerializer.Serialize(items));
            File.Move(path + ".new", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Problem = $"The list of {what} could not be saved on this computer, so it is lost when the app closes.";
        }
    }

    public IReadOnlyList<T> Read()
    {
        if (path is null || !File.Exists(path)) return [];
        try
        {
            var items = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path));
            return items is null || items.Contains(default!) ? throw new JsonException("An item is empty.") : items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Problem = $"The earlier list of {what} could not be read, so a new one was started.";
            try { File.Copy(path, path + ".unreadable", overwrite: true); }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            return [];
        }
    }
}
