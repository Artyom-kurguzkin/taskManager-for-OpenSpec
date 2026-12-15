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
/// #wi290 (#n1181): one keyboard model for the board, the list and the calendar. Arrows move the selection to the neighbouring item (several selected collapse to the outermost
/// in the direction), Shift+arrows extend it, Alt+Shift+arrows move the selected items (what the arrows did before), Enter opens the item's menu (OpeningAnItemInAPaneOrWindowTests).
/// The board walks up / down in a column and left / right to the next column's nearest item; the list and the calendar walk up / down. Keys typed in a field are the field's.
/// </summary>
public sealed class BrowsingByKeyboardTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private static readonly DateOnly D = new(2026, 12, 3);
    private static readonly string[] Views = ["board", "list", "calendar"];
    private DemoRepo repo = new();   // a new one for every page opened: a test's views must not see each other's items
    private bool used;
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-browsekeys-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    // ── the model: BoardModel.KeySelect over cells ──

    private static WorkItem Item(int id) =>
        new(id, $"f{id}", $"p{id}", $"Item {id}", "Backlog", "low", [], [], [], new Dictionary<string, string>(), false, DateTime.MinValue, DateTime.MinValue, null);

    private static BoardColumn Column(string key, params int[] ids) => new(key, key, [.. ids.Select(Item)], []);

    private static IReadOnlyList<int> Walk(IReadOnlyList<BoardSection> board, bool boardView, bool rowGroups, int[] selected, int dir, bool extend = false) =>
        BoardModel.KeySelect(board, boardView, rowGroups, c => [.. c.Items.Items.Select(i => i.Id)], selected, dir, extend);

    private const int Up = -1, Down = 1, Left = -2, Right = 2;

    [Fact(DisplayName = "Board: an arrow moves the selection up and down a column and stops at its ends")]
    public void BoardUpAndDown()
    {
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 2, 3), Column("B", 4, 5)])];
        Assert.Equal([2], Walk(board, true, false, [1], Down));
        Assert.Equal([3], Walk(board, true, false, [2], Down));
        Assert.Equal([3], Walk(board, true, false, [3], Down));   // the bottom: nothing below, nothing into the next column
        Assert.Equal([1], Walk(board, true, false, [2], Up));
        Assert.Equal([1], Walk(board, true, false, [1], Up));
    }

    [Fact(DisplayName = "Board: left and right go to the nearest item of the next column that has any, at the same height or its last card")]
    public void BoardSideways()
    {
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 2, 3), Column("B", 4), Column("C"), Column("D", 5, 6)])];
        Assert.Equal([4], Walk(board, true, false, [3], Right));   // B is shorter: its last card
        Assert.Equal([5], Walk(board, true, false, [4], Right));   // C is empty: on to D
        Assert.Equal([4], Walk(board, true, false, [2], Right));   // the second card of A reaches B's only card too
        Assert.Equal([4], Walk(board, true, false, [5], Left));
        Assert.Equal([1], Walk(board, true, false, [4], Left));   // A's card at B's height 0
        Assert.Equal([1], Walk(board, true, false, [1], Left));   // the first column: nothing beyond
        Assert.Equal([6], Walk(board, true, false, [6], Right));
    }

    [Fact(DisplayName = "Board with rows: left and right stay in the row of the selected card")]
    public void BoardSidewaysInARow()
    {
        BoardColumn a1 = Column("A", 1), b1 = Column("B"), c1 = Column("C", 2), a2 = Column("A", 3), b2 = Column("B", 4), c2 = Column("C");
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 3), Column("B", 4), Column("C", 2)], [new("r1", "r1", [a1, b1, c1]), new("r2", "r2", [a2, b2, c2])])];
        Assert.Equal([2], Walk(board, true, false, [1], Right));   // B is empty in the first row: C
        Assert.Equal([4], Walk(board, true, false, [3], Right));   // the second row's own B
        Assert.Equal([4], Walk(board, true, false, [4], Right));   // nothing beyond B in this row, whatever C holds in the other
        Assert.Equal([3], Walk(board, true, false, [3], Down));    // a cell's last card: rows do not connect
    }

    [Fact(DisplayName = "List and calendar: up and down read the groups as one run, the calendar with rows row by row, and sideways does nothing")]
    public void FlatRun()
    {
        IReadOnlyList<BoardSection> plain = [new(null, [Column("A", 1, 2), Column("B", 3), Column("C", 4)])];
        Assert.Equal([3], Walk(plain, false, false, [2], Down));   // across the group edge
        Assert.Equal([2], Walk(plain, false, false, [3], Up));
        Assert.Equal([4], Walk(plain, false, false, [4], Down));
        Assert.Equal([1], Walk(plain, false, false, [1], Up));
        Assert.Equal([2], Walk(plain, false, false, [2], Right));   // no sideways

        // two rows over columns A and B: the list's groups are the columns (1, 3, 2, 4), the calendar's with rows are the rows (1, 2, 3, 4)
        IReadOnlyList<BoardSection> rows = [new(null, [Column("A", 1, 3), Column("B", 2, 4)], [new("r1", "r1", [Column("A", 1), Column("B", 2)]), new("r2", "r2", [Column("A", 3), Column("B", 4)])])];
        Assert.Equal([3], Walk(rows, false, false, [1], Down));
        Assert.Equal([2], Walk(rows, false, true, [1], Down));
        Assert.Equal([3], Walk(rows, false, true, [2], Down));
    }

    [Fact(DisplayName = "Several selected: a bare arrow keeps the outermost one in its direction")]
    public void ManyCollapse()
    {
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 2, 3, 4), Column("B", 5, 6)])];
        Assert.Equal([4], Walk(board, true, false, [2, 4, 3], Down));   // no step beyond: it only lets go of the others
        Assert.Equal([2], Walk(board, true, false, [2, 4, 3], Up));
        Assert.Equal([6], Walk(board, true, false, [1, 6], Right));
        Assert.Equal([1], Walk(board, true, false, [1, 6], Left));
        IReadOnlyList<BoardSection> list = [new(null, [Column("A", 1, 2), Column("B", 3)])];
        Assert.Equal([3], Walk(list, false, false, [1, 3], Down));
        Assert.Equal([1], Walk(list, false, false, [1, 3], Up));
    }

    [Fact(DisplayName = "Shift+arrow adds the neighbour of the outermost selected item in that direction")]
    public void Extending()
    {
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 2, 3, 4), Column("B", 5, 6)])];
        Assert.Equal([2, 3], Walk(board, true, false, [2], Down, extend: true));
        Assert.Equal([2, 3, 4], Walk(board, true, false, [2, 3], Down, extend: true));
        Assert.Equal([2, 3, 4], Walk(board, true, false, [2, 3, 4], Down, extend: true));   // the end: nothing more
        Assert.Equal([1, 2], Walk(board, true, false, [2], Up, extend: true));
        Assert.Equal([2, 6], Walk(board, true, false, [2], Right, extend: true));
        IReadOnlyList<BoardSection> list = [new(null, [Column("A", 1, 2), Column("B", 3)])];
        Assert.Equal([2, 3], Walk(list, false, false, [2], Down, extend: true));   // over the group edge
        Assert.Equal([1], Walk(list, false, false, [1], Right, extend: true));
    }

    private static (IReadOnlyList<int> Ids, int? Anchor, int? Lead) Stretch(IReadOnlyList<BoardSection> board, bool boardView, int[] selected, int? anchor, int? lead, int dir) =>
        BoardModel.KeyExtend(board, boardView, false, c => [.. c.Items.Items.Select(i => i.Id)], selected, anchor, lead, dir);

    [Fact(DisplayName = "Shift+arrows are anchored like a file manager's: the active end moves, and going back toward the anchor shrinks the selection")]
    public void ExtendingIsAnchored()
    {
        IReadOnlyList<BoardSection> list = [new(null, [Column("A", 1, 2, 3), Column("B", 4, 5)])];
        (IReadOnlyList<int> ids, int? anchor, int? lead) = Stretch(list, false, [3], 3, 3, Down);
        Assert.Equal("3,4|3|4", Flat((ids, anchor, lead)));
        (ids, anchor, lead) = Stretch(list, false, [.. ids], anchor, lead, Down);
        Assert.Equal("3,4,5|3|5", Flat((ids, anchor, lead)));
        (ids, anchor, lead) = Stretch(list, false, [.. ids], anchor, lead, Up);   // back toward the anchor: the end lets go
        Assert.Equal("3,4|3|4", Flat((ids, anchor, lead)));
        (ids, anchor, lead) = Stretch(list, false, [.. ids], anchor, lead, Up);
        Assert.Equal("3|3|3", Flat((ids, anchor, lead)));
        (ids, anchor, lead) = Stretch(list, false, [.. ids], anchor, lead, Up);   // past the anchor: it grows the other way
        Assert.Equal("2,3|3|2", Flat((ids, anchor, lead)));
        Assert.Equal("1,2,3|3|1", Flat(Stretch(list, false, [2, 3], 3, 2, Up)));
        Assert.Equal("1,3|3|3", Flat(Stretch(list, false, [1, 3, 4], 3, 4, Up)));   // an item picked apart (1) stays while the stretch shrinks

        // the board: the rectangle between the anchor and the active end, within the anchor's row
        IReadOnlyList<BoardSection> board = [new(null, [Column("A", 1, 2, 3), Column("B", 4, 5, 6)])];
        Assert.Equal("1,2,4,5|1|5", Flat(Stretch(board, true, [1, 2], 1, 2, Right)));
        Assert.Equal("1,4|1|4", Flat(Stretch(board, true, [1, 2, 4, 5], 1, 5, Up)));
        Assert.Equal("1,2|1|2", Flat(Stretch(board, true, [1, 2, 4, 5], 1, 5, Left)));

        // no anchor kept: the selection's end against the direction anchors it
        Assert.Equal("2,3,4|2|4", Flat(Stretch(list, false, [2, 3], null, null, Down)));
        Assert.Equal("1,2,3|3|1", Flat(Stretch(list, false, [2, 3], null, null, Up)));
    }

    private static string Flat((IReadOnlyList<int> Ids, int? Anchor, int? Lead) r) => string.Join(",", r.Ids) + "|" + r.Anchor + "|" + r.Lead;

    // ── the pages: one set of keys, in the board, the list and the calendar ──

    /// <summary>Three items in one column (a, b, c in that order, dated) and two in a later one (d, e) on a page in the view.</summary>
    private (IRenderedComponent<BoardPage> Page, int[] Ids) Open(BunitContext ctx, string view, Func<BoardOptions, BoardOptions>? options = null)
    {
        if (used) { repo.Dispose(); repo = new(); }
        used = true;
        int[] ids = [repo.CreateItem("Alpha"), repo.CreateItem("Bravo"), repo.CreateItem("Charlie"), repo.CreateItem("Delta"), repo.CreateItem("Echo")];
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            for (int i = 0; i < ids.Length; i++) Assert.True(WorkItemsApi.SetDates(ids[i], D.AddDays(i * 2), D.AddDays(i * 2 + 1)).Success);
            Assert.True(WorkItemsApi.SetStatus(ids[3], "In Progress").Success);
            Assert.True(WorkItemsApi.SetStatus(ids[4], "In Progress").Success);
        }
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        BoardOptions plain = new(GroupBy: "status", Swimlane: BoardModel.NoSwimlane, ColorBy: BoardModel.NoSwimlane, SortBy: "manual", Order: [.. ids.Select(BoardModel.ItemKey)]);
        plain = view switch
        {
            "list" => plain with { View = "list", ListGroupBy = "status", ListSwimlane = BoardModel.NoSwimlane },
            "calendar" => plain with { View = "calendar", CalendarAt = D.AddDays(-3), CalendarItemsOpen = true },
            _ => plain,
        };
        settings.SaveBoard(repo.Path, options is null ? plain : options(plain));
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        foreach (int id in ids) page.WaitForElement(view == "calendar" ? $".rm-row[data-id='{id}']" : Selector(view, id), Wait);
        return (page, ids);
    }

    /// <summary>The element of an item in a view: a board card, a list row, a calendar row (the item's line in the items column; its bar selects the same item).</summary>
    private static string Selector(string view, int id) => view switch { "board" => $".card[data-id='{id}']", "list" => $"tr[data-id='{id}']", _ => $".rm-row[data-id='{id}']" };

    private static string Keys(string view) => view switch { "board" => ".board-wrap", "list" => ".tbl-wrap", _ => ".rm" };

    private static bool IsSelected(IRenderedComponent<BoardPage> page, string view, int id) => view == "list"
        ? (page.FindAll("style[data-rowmarks]").FirstOrDefault()?.GetAttribute("data-selected") ?? "[]").Contains(page.Find(Selector(view, id)).GetAttribute("data-row")!)
        : page.Find(Selector(view, id)).ClassList.Contains("selected");

    private static int[] SelectedIds(IRenderedComponent<BoardPage> page, string view, int[] ids) => [.. ids.Where(id => IsSelected(page, view, id))];

    /// <summary>The ids in the order the view draws them.</summary>
    private static int[] Drawn(IRenderedComponent<BoardPage> page, string view)
    {
        string selector = view switch { "board" => ".card[data-id]", "list" => "tr[data-id]", _ => ".rm-row[data-id]" };
        return [.. page.FindAll(selector).Select(e => int.Parse(e.GetAttribute("data-id")!, CultureInfo.InvariantCulture))];
    }

    private static async Task Press(IRenderedComponent<BoardPage> page, string view, string key, bool alt = false, bool shift = false, bool ctrl = false) =>
        await page.InvokeAsync(() => page.Find(Keys(view)).KeyDown(new KeyboardEventArgs { Key = key, AltKey = alt, ShiftKey = shift, CtrlKey = ctrl }));

    private static Task Arrow(IRenderedComponent<BoardPage> page, string view, string key) => Press(page, view, key);
    private static Task Extend(IRenderedComponent<BoardPage> page, string view, string key) => Press(page, view, key, shift: true);
    private static Task Move(IRenderedComponent<BoardPage> page, string view, string key) => Press(page, view, key, alt: true, shift: true);

    private static void Select(IRenderedComponent<BoardPage> page, string view, params int[] ids)
    {
        page.Find(Selector(view, ids[0])).Click();
        foreach (int id in ids.Skip(1)) page.Find(Selector(view, id)).Click(new MouseEventArgs { CtrlKey = true });
    }

    private WorkItem Read(int id)
    {
        using (OpenSpecStoreApi.InRepo(repo.Path)) return WorkItemsApi.Get(id)!;
    }

    [Fact(DisplayName = "An arrow moves the selection to the neighbouring item in the board, the list and the calendar, and writes nothing")]
    public async Task ArrowsMoveTheSelection()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            int[] before = Drawn(page, view);
            IReadOnlyList<string>? order = ctx.Services.GetRequiredService<SettingsStore>().Board(repo.Path).Order;
            int events = repo.Events(ids[0]).Count;
            Select(page, view, ids[0]);

            await Arrow(page, view, "ArrowDown");
            Assert.Equal([ids[1]], SelectedIds(page, view, ids));
            await Arrow(page, view, "ArrowDown");
            Assert.Equal([ids[2]], SelectedIds(page, view, ids));
            await Arrow(page, view, "ArrowDown");
            // the board's column ends here; the list and the calendar read on into the next group
            Assert.Equal(view == "board" ? [ids[2]] : [ids[3]], SelectedIds(page, view, ids));
            await Arrow(page, view, "ArrowUp");
            Assert.Equal(view == "board" ? [ids[1]] : [ids[2]], SelectedIds(page, view, ids));

            Assert.Equal(before, Drawn(page, view));   // nothing moved
            Assert.Equal(events, repo.Events(ids[0]).Count);   // and nothing was written
            Assert.Equal(order, ctx.Services.GetRequiredService<SettingsStore>().Board(repo.Path).Order);   // "my order" is untouched
        }
    }

    [Fact(DisplayName = "Board: left and right select the next column's nearest item, and in the list and the calendar they select nothing else")]
    public async Task SidewaysSelection()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[1]);   // the second of three
            await Arrow(page, view, "ArrowRight");
            Assert.Equal(view == "board" ? [ids[4]] : [ids[1]], SelectedIds(page, view, ids));   // the second column's second card (Echo); elsewhere nothing happens
            await Arrow(page, view, "ArrowLeft");
            Assert.Equal([ids[1]], SelectedIds(page, view, ids));
            if (view != "board") continue;
            await Arrow(page, view, "ArrowLeft");
            Assert.Equal([ids[1]], SelectedIds(page, view, ids));   // the first column: nothing beyond
        }
    }

    [Fact(DisplayName = "With several items selected a bare arrow keeps the outermost one in its direction, in every view")]
    public async Task SeveralCollapseToTheOutermost()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[0], ids[2]);
            Assert.Equal([ids[0], ids[2]], SelectedIds(page, view, ids));
            await Arrow(page, view, "ArrowDown");
            Assert.Equal([ids[2]], SelectedIds(page, view, ids));   // the lower one stays, the other lets go

            Select(page, view, ids[0], ids[2]);
            await Arrow(page, view, "ArrowUp");
            Assert.Equal([ids[0]], SelectedIds(page, view, ids));
        }
    }

    [Fact(DisplayName = "Shift+arrow extends the selection from its anchor and going back shrinks it, in every view")]
    public async Task ShiftArrowsExtend()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[0]);
            await Extend(page, view, "ArrowDown");
            Assert.Equal([ids[0], ids[1]], SelectedIds(page, view, ids));
            await Extend(page, view, "ArrowDown");
            Assert.Equal([ids[0], ids[1], ids[2]], SelectedIds(page, view, ids));
            await Extend(page, view, "ArrowUp");   // back toward the anchor (the first one clicked): the active end lets go
            Assert.Equal([ids[0], ids[1]], SelectedIds(page, view, ids));
            await Extend(page, view, "ArrowUp");
            Assert.Equal([ids[0]], SelectedIds(page, view, ids));
            await Extend(page, view, "ArrowDown");
            Assert.Equal([ids[0], ids[1]], SelectedIds(page, view, ids));
            if (view == "board")
            {
                await Extend(page, view, "ArrowRight");   // the rectangle from the anchor to the next column's card at the active end's height
                Assert.Equal([ids[0], ids[1], ids[3], ids[4]], SelectedIds(page, view, ids));
                await Extend(page, view, "ArrowLeft");
                Assert.Equal([ids[0], ids[1]], SelectedIds(page, view, ids));
            }
            else
            {
                Select(page, view, ids[3]);   // from the next group up past the anchor, then back down: it shrinks to the anchor again
                await Extend(page, view, "ArrowUp");
                await Extend(page, view, "ArrowUp");
                Assert.Equal([ids[1], ids[2], ids[3]], SelectedIds(page, view, ids));
                await Extend(page, view, "ArrowDown");
                Assert.Equal([ids[2], ids[3]], SelectedIds(page, view, ids));
            }
        }
    }

    [Fact(DisplayName = "Shift+click toggles one item in the selection, in every view, and a Shift+arrow goes on from there")]
    public async Task ShiftClickThenShiftArrow()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[0]);
            page.Find(Selector(view, ids[2])).Click(new MouseEventArgs { ShiftKey = true });
            Assert.Equal([ids[0], ids[2]], SelectedIds(page, view, ids));   // not the range between them
            page.Find(Selector(view, ids[0])).Click(new MouseEventArgs { ShiftKey = true });
            Assert.Equal([ids[2]], SelectedIds(page, view, ids));
            await Extend(page, view, "ArrowUp");
            Assert.Equal([ids[1], ids[2]], SelectedIds(page, view, ids));
        }
    }

    [Fact(DisplayName = "Alt+Shift+Up and Down reorder the selected item in the board, the list and the calendar; a bare arrow does not")]
    public async Task AltShiftReorders()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[1]);
            await Move(page, view, "ArrowDown");
            page.WaitForAssertion(() => Assert.Equal([ids[0], ids[2], ids[1], ids[3], ids[4]], Drawn(page, view)), Wait);
            Assert.Equal([ids[1]], SelectedIds(page, view, ids));   // still selected, where it went
            await Move(page, view, "ArrowUp");
            page.WaitForAssertion(() => Assert.Equal(ids, Drawn(page, view)), Wait);
        }
    }

    [Fact(DisplayName = "Alt+Shift+arrows move several selected items together, as the arrows did")]
    public async Task AltShiftMovesSeveral()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[0], ids[1]);
            await Move(page, view, "ArrowDown");
            page.WaitForAssertion(() => Assert.Equal([ids[2], ids[0], ids[1], ids[3], ids[4]], Drawn(page, view)), Wait);
            Assert.Equal([ids[0], ids[1]], SelectedIds(page, view, ids));
        }
    }

    [Fact(DisplayName = "Board: Alt+Shift+Left and Right change the selected card's column")]
    public async Task AltShiftSidewaysOnTheBoard()
    {
        await using BunitContext ctx = new();
        (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, "board");
        Select(page, "board", ids[0]);
        await Move(page, "board", "ArrowRight");
        page.WaitForAssertion(() => Assert.NotEqual("Backlog", Read(ids[0]).Status), Wait);
        Assert.Equal([ids[0]], SelectedIds(page, "board", ids));
    }

    [Fact(DisplayName = "List: Alt+Shift+Left and Right move nothing, the list moves up and down only")]
    public async Task AltShiftSidewaysInTheList()
    {
        await using BunitContext ctx = new();
        (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, "list");
        Select(page, "list", ids[0]);
        await Move(page, "list", "ArrowRight");
        await Move(page, "list", "ArrowLeft");
        Assert.Equal("Backlog", Read(ids[0]).Status);
        Assert.Equal(ids, Drawn(page, "list"));
    }

    [Fact(DisplayName = "Calendar: Alt+Shift+Left and Right shift the selected items' dates by one grid division of the resolution")]
    public async Task AltShiftSidewaysOnTheCalendar()
    {
        await using BunitContext ctx = new();
        (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, "calendar");
        (DateOnly? Started, DateOnly? Due) a = (Read(ids[0]).Started, Read(ids[0]).Due), b = (Read(ids[1]).Started, Read(ids[1]).Due);
        Select(page, "calendar", ids[0]);
        await Move(page, "calendar", "ArrowRight");   // the day resolution: a day on
        page.WaitForAssertion(() => Assert.Equal((a.Started!.Value.AddDays(1), a.Due!.Value.AddDays(1)), (Read(ids[0]).Started, Read(ids[0]).Due)), Wait);
        await Move(page, "calendar", "ArrowLeft");
        page.WaitForAssertion(() => Assert.Equal((a.Started!.Value, a.Due!.Value), (Read(ids[0]).Started, Read(ids[0]).Due)), Wait);
        await Move(page, "calendar", "ArrowLeft");
        page.WaitForAssertion(() => Assert.Equal((a.Started!.Value.AddDays(-1), a.Due!.Value.AddDays(-1)), (Read(ids[0]).Started, Read(ids[0]).Due)), Wait);
        Assert.Equal(b, (Read(ids[1]).Started, Read(ids[1]).Due));   // the others did not move
        Assert.Equal([ids[0]], SelectedIds(page, "calendar", ids));

        // with several selected they move together (two that have not moved yet)
        (DateOnly? Started, DateOnly? Due) c = (Read(ids[2]).Started, Read(ids[2]).Due), d = (Read(ids[3]).Started, Read(ids[3]).Due);
        await Arrow(page, "calendar", "ArrowDown");   // by the keys: the page is still redrawing after the writes above
        await Arrow(page, "calendar", "ArrowDown");
        await Extend(page, "calendar", "ArrowDown");
        Assert.Equal([ids[2], ids[3]], SelectedIds(page, "calendar", ids));
        await Move(page, "calendar", "ArrowRight");
        page.WaitForAssertion(() => Assert.Equal((c.Started!.Value.AddDays(1), c.Due!.Value.AddDays(1)), (Read(ids[2]).Started, Read(ids[2]).Due)), Wait);
        page.WaitForAssertion(() => Assert.Equal((d.Started!.Value.AddDays(1), d.Due!.Value.AddDays(1)), (Read(ids[3]).Started, Read(ids[3]).Due)), Wait);
    }

    [Fact(DisplayName = "Calendar: at the week resolution Alt+Shift+Right shifts the dates by a week, and at the month one by a month")]
    public async Task AltShiftSidewaysFollowsTheResolution()
    {
        foreach ((string scale, Func<DateOnly, DateOnly> next) in new (string, Func<DateOnly, DateOnly>)[] { ("week", d => d.AddDays(7)), ("month", d => d.AddMonths(1)) })
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, "calendar", o => o with { CalendarScale = scale });
            DateOnly start = Read(ids[0]).Started!.Value;
            Select(page, "calendar", ids[0]);
            await Move(page, "calendar", "ArrowRight");
            page.WaitForAssertion(() => Assert.Equal(next(start), Read(ids[0]).Started), Wait);
            Assert.Equal(next(start).AddDays(1), Read(ids[0]).Due);   // the item keeps its length
        }
    }

    [Fact(DisplayName = "The keys are left alone while the script says they came from a text field, a picker's filter or a menu")]
    public async Task NoKeysWhileTyping()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[1]);
            ctx.JSInterop.Setup<bool>("rtm.keyAside").SetResult(true);
            int[] before = Drawn(page, view);
            foreach (string key in new[] { "ArrowDown", "ArrowUp", "ArrowLeft", "ArrowRight" })
            {
                await Arrow(page, view, key);
                await Extend(page, view, key);
                await Move(page, view, key);
            }
            Assert.Equal([ids[1]], SelectedIds(page, view, ids));
            Assert.Equal(before, Drawn(page, view));
            Assert.Equal("Backlog", Read(ids[1]).Status);
            Assert.Empty(page.FindAll("[role=menu]"));
        }
    }

    [Fact(DisplayName = "Alt with an arrow, and Ctrl with an arrow, do nothing to the selection or the items")]
    public async Task OtherChordsAreNotOurs()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int[] ids) = Open(ctx, view);
            Select(page, view, ids[1]);
            int[] before = Drawn(page, view);
            await Press(page, view, "ArrowDown", alt: true);
            await Press(page, view, "ArrowDown", ctrl: true);
            await Press(page, view, "ArrowDown", ctrl: true, alt: true);
            Assert.Equal([ids[1]], SelectedIds(page, view, ids));
            Assert.Equal(before, Drawn(page, view));
        }
    }

    // ── the script (app.js over Js/keys-harness.js): which keys reach the view, and with which modifiers ──

    private static JsonElement Harness(string scenario) => JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness(scenario)).RootElement.Clone();

    private static string[] Got(string scenario) => [.. Harness(scenario).GetProperty("board").EnumerateArray().Select(k => k.GetString()!)];

    [Fact(DisplayName = "The script hands the view arrows with their Shift and Alt, and Enter, when the view or its selected item has the focus")]
    public void ScriptForwardsTheModifiers()
    {
        Assert.Equal(["ArrowDown"], Got("board|ArrowDown|"));
        Assert.Equal(["ArrowDown+shift"], Got("board|ArrowDown|shift"));
        Assert.Equal(["ArrowRight+alt+shift"], Got("board|ArrowRight|alt+shift"));
        Assert.Equal(["Enter"], Got("board|Enter|"));
        Assert.Equal(["Enter"], Got("board-card|Enter|"));   // a card that holds the focus
        Assert.Equal(["ArrowDown"], Got("calendar-row|ArrowDown|"));
        Assert.Equal(["ArrowDown+alt+shift"], Got("calendar-row|ArrowDown|alt+shift"));
        Assert.Equal(["Enter"], Got("calendar-row|Enter|"));   // the row's own button would open the item: the key is the view's
    }

    [Fact(DisplayName = "The script leaves Left and Right to the calendar's timeline, except Alt+Shift+Left and Right which shift dates")]
    public void ScriptKeepsTheTimeline()
    {
        Assert.Empty(Got("calendar-row|ArrowRight|"));
        Assert.Empty(Got("calendar-row|ArrowLeft|shift"));
        Assert.Equal(["ArrowRight+alt+shift"], Got("calendar-row|ArrowRight|alt+shift"));
        Assert.Equal(["ArrowLeft+alt+shift"], Got("calendar-row|ArrowLeft|alt+shift"));
    }

    [Fact(DisplayName = "The script does not hand the view a key typed in a field, or Enter on a button, or Alt+arrow, and says the key was aside")]
    public void ScriptLeavesFieldsAndButtonsAlone()
    {
        foreach (string key in new[] { "ArrowLeft|", "ArrowDown|shift", "ArrowRight|alt+shift", "Enter|" })
        {
            JsonElement field = Harness("board-field|" + key);
            Assert.Equal(0, field.GetProperty("board").GetArrayLength());   // typing in a field: the field's key
            Assert.True(field.GetProperty("aside").GetBoolean());          // and BoardPage.KeyDown is told so
            Assert.False(field.GetProperty("prevented").GetBoolean());
        }
        Assert.Empty(Got("board-pill|Enter|"));   // a button of the card keeps its Enter
        Assert.Empty(Got("board-pane|ArrowDown|alt"));   // Alt+arrow is the browser's Back
        Assert.False(Harness("board|ArrowDown|").GetProperty("aside").GetBoolean());
    }
}
