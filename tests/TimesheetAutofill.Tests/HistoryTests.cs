using TimesheetAutofill.Core;
using TimesheetAutofill.Web;

namespace TimesheetAutofill.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private string File => Path.Combine(_folder, "list", "filled.json");
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    private static Offer Task(decimal completed, decimal logged = 0) =>
        new(new(7, "Search", 0, Evidence.None) { CompletedHours = completed }, null, logged, new Dictionary<DateOnly, Evidence>());

    [Fact]
    public void A_done_task_stays_hidden_after_a_restart_until_its_completed_hours_grow()
    {
        Assert.True(new TaskHistory(File).Mark(7, Task(5), true));

        var history = new TaskHistory(File);
        Assert.True(history.Hides(Task(5)));
        Assert.True(history.Hides(Task(4)));
        Assert.False(history.Hides(Task(8)));
        Assert.Equal(3, history.Extra(Task(8)));

        history.Mark(7, null, false);
        Assert.False(new TaskHistory(File).Hides(Task(5)));
    }

    [Fact]
    public void Filled_hours_are_remembered_by_day_and_do_not_mark_the_task()
    {
        DateOnly mon = new(2026, 11, 2), tue = mon.AddDays(1);
        new TaskHistory(File).Filled(Task(5).Task, [new(7, mon, 3)]);
        var history = new TaskHistory(File);
        Assert.False(history.Hides(Task(5))); // Only the person marks a task as done.

        history.Filled(Task(8).Task, [new(7, tue, 2)]);
        var task = Assert.Single(new TaskHistory(File).All);
        Assert.Equal((false, 8m, 3m, 2m), (task.Done, task.Completed, task.Hours[mon], task.Hours[tue]));
    }

    [Fact]
    public void A_done_task_comes_back_with_only_its_extra_hours_each_time()
    {
        // 9h completed and 4h logged, so the person chose to leave out 5h.
        new TaskHistory(File).Mark(7, Task(9, 4), true);
        var history = new TaskHistory(File);
        Assert.Equal(2, history.Extra(Task(11, 4)));
        Assert.Equal(5, history.Skipped(7));

        history.Filled(Task(11).Task, [new(7, new(2026, 11, 3), 1)]);
        Assert.Equal(1, history.Extra(Task(11, 5)));
        Assert.True(history.Hides(Task(11, 6)));
        Assert.Equal(3, new TaskHistory(File).Extra(Task(14, 6)));

        history.Mark(7, Task(14, 6), false);
        Assert.Equal((0m, 0m), (history.Skipped(7), history.Extra(Task(14, 6))));
    }

    [Fact]
    public void A_task_done_on_its_estimate_comes_back_only_for_completed_hours_not_logged()
    {
        var history = new TaskHistory(null);
        history.Mark(7, Task(0, 4), true);
        Assert.True(history.Hides(Task(0, 4)));
        Assert.True(history.Hides(Task(3, 4)));
        Assert.Equal(2, history.Extra(Task(6, 4)));
    }

    [Fact]
    public void An_unknown_task_is_not_marked_and_made_up_data_leaves_no_file()
    {
        var history = new TaskHistory(null);
        Assert.False(history.Mark(7, null, true));
        Assert.True(history.Mark(7, Task(1), true));
        Assert.True(history.Hides(Task(1)));
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public void An_unreadable_file_is_kept_aside_and_reported()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, "[{broken");
        var history = new TaskHistory(File);
        Assert.Empty(history.All);
        Assert.NotNull(history.Problem);
        history.Mark(7, Task(1), true);
        Assert.Equal("[{broken", System.IO.File.ReadAllText(File + ".unreadable"));
        Assert.Single(new TaskHistory(File).All);
    }

    [Fact]
    public void Each_environment_has_its_own_list()
    {
        string? For(string environment) => TaskHistory.PathFor(AppTests.LoadWith("BC_ENVIRONMENT", environment));
        Assert.NotEqual(For("Test"), For("Live"));
        Assert.Equal(For("Test"), For("test"));
        Assert.DoesNotContain("Test", Path.GetFileName(For("Test")));
    }
}
