using TimesheetAutofill.Core;

namespace TimesheetAutofill.Tests;

public class HourSplitterTests
{
    [Fact]
    public void Shares_follow_the_estimates() => Assert.Equal([6m, 2m], HourSplitter.Split(8, [12, 4]));

    [Fact]
    public void A_task_with_no_estimate_counts_as_the_average() =>
        Assert.Equal([6m, 2m, 4m], HourSplitter.Split(12, [9, 3, 0]));

    [Fact]
    public void No_estimates_means_an_even_split() => Assert.Equal([4m, 4m], HourSplitter.Split(8, [0, 0]));

    [Theory]
    [InlineData(8, new[] { 1, 1, 1 })]
    [InlineData(7.6, new[] { 5, 3, 0 })]
    [InlineData(0.1, new[] { 1, 2 })]
    [InlineData(5, new[] { 100, 1, 1, 1 })]
    public void The_total_is_always_exact(double hours, int[] estimates)
    {
        var shares = HourSplitter.Split((decimal)hours, estimates.Select(e => (decimal)e).ToList());
        Assert.Equal((decimal)hours, shares.Sum());
        Assert.All(shares, s => Assert.True(s >= 0));
    }

    [Fact]
    public void Nothing_to_share_gives_nothing()
    {
        Assert.Empty(HourSplitter.Split(8, []));
        Assert.Equal([0m], HourSplitter.Split(0, [5]));
    }
}
