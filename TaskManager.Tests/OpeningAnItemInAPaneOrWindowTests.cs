using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi278 2.5 (n1087, owner 8 Dec: "still not done"): a click on the one selected item opens it; a Shift+click on that same item opens a small popup at the pointer with
/// "Open in new pane" and "Open in new window". The board, the list and the calendar are one browser, so the three do the same. A Shift+click on an item that is not the
/// selected one still selects (#wi253's range), and Ctrl/⌘-click still toggles.
/// </summary>
public sealed class OpeningAnItemInAPaneOrWindowTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-openin-" + Guid.NewGuid().ToString("N")[..8] + ".json");
    private readonly List<(string Root, int Id)> windows = [];

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static readonly DateOnly D = new(2026, 12, 3);
    private static readonly string[] Views = ["board", "list", "calendar"];

    /// <summary>The element of an item in a view: a board card, a list row, a calendar bar.</summary>
    private static string Selector(string view, int id) => view switch { "board" => $".card[data-id='{id}']", "list" => $"tr[data-id='{id}']", _ => $".rm-bar[data-id='{id}']" };

    /// <summary>Two dated items on a board page in the view, the new-window launcher recording its calls.</summary>
    private (IRenderedComponent<BoardPage> Page, int A, int B) Open(BunitContext ctx, string view)
    {
        int a = repo.CreateItem("First"), b = repo.CreateItem("Second");
        using (OpenSpecStore.OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.True(WorkItems.WorkItemsApi.SetDates(a, D, D.AddDays(1)).Success);
            Assert.True(WorkItems.WorkItemsApi.SetDates(b, D.AddDays(3), D.AddDays(4)).Success);
        }
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton<WindowLauncher>((root, id) => { windows.Add((root, id)); return (true, ""); });
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        BoardOptions plain = new(GroupBy: "status", Swimlane: BoardModel.NoSwimlane, ColorBy: BoardModel.NoSwimlane);
        settings.SaveBoard(repo.Path, view switch
        {
            "list" => plain with { View = "list", ListGroupBy = "status", ListSwimlane = BoardModel.NoSwimlane },
            "calendar" => plain with { View = "calendar", CalendarAt = D.AddDays(-3) },
            _ => plain,
        });
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement(Selector(view, a), Wait);
        page.WaitForElement(Selector(view, b), Wait);
        return (page, a, b);
    }

    /// <summary>Whether the item is drawn selected: a card's or bar's class, a list row's mark (RowMarks lists the selected rows' keys).</summary>
    private static bool Selected(IRenderedComponent<BoardPage> page, string view, int id) => view == "list"
        ? (page.FindAll("style[data-rowmarks]").FirstOrDefault()?.GetAttribute("data-selected") ?? "[]").Contains(page.Find(Selector(view, id)).GetAttribute("data-row")!)
        : page.Find(Selector(view, id)).ClassList.Contains("selected");

    private static string[] Choices(IRenderedComponent<BoardPage> page) => [.. page.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];

    private static MouseEventArgs ShiftAt(double x, double y) => new() { ShiftKey = true, ClientX = x, ClientY = y };

    [Fact(DisplayName = "A Shift+click on the one selected item opens a popup at the pointer with Open in new pane and Open in new window, in the board, the list and the calendar, and the item stays selected")]
    public async Task ShiftClickOnTheSelectedItemOpensThePopup()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int a, _) = Open(ctx, view);
            page.Find(Selector(view, a)).Click();   // the first click selects it
            Assert.True(Selected(page, view, a));
            Assert.Empty(page.FindAll("[role=menu]"));

            page.Find(Selector(view, a)).Click(ShiftAt(240, 180));

            page.WaitForElement("[role=menu]", Wait);
            Assert.Equal(["Open in new pane", "Open in new window"], Choices(page));
            Assert.Contains("left:240px", page.Find(".open-at").GetAttribute("style"));   // the popup hangs off the pointer
            Assert.Contains("top:180px", page.Find(".open-at").GetAttribute("style"));
            Assert.True(Selected(page, view, a));
            Assert.Empty(windows);   // nothing opened by the click itself
        }
    }

    [Fact(DisplayName = "Esc closes the popup and opens nothing, and a plain click on the selected item still opens its page")]
    public async Task EscClosesAndAPlainClickStillOpens()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int a, _) = Open(ctx, view);
            page.Find(Selector(view, a)).Click();
            page.Find(Selector(view, a)).Click(ShiftAt(10, 10));
            page.WaitForElement("[role=menu]", Wait);

            await page.InvokeAsync(() => page.Find("[role=menu]").KeyDown("Escape"));

            page.WaitForAssertion(() => Assert.Empty(page.FindAll("[role=menu]")), Wait);
            Assert.Equal(1, ctx.Services.GetRequiredService<UiService>().Panes.All.Count);
            Assert.Empty(windows);
            Assert.True(Selected(page, view, a));

            page.Find(Selector(view, a)).Click();   // the plain second click: the item's page
            Assert.EndsWith($"item/{a}", ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri);
        }
    }

    [Fact(DisplayName = "Open in new pane opens the item's page in a new pane beside the tracked one, in every view")]
    public async Task NewPane()
    {
        foreach (string view in Views)
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int a, _) = Open(ctx, view);
            Panes panes = ctx.Services.GetRequiredService<UiService>().Panes;
            Pane first = panes.Active;
            page.Find(Selector(view, a)).Click();
            page.Find(Selector(view, a)).Click(ShiftAt(50, 60));
            page.WaitForElement("[role=menu]", Wait);

            await page.InvokeAsync(() => page.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == "Open in new pane").Click());

            Assert.Equal([first.Path, $"item/{a}"], panes.All.Select(p => p.Path));
            Assert.Equal($"item/{a}", panes.Active.Path);
            page.WaitForAssertion(() => Assert.Empty(page.FindAll("[role=menu]")), Wait);
            Assert.Empty(windows);
        }
    }

    [Fact(DisplayName = "Open in new window asks the window launcher for a window on the item, in every view, and opens no pane")]
    public async Task NewWindow()
    {
        foreach (string view in Views)
        {
            windows.Clear();
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int a, _) = Open(ctx, view);
            page.Find(Selector(view, a)).Click();
            page.Find(Selector(view, a)).Click(ShiftAt(50, 60));
            page.WaitForElement("[role=menu]", Wait);

            await page.InvokeAsync(() => page.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == "Open in new window").Click());

            Assert.Equal([(repo.Path, a)], windows);
            Assert.Equal(1, ctx.Services.GetRequiredService<UiService>().Panes.All.Count);
            page.WaitForAssertion(() => Assert.Empty(page.FindAll("[role=menu]")), Wait);
        }
    }

    [Fact(DisplayName = "A Shift+click on an item that is not the selected one still selects the range and opens no popup, and so does a Shift+click when nothing is selected")]
    public void ShiftClickElsewhereStillSelects()
    {
        foreach (string view in Views)
        {
            using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int a, int b) = Open(ctx, view);

            page.Find(Selector(view, a)).Click(ShiftAt(5, 5));   // nothing selected: it selects the item, as before
            Assert.True(Selected(page, view, a));
            Assert.Empty(page.FindAll("[role=menu]"));

            page.Find(Selector(view, b)).Click(ShiftAt(5, 5));   // another item: the range from the anchor
            Assert.True(Selected(page, view, b));
            Assert.True(Selected(page, view, a));
            Assert.Empty(page.FindAll("[role=menu]"));
        }
    }

    [Fact(DisplayName = "A Shift+click on an item in a selection of several selects as before and opens no popup")]
    public void ShiftClickInASelectionOfSeveral()
    {
        foreach (string view in Views)
        {
            using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int a, int b) = Open(ctx, view);
            page.Find(Selector(view, a)).Click();
            page.Find(Selector(view, b)).Click(new MouseEventArgs { CtrlKey = true });   // two selected

            page.Find(Selector(view, b)).Click(ShiftAt(5, 5));

            Assert.Empty(page.FindAll("[role=menu]"));
            Assert.True(Selected(page, view, a) && Selected(page, view, b));   // the range from the anchor (b) to b: both stay
        }
    }

    [Fact(DisplayName = "Shift+Enter with one item selected opens the same popup from the keyboard on the board and in the list")]
    public async Task ShiftEnterOpensThePopup()
    {
        foreach (string view in new[] { "board", "list" })
        {
            await using BunitContext ctx = new();
            (IRenderedComponent<BoardPage> page, int a, _) = Open(ctx, view);
            string wrap = view == "board" ? ".board-wrap" : ".tbl-wrap";
            await page.InvokeAsync(() => page.Find(wrap).KeyDown(new KeyboardEventArgs { Key = "Enter", ShiftKey = true }));
            Assert.Empty(page.FindAll("[role=menu]"));   // nothing selected: nothing to open

            page.Find(Selector(view, a)).Click();
            await page.InvokeAsync(() => page.Find(wrap).KeyDown(new KeyboardEventArgs { Key = "Enter", ShiftKey = true }));

            page.WaitForElement("[role=menu]", Wait);
            Assert.Equal(["Open in new pane", "Open in new window"], Choices(page));
        }
    }
}
