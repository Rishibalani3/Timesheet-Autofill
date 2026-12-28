namespace TimesheetAutofill.Core;

/// <summary>What stands above the tasks that are not in Business Central.</summary>
/// <param name="ByTask">Their DevOps parents, nearest first.</param>
/// <param name="Projects">The projects those parents are linked to.</param>
public sealed record ParentLinks(
    IReadOnlyDictionary<int, IReadOnlyList<int>> ByTask, IReadOnlyList<LinkedProject> Projects);

/// <summary>
/// Finds the Business Central task for a DevOps task by the DevOps ID that the sync stored on it.
/// Names are not compared here. A DevOps task that leads to more than one is never guessed.
/// </summary>
/// <param name="parents">Null when they could not be read.</param>
public sealed class TaskMatcher(IEnumerable<BcTask> tasks, ParentLinks? parents = null)
{
    private readonly ILookup<int, BcTask> _byId = tasks.ToLookup(t => t.DevOpsId);

    public (BcTask? Match, LinkedProject? Project, string? Problem) Find(WorkedTask task) => _byId[task.Id].Take(2).ToList() switch
    {
        [] => WhyMissing(task.Id),
        [{ Open: true } only] => (only, null, null),
        [_] => (null, null, "Its project is closed or blocked in Business Central."),
        _ => (null, null, "It leads to more than one Business Central task.")
    };

    /// <summary>Time needs a task as well as a project, so a known project only narrows the choice.</summary>
    private (BcTask?, LinkedProject?, string) WhyMissing(int id)
    {
        if (parents is null) return (null, null, "Not in Business Central.");
        if (parents.ByTask.GetValueOrDefault(id) is not { Count: > 0 } above)
            return (null, null, "Not in Business Central. It has no parent in DevOps.");

        var nearest = above
            .Select(parent => parents.Projects.Where(p => p.DevOpsId == parent)
                .DistinctBy(p => p.ProjectNo, StringComparer.OrdinalIgnoreCase).ToList())
            .FirstOrDefault(found => found.Count > 0);

        return nearest switch
        {
            null => (null, null, "Not in Business Central. No project was found for its DevOps parents."),
            [var only] => (null, only, $"Not in Business Central yet. It belongs to {only.ProjectName}."),
            _ => (null, null, "Not in Business Central. Its DevOps parent leads to more than one project.")
        };
    }
}
