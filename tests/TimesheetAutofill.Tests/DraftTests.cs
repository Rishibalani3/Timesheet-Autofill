using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

public class DraftTests
{
    private static readonly DateOnly Mon = new(2026, 11, 2);

    /// <summary>One day, 8 hours missing: 6 for #1 and 2 for #2.</summary>
    private static Draft New()
    {
        Suggestion Suggest(int id, decimal hours) =>
            new(new WorkedTask(id, $"T{id}", 0, Evidence.Commit), new BcTask(id, "P", "Project", $"{id}", $"T{id}"), hours);

        return Draft.From(new Report(Mon, Mon,
            [new DayReport(Mon, DayState.Short, 8, 0, true, [], [Suggest(1, 6), Suggest(2, 2)], [])], []));
    }

    private static (Draft Draft, IReadOnlyList<string> Problems) Type(Draft draft, params (int Id, string Text)[] typed) =>
        draft.WithHours(typed.ToDictionary(t => (Mon, t.Id), t => t.Text));

    private static decimal[] Hours(Draft draft) => draft.Days[0].Lines.Select(l => l.Hours).ToArray();

    [Fact]
    public void A_new_draft_is_what_was_suggested()
    {
        var draft = New();
        Assert.False(draft.IsChanged);
        Assert.Equal((8m, 0m), (draft.Days[0].Drafted, draft.Days[0].Remaining));
    }

    [Fact]
    public void A_changed_value_is_kept_and_the_others_do_not_move()
    {
        var (draft, problems) = Type(New(), (1, "3.5"));
        Assert.Empty(problems);
        Assert.True(draft.IsChanged);
        Assert.Equal([3.5m, 2m], Hours(draft));
        Assert.Equal(2.5m, draft.Days[0].Remaining);
    }

    [Fact]
    public void Going_over_a_full_day_is_allowed_and_visible() =>
        Assert.Equal(-1, Type(New(), (1, "7")).Draft.Days[0].Remaining);

    [Fact]
    public void Removing_a_task_leaves_its_hours_missing()
    {
        var draft = New().Without(Mon, 1);
        Assert.Equal([2m], Hours(draft));
        Assert.Equal(6, draft.Days[0].Remaining);
        Assert.True(draft.IsChanged);
    }

    [Fact]
    public void Undo_puts_the_day_back()
    {
        var draft = Type(New(), (2, "1")).Draft.Without(Mon, 1).Reset(Mon);
        Assert.False(draft.IsChanged);
        Assert.Equal([6m, 2m], Hours(draft));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("24.5")]
    [InlineData("1.234")]
    [InlineData("1,5")]
    [InlineData("two")]
    public void A_bad_value_is_reported_and_the_other_changes_are_kept(string text)
    {
        var (draft, problems) = Type(New(), (1, text), (2, "1"));
        Assert.Contains("#1", Assert.Single(problems));
        Assert.Equal([6m, 1m], Hours(draft));
    }

    [Fact]
    public void Hours_for_a_task_that_is_not_in_the_draft_are_ignored() =>
        Assert.False(Type(New(), (99, "5")).Draft.IsChanged);
}
