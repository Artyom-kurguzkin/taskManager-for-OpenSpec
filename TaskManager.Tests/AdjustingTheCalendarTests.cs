using System.Globalization;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi256 (owner, 8 Dec): 1.1 the calendar's items column is dragged wider (to read a whole title) and its width is kept with the view options (#n1085);
/// 2.1 a selected item moves up and down in the calendar with the arrow keys, by the code the list uses (#n1086).
/// </summary>
public sealed class AdjustingTheCalendarTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-calwidth-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    /// <summary>A board page in the calendar view over the demo repository, its saved options changed first.</summary>
    private IRenderedComponent<BoardPage> CalendarPage(BunitContext ctx, Func<BoardOptions, BoardOptions> options, params int[] rows)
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
        foreach (int id in rows) page.WaitForElement($".rm-row[data-id='{id}']", Wait);
        return page;
    }

    private static JsonElement Harness(string scenario) => JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness(scenario)).RootElement.Clone();

    private static string Style(IRenderedComponent<BoardPage> page) => page.Find(".rm-grid").GetAttribute("style") ?? "";

    private static List<int> RowIds(IRenderedComponent<BoardPage> page) => [.. page.FindAll(".rm-row[data-id]").Select(r => int.Parse(r.GetAttribute("data-id")!, CultureInfo.InvariantCulture))];

    [Fact(DisplayName = "The calendar's items column is 340px until it is dragged, and a width is kept between 200px and 900px")]
    public void WidthIsClamped()
    {
        Assert.Equal(340, RoadmapModel.ItemsWidthOf(null));
        Assert.Equal(520, RoadmapModel.ItemsWidthOf(520));
        Assert.Equal(200, RoadmapModel.ItemsWidthOf(40));
        Assert.Equal(900, RoadmapModel.ItemsWidthOf(5000));
    }

    [Fact(DisplayName = "The items column has a splitter on its right edge when it is open, none while it is folded, and a saved width is drawn")]
    public void SplitterOnTheRightEdge()
    {
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = true, CalendarItemsWidth = 520 });
        IRenderedComponent<Roadmap> rm = page.FindComponent<Roadmap>();
        Assert.Contains("--lw:520px", Style(page));
        AngleSharp.Dom.IElement split = page.Find(".rm-left > .rm-split");
        Assert.Equal("separator", split.GetAttribute("role"));
        Assert.Equal("520", split.GetAttribute("aria-valuenow"));
        Assert.Equal("200", split.GetAttribute("aria-valuemin"));
        Assert.Equal("900", split.GetAttribute("aria-valuemax"));
        Assert.Contains("rm-split", rm.Markup);

        page.Find(".rm-corner .rm-fold").Click();   // fold: the rail has one width, its own
        Assert.Contains("items-shut", page.Find(".rm-grid").ClassList);
        Assert.DoesNotContain("--lw", Style(page));
        Assert.Empty(page.FindAll(".rm-split"));
    }

    [Fact(DisplayName = "A click on the items column's splitter does not let go of the selected item")]
    public void SplitterClickKeepsTheSelection()
    {
        int a = repo.CreateItem("Alpha");
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = true }, a);
        page.Find($".rm-row[data-id='{a}']").Click();
        Assert.Contains("selected", page.Find($".rm-row[data-id='{a}']").ClassList);
        page.Find(".rm-split").Click();
        Assert.Contains("selected", page.Find($".rm-row[data-id='{a}']").ClassList);
        page.Find(".rm-corner").Click();   // the calendar's own background does let go
        Assert.DoesNotContain("selected", page.Find($".rm-row[data-id='{a}']").ClassList);
    }

    [Fact(DisplayName = "A dragged width of the items column is saved with the view options and the calendar opens at it again")]
    public async Task WidthIsKept()
    {
        using (BunitContext ctx = new())
        {
            IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = true });
            Assert.DoesNotContain("--lw", Style(page));   // never dragged: the stylesheet's 340px
            IRenderedComponent<Roadmap> rm = page.FindComponent<Roadmap>();
            await rm.InvokeAsync(() => rm.Instance.ItemsResized(560));
            Assert.Equal(560, ctx.Services.GetRequiredService<SettingsStore>().Board(repo.Path).CalendarItemsWidth);
            Assert.Contains("--lw:560px", Style(page));
            await rm.InvokeAsync(() => rm.Instance.ItemsResized(5000));   // never wider than the limit
            Assert.Equal(900, ctx.Services.GetRequiredService<SettingsStore>().Board(repo.Path).CalendarItemsWidth);
            await rm.InvokeAsync(() => rm.Instance.ItemsResized(560));
            ctx.Services.GetRequiredService<SettingsStore>().Flush();
        }
        Assert.Equal(560, new SettingsStore(settingsFile).Board(repo.Path).CalendarItemsWidth);   // a restart reads it from the settings file
        using BunitContext again = new();
        again.Services.AddSingleton(new SettingsStore(settingsFile));
        IRenderedComponent<BoardPage> reopened = CalendarPage(again, o => o);
        Assert.Contains("--lw:560px", Style(reopened));
        IRenderedComponent<Roadmap> rm2 = reopened.FindComponent<Roadmap>();
        await rm2.InvokeAsync(() => rm2.Instance.ItemsResized(null));   // a double click gives the default back
        Assert.Null(again.Services.GetRequiredService<SettingsStore>().Board(repo.Path).CalendarItemsWidth);
        Assert.DoesNotContain("--lw", Style(reopened));
    }

    [Fact(DisplayName = "Dragging the items column's splitter widens it live, stays between the limits, and hands the width over on release")]
    public void DraggingTheSplitter()
    {
        JsonElement drag = Harness("rm-split-drag");   // pressed at 300 on a 300px column, moved 160px right
        Assert.Equal("460px", drag.GetProperty("during").GetString());
        Assert.Equal("""[["ItemsResized",460]]""", drag.GetProperty("calls").GetRawText());

        Assert.Equal("""[["ItemsResized",880]]""", Harness("rm-split-max").GetProperty("calls").GetRawText());   // not wider than the view less 120px, never past 900
        Assert.Equal("""[["ItemsResized",200]]""", Harness("rm-split-min").GetProperty("calls").GetRawText());
        Assert.Equal("""[["ItemsResized",null]]""", Harness("rm-split-reset").GetProperty("calls").GetRawText());   // a double click: the default
        Assert.Equal("""[["ItemsResized",332]]""", Harness("rm-split-key").GetProperty("calls").GetRawText());   // Right on the focused splitter: 32px
    }

    [Fact(DisplayName = "A title the column is too narrow for ends in an ellipsis, and the title takes all the width the column gains")]
    public void TitleTakesTheWidth()
    {
        string css = File.ReadAllText(Path.Combine(FindApp(), "wwwroot", "css", "app.css"));
        Assert.Matches(@"\.rm-t \{[^}]*flex: 1[^}]*text-overflow: ellipsis", css);
        Assert.Matches(@"\.rm-split \{[^}]*cursor: col-resize", css);
    }

    // ── 1.3 / 1.4 (owner, 16 Dec; decision #n1185): the folded column shows no dots, and the bars' titles show only while it is folded ──

    private (int Bar, int Milestone) DatedItems()
    {
        int bar = repo.CreateItem("A stretch of work"), ms = repo.CreateItem("Ship it");
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.SetDates(bar, DateOnly.Parse("2026-12-07", CultureInfo.InvariantCulture), DateOnly.Parse("2026-12-11", CultureInfo.InvariantCulture)).Success);
        Assert.True(WorkItemsApi.SetDue(ms, DateOnly.Parse("2026-12-16", CultureInfo.InvariantCulture)).Success);
        Assert.True(WorkItemsApi.SetMilestone(ms, true).Success);
        return (bar, ms);
    }

    [Fact(DisplayName = "With the items column folded the calendar shows no dots at all in it, and open it shows each item's colour dot")]
    public void FoldedColumnHasNoDots()
    {
        int a = repo.CreateItem("Alpha"), b = repo.CreateItem("Bravo");
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = false }, a, b);
        Assert.Contains("items-shut", page.Find(".rm-grid").ClassList);
        Assert.Empty(page.FindAll(".rm-left .rm-dot"));
        Assert.Empty(page.FindAll(".rm-left .dirty-dot"));
        Assert.Empty(page.FindAll(".rm-left .wait-dot"));

        page.Find(".rm-corner .rm-fold").Click();   // open
        Assert.DoesNotContain("items-shut", page.Find(".rm-grid").ClassList);
        Assert.Equal(2, page.FindAll(".rm-left .rm-row .rm-dot").Count);
    }

    [Fact(DisplayName = "The bars and milestone diamonds carry no title while the items column is open, and keep it while the column is folded")]
    public void BarTitlesOnlyWhileFolded()
    {
        (int bar, int ms) = DatedItems();
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = true, CalendarAt = DateOnly.Parse("2026-12-01", CultureInfo.InvariantCulture), CalendarScale = "day" }, bar, ms);
        page.WaitForElement(".rm-ms", Wait);
        Assert.Empty(page.FindAll($".rm-bar[data-id='{bar}'] .rm-bt"));
        Assert.Empty(page.FindAll($".rm-ms[data-id='{ms}'] .rm-bt"));
        Assert.Equal("A stretch of work", page.Find($".rm-row[data-id='{bar}'] .rm-t").TextContent.Trim());   // the names are in the column

        page.Find(".rm-corner .rm-fold").Click();   // fold
        Assert.Equal("A stretch of work", page.Find($".rm-bar[data-id='{bar}'] .rm-bt").TextContent);
        Assert.Equal("Ship it", page.Find($".rm-ms[data-id='{ms}'] .rm-bt").TextContent);
    }

    private static string FindApp()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "js", "app.js"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir, "TaskManager");
    }

    // ── 2.1 #n1086 (#wi290: moving an item is Alt+Shift+arrow; a bare arrow moves the selection) ──

    [Fact(DisplayName = "With a calendar row selected, Arrow Down moves the item one place down in its group and Arrow Up brings it back, as in the list")]
    public async Task ArrowsMoveTheSelectedItem()
    {
        int a = repo.CreateItem("Alpha"), b = repo.CreateItem("Bravo"), c = repo.CreateItem("Charlie");
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = true }, a, b, c);
        List<int> before = RowIds(page);
        Assert.Equal(3, before.Count);
        int moved = before[0];   // the first: it can only go down
        page.Find($".rm-row[data-id='{moved}']").Click();
        Assert.Contains("selected", page.Find($".rm-row[data-id='{moved}']").ClassList);

        await page.InvokeAsync(() => page.Find(".rm").KeyDown(new KeyboardEventArgs { Key = "ArrowDown", AltKey = true, ShiftKey = true }));
        page.WaitForAssertion(() => Assert.Equal([before[1], before[0], before[2]], RowIds(page)), Wait);
        Assert.Contains("selected", page.Find($".rm-row[data-id='{moved}']").ClassList);   // still selected, where it moved
        Assert.Equal("manual", ctx.Services.GetRequiredService<SettingsStore>().Board(repo.Path).SortBy);   // the order is the user's, saved as the list saves it

        await page.InvokeAsync(() => page.Find(".rm").KeyDown(new KeyboardEventArgs { Key = "ArrowUp", AltKey = true, ShiftKey = true }));
        page.WaitForAssertion(() => Assert.Equal(before, RowIds(page)), Wait);
    }

    // ── 1.2 #n1086, reopened 14 Dec: Up / Down also crosses a group's edge, as in the list ──

    /// <summary>Gives items a label and a priority ("high" or none) in the demo repository.</summary>
    private void Mark(int id, string? label, bool high)
    {
        using IDisposable open = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.SetLabel(id, label).Success);
        Assert.True(WorkItemsApi.SetPriority(id, high ? "high" : "").Success);
    }

    private (string? Label, bool High) Mark(int id)
    {
        using IDisposable open = OpenSpecStoreApi.InRepo(repo.Path);
        WorkItem it = WorkItemsApi.Get(id)!;
        return (it.Label, it.Priority == "high");
    }

    private async Task Press(IRenderedComponent<BoardPage> page, string key) =>
        await page.InvokeAsync(() => page.Find(".rm").KeyDown(new KeyboardEventArgs { Key = key, AltKey = true, ShiftKey = true }));

    /// <summary>Four items, two bugs then two features, grouped by label in the calendar; the page, and the ids in the order the calendar reads them.</summary>
    private (IRenderedComponent<BoardPage> Page, List<int> Ids) TwoGroups(BunitContext ctx, Func<BoardOptions, BoardOptions> options)
    {
        int[] ids = [repo.CreateItem("Alpha"), repo.CreateItem("Bravo"), repo.CreateItem("Charlie"), repo.CreateItem("Delta")];
        Mark(ids[0], "bug", false); Mark(ids[1], "bug", false); Mark(ids[2], "feature", false); Mark(ids[3], "feature", false);
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => options(o with { CalendarItemsOpen = true, GroupBy = "label", SortBy = "manual",
            Order = [.. ids.Select(BoardModel.ItemKey)] }), ids);
        return (page, RowIds(page));
    }

    [Fact(DisplayName = "In the calendar an item at the bottom of its group moves into the next group with Arrow Down, and the top one into the previous with Arrow Up, as in the list")]
    public async Task ArrowsCrossGroups()
    {
        using BunitContext ctx = new();
        (IRenderedComponent<BoardPage> page, List<int> ids) = TwoGroups(ctx, o => o);
        Assert.Equal(4, ids.Count);
        string? first = Mark(ids[0]).Label, second = Mark(ids[2]).Label;
        Assert.NotEqual(first, second);
        Assert.Equal(first, Mark(ids[1]).Label);

        int last = ids[1];   // the bottom of the first group
        page.Find($".rm-row[data-id='{last}']").Click();
        await Press(page, "ArrowDown");
        page.WaitForAssertion(() => Assert.Equal(second, Mark(last).Label), Wait);   // the next group's value: it is in that group now
        page.WaitForAssertion(() => Assert.Equal([ids[0], last, ids[2], ids[3]], RowIds(page)), Wait);   // at its start
        Assert.Contains("selected", page.Find($".rm-row[data-id='{last}']").ClassList);   // still selected

        await Press(page, "ArrowUp");   // now the top of the second group: back into the first, at its end
        page.WaitForAssertion(() => Assert.Equal(first, Mark(last).Label), Wait);
        page.WaitForAssertion(() => Assert.Equal(ids, RowIds(page)), Wait);
    }

    [Fact(DisplayName = "In the calendar with rows an item at the edge of its sub-group moves into the neighbouring sub-group, and past the row's last into the next row, as in the list")]
    public async Task ArrowsCrossSubgroupsAndRows()
    {
        // grouped by label with the rows set by priority: a row (high / the rest) holds the labels as sub-groups; read down: bug, feature of the high row, then of the other
        using BunitContext ctx = new();
        int p = repo.CreateItem("Papa"), q = repo.CreateItem("Quebec"), r = repo.CreateItem("Romeo");
        Mark(p, "bug", true); Mark(q, "feature", true); Mark(r, "bug", false);
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = true, GroupBy = "label", Swimlane = "priority", SortBy = "manual",
            Order = [.. new[] { p, q, r }.Select(BoardModel.ItemKey)] }, p, q, r);
        Assert.Equal([p, q, r], RowIds(page));

        page.Find($".rm-row[data-id='{p}']").Click();
        await Press(page, "ArrowDown");   // the only one of the high row's bug sub-group: into its feature sub-group (the label changes, the row's value stays)
        page.WaitForAssertion(() => Assert.Equal(("feature", true), Mark(p)), Wait);
        Assert.Equal(("bug", false), Mark(r));

        await Press(page, "ArrowDown");   // it landed at the start of that sub-group, in front of Quebec: one step down first
        page.WaitForAssertion(() => Assert.Equal([q, p, r], RowIds(page)), Wait);
        Assert.Equal(("feature", true), Mark(p));
        await Press(page, "ArrowDown");   // the bottom of the high row's last sub-group: into the next row's first sub-group
        page.WaitForAssertion(() => Assert.False(Mark(p).High), Wait);
        Assert.Equal("bug", Mark(p).Label);

        await Press(page, "ArrowUp");   // and back: the end of the high row's last sub-group
        page.WaitForAssertion(() => Assert.Equal(("feature", true), Mark(p)), Wait);
    }

    [Fact(DisplayName = "In the calendar Arrow Up and Down inside a group reorder the item whichever group it is in")]
    public async Task ArrowsReorderInsideALaterGroup()
    {
        using BunitContext ctx = new();
        (IRenderedComponent<BoardPage> page, List<int> ids) = TwoGroups(ctx, o => o);
        page.Find($".rm-row[data-id='{ids[3]}']").Click();   // the bottom of the second group
        await Press(page, "ArrowUp");
        page.WaitForAssertion(() => Assert.Equal([ids[0], ids[1], ids[3], ids[2]], RowIds(page)), Wait);
        Assert.Equal(Mark(ids[2]).Label, Mark(ids[3]).Label);   // the same group: only the place changed
    }

    [Fact(DisplayName = "In the calendar the arrow keys move an item by the list's code, and Left and Right are left to the timeline")]
    public async Task KeyGoesThroughTheListsHandler()
    {
        int a = repo.CreateItem("Alpha"), b = repo.CreateItem("Bravo");
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarItemsOpen = true }, a, b);
        List<int> before = RowIds(page);
        page.Find($".rm-row[data-id='{before[0]}']").Click();
        await page.InvokeAsync(() => page.Find(".rm").KeyDown(new KeyboardEventArgs { Key = "ArrowRight" }));
        Assert.Equal(before, RowIds(page));   // the timeline scrolls sideways; nothing was moved
        Assert.NotEqual("manual", ctx.Services.GetRequiredService<SettingsStore>().Board(repo.Path).SortBy);
        // the script: with a row selected the key is taken from the page and re-sent to the calendar's wrapper, as the list's and the board's are; Left and Right keep scrolling
        Assert.Equal("""["ArrowDown"]""", Harness("calendar-down").GetProperty("board").GetRawText());
        Assert.Equal("[]", Harness("calendar-right").GetProperty("board").GetRawText());
    }
}
