using System.Globalization;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi253 (owner, 4 Dec): Ctrl+click adds one item to the selection; Shift+click selects everything between the anchor (the last item clicked or Ctrl+clicked)
/// and the clicked one. One rule over the order a view shows: the board's row (its cards column by column, left to right), the list's rows, the calendar's days.
/// </summary>
public sealed class SelectingARangeWithShiftTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-selbar-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static WorkItem Item(int id, DateOnly? started = null, DateOnly? due = null) =>
        new(id, $"f{id}", $"p{id}", $"Item {id}", "Backlog", "low", [], [], [], new Dictionary<string, string>(), false, DateTime.MinValue, DateTime.MinValue, null, Started: started, Due: due);

    private static BoardColumn Column(string key, params int[] ids) => new(key, key, [.. ids.Select(i => Item(i))], []);

    [Fact(DisplayName = "Board: Shift+click in the anchor's column selects the cards between them, either way")]
    public void BoardSameColumn()
    {
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 2, 3, 4), Column("B", 5, 6)])];
        Assert.Equal([2, 3, 4], BoardModel.Range(BoardModel.CardOrders(board), 2, 4));
        Assert.Equal([2, 3, 4], BoardModel.Range(BoardModel.CardOrders(board), 4, 2));
        Assert.Equal([3], BoardModel.Range(BoardModel.CardOrders(board), 3, 3));
    }

    [Fact(DisplayName = "Board grouped by rows: Shift+click across columns selects column-wise within the row, and nothing from another row")]
    public void BoardAcrossColumnsWithRows()
    {
        BoardColumn[] all = [Column("A", 1, 2, 6), Column("B", 3, 4, 7), Column("C", 5, 8)];
        SwimRow r1 = new("r1", "r1", [Column("A", 1, 2), Column("B", 3, 4), Column("C", 5)]);
        SwimRow r2 = new("r2", "r2", [Column("A", 6), Column("B", 7), Column("C", 8)]);
        IReadOnlyList<BoardSection> board = [new(null, all, [r1, r2])];
        Assert.Equal([2, 3, 4, 5], BoardModel.Range(BoardModel.CardOrders(board), 2, 5));
        Assert.Equal([4, 5], BoardModel.Range(BoardModel.CardOrders(board), 5, 4));
        Assert.Equal([6, 7, 8], BoardModel.Range(BoardModel.CardOrders(board), 8, 6));
        Assert.Null(BoardModel.Range(BoardModel.CardOrders(board), 2, 7));   // another row: no range (the click adds the one card)
    }

    [Fact(DisplayName = "Board without rows: Shift+click across columns runs from the anchor to its column's end, the columns between, to the clicked card")]
    public void BoardAcrossColumnsWithoutRows()
    {
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 2, 3), Column("B", 4, 5), Column("C", 6, 7)])];
        Assert.Equal([2, 3, 4, 5, 6], BoardModel.Range(BoardModel.CardOrders(board), 2, 6));
        Assert.Equal([2, 3, 4, 5, 6], BoardModel.Range(BoardModel.CardOrders(board), 6, 2));
    }

    [Fact(DisplayName = "List: Shift+click selects the rows between in display order")]
    public void List()
    {
        IReadOnlyList<int> rows = [13, 10, 12, 11, 14];   // as the grid shows them (sorted by a header, say)
        Assert.Equal([10, 12, 11], BoardModel.Range([rows], 10, 11));
        Assert.Equal([10, 12, 11], BoardModel.Range([rows], 11, 10));
        Assert.Null(BoardModel.Range([rows], 99, 11));   // the anchor is not shown
    }

    [Fact(DisplayName = "Calendar: Shift+click selects the items between in date order")]
    public void Calendar()
    {
        DateOnly d = new(2026, 12, 1);
        WorkItem[] items = [Item(1, d.AddDays(5)), Item(2, d), Item(3, null, d.AddDays(2)), Item(4, d.AddDays(9)), Item(5), Item(6, d.AddDays(2), d.AddDays(4))];
        IReadOnlyList<int> days = RoadmapModel.DateOrder(items);
        Assert.Equal([2, 3, 6, 1, 4], days);   // by start (or due), then end; an undated item is not on the calendar
        Assert.Equal([3, 6, 1], BoardModel.Range([days], 1, 3));
    }

    /// <summary>#wi253b (found by 1.6): the hint overlay's Shift-pick (app.js, node over Js/keys-harness.js) is a Ctrl+click on a board card or list row (adds one; Shift+click is a range now), but stays a Shift+click on anything else.</summary>
    [Fact(DisplayName = "Hint Shift-pick: Ctrl+click on a board card and a list row, Shift+click on a worklog entry")]
    public void HintShiftPick()
    {
        static string[] Clicks(string scenario) => [.. System.Text.Json.JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness(scenario)).RootElement.GetProperty("clicks").EnumerateArray().Select(c => c.GetString()!)];
        Assert.Equal(["click+ctrl"], Clicks("hint-card"));
        Assert.Equal(["click+ctrl"], Clicks("hint-row"));
        Assert.Equal(["click+shift"], Clicks("hint-entry"));   // its menu opens on Shift-click
    }

    /// <summary>#wi253 n997 (owner, 4 Dec): the bar at the bottom ("1 selected · select one more to merge · Hide · Clear") is noise for one item; it shows for two or more.</summary>
    [Fact(DisplayName = "Selection bar: shown only while two or more items are selected")]
    public async Task SelectionBarNeedsTwoItems()
    {
        int a = repo.CreateItem("First"), b = repo.CreateItem("Second");
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement($".card[data-id='{a}']", Wait);
        AngleSharp.Dom.IElement Card(int id) => page.Find($".card[data-id='{id}']");

        Assert.Empty(page.FindAll(".actionbar"));
        Card(a).Click();
        Assert.Contains("selected", Card(a).ClassList);
        Assert.Empty(page.FindAll(".actionbar"));   // one selected: no bar
        Card(b).Click(new MouseEventArgs { CtrlKey = true });
        Assert.Contains("2 selected", page.Find(".actionbar .n").TextContent);   // two: the bar, with Merge
        Assert.Contains("Merge into one work item", page.Find(".actionbar").TextContent);
        Card(b).Click(new MouseEventArgs { CtrlKey = true });
        Assert.Empty(page.FindAll(".actionbar"));   // back to one: the bar goes
    }

    // ── #wi259 (owner, 4 Dec): the calendar's bars change dates by dragging (n1005); the timeline scrolls without end at a chosen resolution, the items column folds (n1006) ──

    private static readonly DateOnly D = new(2026, 12, 3);

    /// <summary>A board page in the calendar view over the demo repository, its saved options changed first.</summary>
    private async Task<IRenderedComponent<BoardPage>> CalendarPage(BunitContext ctx, Func<BoardOptions, BoardOptions> options, params int[] bars)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        if (!ctx.Services.Any(s => s.ServiceType == typeof(SettingsStore))) ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.SaveBoard(repo.Path, options(settings.Board(repo.Path) with { View = "calendar" }));
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement(".rm-grid", Wait);
        foreach (int id in bars) page.WaitForElement($".rm-bar[data-id='{id}']", Wait);
        await Task.CompletedTask;
        return page;
    }

    private int DatedItem(string title, DateOnly? start, DateOnly? due)
    {
        int id = repo.CreateItem(title);
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetDates(id, start, due).Success);
        return id;
    }

    private (DateOnly? Started, DateOnly? Due) DatesOf(int id)
    {
        using (OpenSpecStoreApi.InRepo(repo.Path)) { WorkItem it = WorkItemsApi.Get(id)!; return (it.Started, it.Due); }
    }

    private static JsonElement Harness(string scenario) => JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness(scenario)).RootElement.Clone();

    private static DateOnly StartOf(IRenderedComponent<BoardPage> page) => DateOnly.ParseExact(page.Find(".rm-grid").GetAttribute("data-start")!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static double PdOf(IRenderedComponent<BoardPage> page) => double.Parse(page.Find(".rm-grid").GetAttribute("data-pd")!, CultureInfo.InvariantCulture);
    private static int DaysOf(IRenderedComponent<BoardPage> page) => int.Parse(page.Find(".rm-grid").GetAttribute("data-days")!, CultureInfo.InvariantCulture);

    [Fact(DisplayName = "Dragging a bar's edge moves its start or due date")]
    public async Task DraggingAnEdge()
    {
        WorkItem it = Item(1, D, D.AddDays(6));   // 3 to 9 Dec
        Assert.Equal((D, D.AddDays(8)), RoadmapModel.Dragged(it, "end", 2));
        Assert.Equal((D.AddDays(-1), D.AddDays(6)), RoadmapModel.Dragged(it, "start", -1));
        Assert.Equal((D.AddDays(6), D.AddDays(6)), RoadmapModel.Dragged(it, "start", 20));   // never past the other end: a one-day bar
        Assert.Null(RoadmapModel.Dragged(it, "end", 0));
        Assert.Equal((D, D.AddDays(1)), RoadmapModel.Dragged(Item(2, null, D), "end", 1));   // due only: its day becomes the start

        // the script (app.js over Js/keys-harness.js, 26px a day): the right grip pressed and moved 52px; the bar grows two days as it moves, the release hands them over
        JsonElement js = Harness("rm-drag-end");
        Assert.Equal("7", js.GetProperty("during").GetProperty("d").GetString());
        Assert.Equal("""[["BarDragged",7,"R","end",2]]""", js.GetProperty("calls").GetRawText());
        Assert.Equal(0, js.GetProperty("clicks").GetArrayLength());   // the release is no click on the bar

        // the page: the bar has its two grips; the release writes both dates in one write, as the Details' date editor does
        int id = DatedItem("Dated", D, D.AddDays(6));
        await using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = await CalendarPage(ctx, o => o with { CalendarAt = D.AddDays(-3) }, id);
        Assert.Equal(["start", "end"], page.FindAll($".rm-bar[data-id='{id}'] .rm-grip").Select(g => g.GetAttribute("data-edge")));
        string root = page.Find($".rm-bar[data-id='{id}']").GetAttribute("data-root")!;
        int before = repo.Events(id).Count;
        IRenderedComponent<Roadmap> rm = page.FindComponent<Roadmap>();
        await rm.InvokeAsync(() => rm.Instance.BarDragged(id, root, "end", 2));
        page.WaitForAssertion(() => Assert.Equal((D, D.AddDays(8)), DatesOf(id)), Wait);
        Assert.Equal(before + 1, repo.Events(id).Count);   // one write, one event
        Assert.Equal("dates", repo.Events(id)[^1].Kind);
        page.WaitForAssertion(() => Assert.Equal("9", page.Find($".rm-bar[data-id='{id}']").GetAttribute("data-d")), Wait);   // drawn at once: nine days
    }

    [Fact(DisplayName = "Dragging a bar's middle moves both dates")]
    public void DraggingTheMiddle()
    {
        Assert.Equal((D.AddDays(4), D.AddDays(10)), RoadmapModel.Dragged(Item(1, D, D.AddDays(6)), "move", 4));
        Assert.Equal(((DateOnly?)null, D.AddDays(-1)), RoadmapModel.Dragged(Item(2, null, D), "move", -1));   // a date not set stays unset

        JsonElement js = Harness("rm-drag-move");   // pressed on the title, moved 104px
        Assert.Equal("14", js.GetProperty("during").GetProperty("x").GetString());
        Assert.Equal("5", js.GetProperty("during").GetProperty("d").GetString());
        Assert.Equal("""[["BarDragged",7,"R","move",4]]""", js.GetProperty("calls").GetRawText());
        Assert.Equal(0, js.GetProperty("clicks").GetArrayLength());
    }

    [Fact(DisplayName = "Esc cancels a drag")]
    public void EscCancels()
    {
        JsonElement js = Harness("rm-drag-esc");   // the left grip moved two days left, then Esc, then the release
        Assert.Equal("8", js.GetProperty("during").GetProperty("x").GetString());
        Assert.Equal("[]", js.GetProperty("calls").GetRawText());   // nothing written
        Assert.Equal("10", js.GetProperty("after").GetProperty("x").GetString());   // back where it was
        Assert.Equal("5", js.GetProperty("after").GetProperty("d").GetString());
        Assert.Equal(0, js.GetProperty("clicks").GetArrayLength());
    }

    [Fact(DisplayName = "A click on a bar still selects it")]
    public async Task ClickStillSelects()
    {
        JsonElement js = Harness("rm-click");   // a plain, a Ctrl and a Shift click, none of them moving
        Assert.Equal("[]", js.GetProperty("calls").GetRawText());
        Assert.Equal(["click", "click+ctrl", "click+shift"], js.GetProperty("clicks").EnumerateArray().Select(c => c.GetString()));

        int a = DatedItem("A", D, D.AddDays(1)), b = DatedItem("B", D.AddDays(3), D.AddDays(4)), c = DatedItem("C", D.AddDays(5), D.AddDays(6));
        int events = repo.Events(a).Count;
        await using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = await CalendarPage(ctx, o => o with { CalendarAt = D.AddDays(-3) }, a, b, c);
        AngleSharp.Dom.IElement Bar(int id) => page.Find($".rm-bar[data-id='{id}']");
        Bar(a).Click();
        Assert.Contains("selected", Bar(a).ClassList);
        Bar(c).Click(new MouseEventArgs { ShiftKey = true });   // #wi253's range in date order
        Assert.All([a, b, c], id => Assert.Contains("selected", Bar(id).ClassList));
        Assert.Equal(events, repo.Events(a).Count);   // nothing written
    }

    [Fact(DisplayName = "Bars in the board's groups")]
    public void BarsInGroups()
    {
        DateOnly nov3 = new(2026, 11, 3);
        RoadmapWindow w = RoadmapModel.Window(nov3, "day");
        RoadmapBar bar = RoadmapModel.Bar(Item(123, nov3, nov3.AddDays(6)), w)!;
        Assert.Equal((w.DayOf(nov3), 7), (bar.X, bar.Days));
        Assert.Equal(1, RoadmapModel.Bar(Item(107, null, new(2026, 11, 12)), w)!.Days);
        // each resolution's window starts on a column: a Monday, an even Monday, the 1st, the 1st of January
        Assert.Equal(DayOfWeek.Monday, RoadmapModel.Window(nov3, "week").Start.DayOfWeek);
        Assert.Equal(0, RoadmapModel.Window(nov3, "fortnight").Start.DayNumber % 14);
        Assert.Equal(1, RoadmapModel.Window(nov3, "month").Start.Day);
        Assert.Equal((1, 1), (RoadmapModel.Window(nov3, "year").Start.Month, RoadmapModel.Window(nov3, "year").Start.Day));
        Assert.True(RoadmapModel.Window(nov3, "year").End > nov3.AddYears(5));
    }

    [Fact(DisplayName = "Scrolling past the edge")]
    public async Task ScrollingPastTheEdge()
    {
        // the script: a sideways scroll near the right edge asks for more columns, and once it settles says which days are in view
        JsonElement js = Harness("rm-scroll");
        Assert.Equal("""[["Extend",1],["Seen",165,192]]""", js.GetProperty("calls").GetRawText());

        await using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = await CalendarPage(ctx, o => o with { CalendarAt = D });
        Assert.Empty(page.FindAll(".rm-prev, .rm-next"));   // no arrows
        IRenderedComponent<Roadmap> rm = page.FindComponent<Roadmap>();
        DateOnly start = StartOf(page);
        int days = DaysOf(page);
        double pd = PdOf(page);
        await rm.InvokeAsync(() => rm.Instance.Extend(1));
        Assert.Equal(start, StartOf(page));
        Assert.True(DaysOf(page) > days, "no columns were added on the right");
        days = DaysOf(page);
        await rm.InvokeAsync(() => rm.Instance.Extend(-1));
        int added = start.DayNumber - StartOf(page).DayNumber;
        Assert.True(added > 0, "no columns were added on the left");
        Assert.Equal(days + added, DaysOf(page));
        page.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.rmShift" && Convert.ToDouble(i.Arguments[1], CultureInfo.InvariantCulture) == added * pd), Wait);   // the view stays on the same days

        DateOnly first = StartOf(page);
        await rm.InvokeAsync(() => rm.Instance.Seen(first.AddMonths(4).DayNumber - first.DayNumber, first.AddMonths(6).DayNumber - first.DayNumber));
        Assert.Equal(Ui.Month(first.AddMonths(4)) + " – " + Ui.Month(first.AddMonths(6)), page.Find(".rm-range").TextContent);   // the header names the days in view
    }

    [Fact(DisplayName = "Resolution and fold kept")]
    public async Task ResolutionAndFoldKept()
    {
        await using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = await CalendarPage(ctx, o => o with { CalendarAt = D });
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        Assert.Equal(["day", "week", "fortnight", "month", "year"], page.FindAll(".rm-zoom button").Select(b => b.GetAttribute("data-zoom")));
        page.Find(".rm-zoom button[data-zoom='week']").Click();
        Assert.Equal("true", page.Find(".rm-zoom button[data-zoom='week']").GetAttribute("aria-pressed"));
        Assert.Equal(DayOfWeek.Monday, StartOf(page).DayOfWeek);
        Assert.Equal("week", settings.Board(repo.Path).CalendarScale);
        page.Find(".rm-fold").Click();
        Assert.Contains("items-shut", page.Find(".rm-grid").ClassList);
        Assert.True(settings.Board(repo.Path).CalendarItemsShut);
        IRenderedComponent<Roadmap> rm = page.FindComponent<Roadmap>();
        DateOnly start = StartOf(page);
        await rm.InvokeAsync(() => rm.Instance.Seen(30, 60));
        Assert.Equal(start.AddDays(30), settings.Board(repo.Path).CalendarAt);   // where the view starts, kept

        // opened again: weeks, folded, scrolled to the same day
        IRenderedComponent<BoardPage> again = ctx.Render<BoardPage>();
        again.WaitForElement(".rm-grid", Wait);
        Assert.Equal("true", again.Find(".rm-zoom button[data-zoom='week']").GetAttribute("aria-pressed"));
        Assert.Contains("items-shut", again.Find(".rm-grid").ClassList);
        double px = (start.AddDays(30).DayNumber - StartOf(again).DayNumber) * PdOf(again);
        again.WaitForAssertion(() => Assert.Equal(px, Convert.ToDouble(ctx.JSInterop.Invocations.Last(i => i.Identifier == "rtm.rmWatch").Arguments[2], CultureInfo.InvariantCulture)), Wait);
    }

    [Fact(DisplayName = "Next month and back")]
    public async Task TodayAfterScrolling()
    {
        await using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = await CalendarPage(ctx, o => o with { CalendarAt = Ui.Today().AddYears(2) });   // far from today: today is not drawn
        Assert.Empty(page.FindAll(".rm-today"));
        page.Find(".rm-today-btn").Click();
        page.WaitForElement(".rm-today", Wait);   // the line on today is drawn ...
        DateOnly lead = RoadmapModel.Lead(Ui.Today(), "day");
        double px = (lead.DayNumber - StartOf(page).DayNumber) * PdOf(page);
        page.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.rmScrollTo" && Convert.ToDouble(i.Arguments[1], CultureInfo.InvariantCulture) == px), Wait);   // ... and scrolled into view
    }
}
