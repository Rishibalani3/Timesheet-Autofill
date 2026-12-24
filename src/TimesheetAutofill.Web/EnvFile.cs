namespace TimesheetAutofill.Web;

/// <summary>
/// Loads a .env file into environment variables. A variable that is already set wins, so a hosting
/// service's own settings are never replaced. Values are never written out, only names.
/// </summary>
public sealed class EnvFile
{
    private readonly HashSet<string> _used = [];
    private readonly HashSet<string> _overruled = [];
    private readonly List<string> _warnings = [];

    /// <summary>Anything about the file that could make a setting differ from what was meant.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>Looks in this folder, then each folder above it.</summary>
    public static EnvFile LoadNearest(string folder)
    {
        for (var at = new DirectoryInfo(folder); at != null; at = at.Parent)
        {
            var path = Path.Combine(at.FullName, ".env");
            if (File.Exists(path))
                return Apply(File.ReadAllLines(path), Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable);
        }

        return new EnvFile();
    }

    public static EnvFile Apply(IEnumerable<string> lines, Func<string, string?> read, Action<string, string> set)
    {
        var file = new EnvFile();

        foreach (var lineGroup in Parse(lines).Where(l => l.Value != "").GroupBy(l => l.Name))
        {
            var (name, value) = lineGroup.Last();
            if (lineGroup.Select(l => l.Value).Distinct().Count() > 1)
                file._warnings.Add($"{name} is in .env more than once, with different values. The last one is used.");

            var current = read(name);
            if (string.IsNullOrWhiteSpace(current))
            {
                set(name, value);
                file._used.Add(name);
            }
            else if (current.Trim() != value)
            {
                file._overruled.Add(name);
                file._warnings.Add($"{name} is set on this computer and in .env, with different values. " +
                                   "The one on this computer is used. Remove it there to use .env.");
            }
        }

        return file;
    }

    /// <summary>Where a setting's value came from, in words.</summary>
    public string SourceOf(string name) =>
        _used.Contains(name) ? "the .env file"
        : _overruled.Contains(name) ? "an environment variable on this computer, which replaced a different value in .env"
        : "an environment variable on this computer";

    /// <summary>
    /// NAME=value lines. Lines starting with # are notes, and so is anything after a space and a #.
    /// Quotes around a value are removed, and keep a # that belongs to it.
    /// </summary>
    public static IEnumerable<(string Name, string Value)> Parse(IEnumerable<string> lines)
    {
        foreach (var line in lines.Select(l => l.Trim()))
        {
            var split = line.IndexOf('=');
            if (split <= 0 || line.StartsWith('#')) continue;
            yield return (line[..split].Trim(), Clean(line[(split + 1)..]));
        }
    }

    private static string Clean(string text)
    {
        var value = text.Trim();
        if (value.Length > 1 && value[0] is '"' or '\'' && value.IndexOf(value[0], 1) is > 0 and var end
            && (end == value.Length - 1 || value[(end + 1)..].TrimStart().StartsWith('#')))
            return value[1..end];

        var note = text.IndexOf(" #", StringComparison.Ordinal);
        return note < 0 ? value : text[..note].Trim();
    }
}
