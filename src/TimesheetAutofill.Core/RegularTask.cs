using System.Security.Cryptography;
using System.Text;

namespace TimesheetAutofill.Core;

/// <summary>Work that is on the timesheet most weeks but not in DevOps, such as a break or a daily call.</summary>
public sealed record RegularTask(string Name, string ProjectNo, string TaskNo)
{
    /// <summary>The usual timesheet portal does not accept a shorter description.</summary>
    public const int MinLetters = 5;

    private const int MaxName = 100;

    /// <summary>
    /// Made from its content, so it stays the same after a restart. Below 0, so it can never be the
    /// number of a DevOps task.
    /// </summary>
    public int Id
    {
        get
        {
            var text = string.Join('\n', Name, ProjectNo, TaskNo).ToUpperInvariant();
            return -1 - (BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(text))) & 0x3fffffff);
        }
    }

    /// <summary>What is wrong with a name. Null when it can be used.</summary>
    public static string? Problem(string name) =>
        name.Count(char.IsLetterOrDigit) < MinLetters ? $"The name of a regular task needs at least {MinLetters} letters or numbers."
        : name.Length > MaxName ? $"The name of a regular task can have at most {MaxName} characters." : null;
}
