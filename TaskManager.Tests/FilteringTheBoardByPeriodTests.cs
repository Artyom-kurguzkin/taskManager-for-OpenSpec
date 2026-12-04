using TaskManager.Components.Pages;

namespace TaskManager.Tests;

/// <summary>
/// #wi186 1.4 (owner, 4 Dec): the side menu's period filter tested the due date only, so an item with no due date, or started this week and due later,
/// vanished under "this week". An item shows when its timeframe (started..due; a missing side is open) intersects the period.
/// </summary>
public sealed class FilteringTheBoardByPeriodTests
{
    private static readonly DateOnly Today = new(2026, 12, 4);   // a Friday: this week ends Sunday 6 Dec, the month on 31 Dec
    private static readonly string[] Periods = ["overdue", "today", "week", "month"];

    private static string[] Matching(DateOnly? started, DateOnly? due) => [.. Periods.Where(p => BoardModel.InPeriod(started, due, p, Today))];

    [Fact(DisplayName = "An item with no dates shows under this week")]
    public void NoDatesMatchesWeek()
    {
        Assert.True(BoardModel.InPeriod(null, null, "week", Today));
        Assert.True(BoardModel.InPeriod(null, null, "month", Today));
        Assert.True(BoardModel.InPeriod(null, null, "all", Today));
        Assert.False(BoardModel.InPeriod(null, null, "overdue", Today));   // overdue keeps its meaning: a due date before today
    }

    [Fact(DisplayName = "An item started this week and due next month shows under this week and this month")]
    public void StartedThisWeekDueNextMonthMatchesWeekAndMonth()
    {
        string[] shown = Matching(new DateOnly(2026, 12, 2), new DateOnly(2027, 1, 15));
        Assert.Equal(["today", "week", "month"], shown);   // it runs through today, too
        Assert.False(BoardModel.InPeriod(new DateOnly(2026, 12, 5), new DateOnly(2027, 1, 15), "today", Today));
    }

    [Fact(DisplayName = "An item due yesterday shows under overdue and under no other dated period")]
    public void DueYesterdayMatchesOverdueOnly()
    {
        Assert.Equal(["overdue"], Matching(null, Today.AddDays(-1)));
        Assert.Equal(["overdue"], Matching(Today.AddDays(-5), Today.AddDays(-1)));
        Assert.False(BoardModel.InPeriod(null, Today.AddDays(-1), "none", Today));
    }

    [Fact(DisplayName = "An item with no due date shows under no due date, and one with a due date does not")]
    public void NullDueMatchesNone()
    {
        Assert.True(BoardModel.InPeriod(null, null, "none", Today));
        Assert.True(BoardModel.InPeriod(new DateOnly(2026, 12, 1), null, "none", Today));
        Assert.False(BoardModel.InPeriod(null, Today, "none", Today));
    }

    [Fact(DisplayName = "An item started next week does not show under this week")]
    public void StartedNextWeekDoesNotMatchWeek()
    {
        DateOnly nextMonday = new(2026, 12, 7);
        Assert.False(BoardModel.InPeriod(nextMonday, null, "week", Today));
        Assert.False(BoardModel.InPeriod(nextMonday, nextMonday.AddDays(3), "week", Today));
        Assert.True(BoardModel.InPeriod(nextMonday, null, "month", Today));
    }
}
