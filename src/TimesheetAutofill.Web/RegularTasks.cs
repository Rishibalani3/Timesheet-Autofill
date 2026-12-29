using System.Security.Cryptography;
using System.Text;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Web;

/// <summary>
/// The person's regular tasks: those from the setting REGULAR_TASKS, which can be shared, and those
/// picked in the app, which are kept in a file on this computer.
/// </summary>
/// <param name="path">Null to keep nothing after closing, as with made-up data.</param>
public sealed class RegularTasks(IReadOnlyList<RegularTask> shared, string? path)
{
    private readonly Lock _lock = new();
    private readonly LocalFile<RegularTask> _file = new(path, "regular tasks");
    private List<RegularTask>? _own;

    public string? Problem => _file.Problem;

    /// <summary>One list for all environments, so that a list made in a sandbox also works in the live company.</summary>
    public static string? PathFor(AppSettings settings)
    {
        if (settings.Bc is not { } bc) return null;
        var owner = string.Join('\n', bc.TenantId, bc.Company, bc.EmployeeNo).ToLowerInvariant();
        return LocalFile<RegularTask>.PathFor($"regular-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)))[..12]}.json");
    }

    public IReadOnlyList<RegularTask> All { get { lock (_lock) return shared.Concat(Own).DistinctBy(t => t.Id).ToList(); } }

    /// <summary>False for a task that comes from the settings, which the app does not change.</summary>
    public bool CanRemove(int id) => shared.All(t => t.Id != id);

    /// <returns>False when it is on the list already.</returns>
    public bool Add(RegularTask task)
    {
        lock (_lock)
        {
            if (shared.Concat(Own).Any(t => t.Id == task.Id)) return false;
            Own.Add(task);
            _file.Write(Own);
            return true;
        }
    }

    public bool Remove(int id)
    {
        lock (_lock)
        {
            if (Own.RemoveAll(t => t.Id == id) == 0) return false;
            _file.Write(Own);
            return true;
        }
    }

    private List<RegularTask> Own => _own ??= [.. _file.Read()];
}
