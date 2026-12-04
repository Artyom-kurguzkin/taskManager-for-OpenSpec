using OpenSpecStore;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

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

    // #wi215 1.28 (n1015, owner 4 Dec): a completed item's due date is the day it was completed, so the calendar shows when it ended; its start day stays.

    /// <summary>An archive the way the CLI leaves it (the folder under archive/&lt;today&gt;-&lt;folder&gt;), without Node.js.</summary>
    private static void FakeArchiver(DemoRepo repo) => WorkItemsApi.ConfigureArchiverWithFlags((folder, _) =>
    {
        string changes = Path.Combine(repo.Path, "openspec", "changes");
        Directory.CreateDirectory(Path.Combine(changes, "archive"));
        Directory.Move(Path.Combine(changes, folder), Path.Combine(changes, "archive", $"{DateTime.Today:yyyy-MM-dd}-{folder}"));
        return (true, "", true);
    });

    [Fact(DisplayName = "An item moved to Completed takes the completion day as its due date; its start day stays")]
    public void CompletingSetsTheDueDate()
    {
        using DemoRepo repo = new();
        int id = repo.CreateItem("Ship it");
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        FakeArchiver(repo);
        DateOnly started = new(2026, 11, 20), today = DateOnly.FromDateTime(DateTime.Today);
        Assert.True(WorkItemsApi.SetDates(id, started, today.AddDays(30)).Success);
        Assert.True(WorkItemsApi.SetStatus(id, "Completed").Success);

        OpenSpecStoreApi.Refresh();
        WorkItem done = WorkItemsApi.GetArchived().Single(i => i.Id == id);
        Assert.Equal(today, done.Due);
        Assert.Equal(started, done.Started);
        // the move is one status event that carries the due date: a sync replaying it on another computer sets the same date
        string line = File.ReadAllLines(Path.Combine(done.Path, "events.log")).Last(l => l.Contains("-> Completed"));
        Assert.Contains($"\"due\":\"{today:yyyy-MM-dd}\"", line);
    }

    [Fact(DisplayName = "A move to any other status leaves the due date as it was")]
    public void OtherMovesKeepTheDueDate()
    {
        using DemoRepo repo = new();
        int id = repo.CreateItem("Keep going");
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        DateOnly due = DateOnly.FromDateTime(DateTime.Today).AddDays(10);
        Assert.True(WorkItemsApi.SetDates(id, null, due).Success);
        Assert.True(WorkItemsApi.SetStatus(id, "In Progress").Success);
        Assert.True(WorkItemsApi.SetStatus(id, "In Review").Success);
        OpenSpecStoreApi.Refresh();
        Assert.Equal(due, WorkItemsApi.Get(id)!.Due);
    }
}
