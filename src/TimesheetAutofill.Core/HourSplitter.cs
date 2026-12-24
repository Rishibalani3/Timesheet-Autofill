namespace TimesheetAutofill.Core;

/// <summary>
/// Shares a day's missing hours between that day's tasks. The results are estimates:
/// DevOps records what was worked on, not for how long.
/// </summary>
public static class HourSplitter
{
    public const decimal Step = 0.25m;

    /// <summary>
    /// Splits <paramref name="hours"/> in proportion to <paramref name="estimates"/>, in the same
    /// order. The result always adds up to exactly <paramref name="hours"/>.
    ///
    /// A task with no estimate counts as the average of those that have one. With no estimates at
    /// all the split is even. A very small share can round to zero.
    /// </summary>
    public static decimal[] Split(decimal hours, IReadOnlyList<decimal> estimates)
    {
        var shares = new decimal[estimates.Count];
        if (hours <= 0 || estimates.Count == 0) return shares;

        var known = estimates.Where(e => e > 0).ToList();
        var typical = known.Count > 0 ? known.Average() : 1m;
        var weights = estimates.Select(e => e > 0 ? e : typical).ToList();
        var totalWeight = weights.Sum();

        var exact = weights.Select(w => hours * w / totalWeight).ToList();
        for (var i = 0; i < shares.Length; i++)
            shares[i] = Math.Floor(exact[i] / Step) * Step;

        // Rounding down leaves some over. Whole quarters go to the tasks that lost most.
        var left = hours - shares.Sum();
        foreach (var i in Enumerable.Range(0, shares.Length).OrderByDescending(i => exact[i] - shares[i]))
        {
            if (left < Step) break;
            shares[i] += Step;
            left -= Step;
        }

        // Anything under a quarter (a 7.6 hour day) goes on the largest share.
        if (left > 0) shares[Array.IndexOf(shares, shares.Max())] += left;

        return shares;
    }
}
