using System.Text.RegularExpressions;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Clients;

/// <summary>One Business Central web service, with the names its fields have there.</summary>
public sealed partial class BcService
{
    private readonly Dictionary<string, string> _fields;

    public string Name { get; }

    /// <summary>The Business Central name of a field, from the word this app uses for it.</summary>
    public string this[string word] => _fields[word];

    /// <summary>False for an optional field that the setting leaves out.</summary>
    public bool Has(string word) => _fields.ContainsKey(word);

    public string AllFields => string.Join(",", _fields.Values);

    /// <summary>Letters, numbers and underscores only, because these names go into addresses.</summary>
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ValidName();

    /// <param name="setting">Written as "Service: field, field", with the fields in the order of <paramref name="words"/>.</param>
    /// <param name="words">Those at the end that finish with "?" are optional, but only all together.</param>
    public BcService(string setting, params string[] words)
    {
        var parts = setting.Split(':', 2, StringSplitOptions.TrimEntries);
        var fields = parts.Length == 2 ? parts[1].Split(',', StringSplitOptions.TrimEntries) : [];

        var names = words.Select(w => w.TrimEnd('?')).ToList();
        var optional = names.Where((_, i) => words[i].EndsWith('?')).ToList();

        if (fields.Length != names.Count && fields.Length != names.Count - optional.Count || !fields.Prepend(parts[0]).All(ValidName().IsMatch))
            throw new UserFacingException($"must be a service name, a colon, then the names of these fields: {string.Join(", ", names)}" +
                (optional.Count > 0 ? $" (optional: {string.Join(", ", optional)})." : "."));

        Name = parts[0];
        _fields = names.Zip(fields).ToDictionary(p => p.First, p => p.Second);
    }
}

/// <summary>
/// What each web service and field is called in Business Central. The names come from settings,
/// because they differ between companies.
/// </summary>
public sealed record BcServices(
    BcService Employees, BcService Timesheets, BcService Lines, BcService LineHours, BcService Tasks,
    BcService Projects, BcService Calendars, BcService Holidays, BcService WorkingHours)
{
    /// <param name="read">Turns a setting's name and its fields into a service.</param>
    public static BcServices Load(Func<string, string[], BcService> read) => new(
        read("BC_SERVICE_EMPLOYEES", ["number", "resource", "email", "status", "time zone", "holiday zone"]),
        read("BC_SERVICE_TIMESHEETS", ["number", "first day", "last day", "resource"]),
        read("BC_SERVICE_LINES", ["timesheet", "line", "status", "description", "project", "task", "type?", "notes?", "absence code?"]),
        read("BC_SERVICE_LINE_HOURS", ["timesheet", "line", "date", "hours"]),
        read("BC_SERVICE_TASKS", ["project", "number", "name", "type", "DevOps ID"]),
        read("BC_SERVICE_PROJECTS", ["number", "name", "blocked", "status", "DevOps ID?"]),
        read("BC_SERVICE_CALENDARS", ["code", "year", "zone"]),
        read("BC_SERVICE_HOLIDAYS", ["code", "date"]),
        read("BC_SERVICE_WORKING_HOURS", ["zone", "hours"]));

    /// <summary>
    /// The action that saves a week. Its service is the one for timesheets. The words after the
    /// name are the ones it uses in its text: the text itself, then those of a timesheet, a line and a day.
    /// </summary>
    public static BcService LoadSaving(Func<string, string[], BcService> read) => read("BC_SERVICE_SAVE",
        ["text", "timesheet", "lines", "line", "type", "description", "notes", "project", "task", "absence code", "days", "date", "hours"]);
}
