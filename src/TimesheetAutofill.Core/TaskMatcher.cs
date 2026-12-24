namespace TimesheetAutofill.Core;

/// <summary>
/// Finds the Business Central task for a DevOps task by the DevOps ID that the sync stored on it.
/// A DevOps task that leads to more than one is never guessed.
/// </summary>
public sealed class TaskMatcher(IEnumerable<BcTask> tasks)
{
    private readonly ILookup<int, BcTask> _byId = tasks.ToLookup(t => t.DevOpsId);

    public (BcTask? Match, string? Problem) Find(WorkedTask task) => _byId[task.Id].Take(2).ToList() switch
    {
        [] => (null, "It is not in Business Central. It may not have been synced."),
        [{ Open: true } only] => (only, null),
        [_] => (null, "Its project is closed or blocked in Business Central."),
        _ => (null, "It leads to more than one Business Central task.")
    };
}
