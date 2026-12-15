using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi255 1.2: the window's panes. The command palette (Alt+\) opens a browser view or a chat as a NEW pane beside the one the side menu tracks (the yellow dot); Ctrl+Alt+Left/Right
/// swaps the tracked pane with its neighbour, Ctrl+Shift+Left/Right moves the tracking; every chat pane has its own chat; the layout is kept in the user settings; with a chat pane
/// tracked, a double-click on its prompt strip opens the prompts filter over it (#wi255 n992: no Prompts section in the side menu). The browser panes show an address no page has ("Page not found"), so no board is drawn.
/// </summary>
public sealed class OpeningPanesTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-panes-").FullName;
    private readonly ChatStore store;
    private string SettingsFile => Path.Combine(temp, "settings.json");

    public OpeningPanesTests() => store = new ChatStore(new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin)) { Secrets = () => [] };

    private readonly List<FakeAcpAgent> others = [];

    private FakeAcpAgent Another()
    {
        FakeAcpAgent agent = new("reply");
        lock (others) others.Add(agent);
        return agent;
    }

    public void Dispose()
    {
        foreach (FakeAcpAgent agent in others) agent.DisposeAsync().AsTask().Wait(Wait);
        repo.Dispose();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A window: the layout's services, the window's chat and one more chat for each further chat pane.</summary>
    private BunitContext NewContext(IAgentLauncher agent, ChatSession chat)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(SettingsFile));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        ctx.Services.AddSingleton(new ChatSessions(chat, () => new ChatSession(Another(), store: store)));   // a fake agent serves one chat: each further chat pane has its own
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("nowhere");   // the browser panes show "Page not found": no board to draw
        return ctx;
    }

    private static IRenderedComponent<MainLayout> Layout(BunitContext ctx) => ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));

    private static Panes PanesOf(BunitContext ctx) => ctx.Services.GetRequiredService<UiService>().Panes;

    /// <summary>The panes as drawn, left to right: "chat" or "browser", with a star on the one the dot marks.</summary>
    private static string[] Drawn(IRenderedComponent<MainLayout> layout) =>
        [.. layout.FindAll("main.panes > section.pane").Select(p => (p.QuerySelector(".chat") is null ? "browser" : "chat") + (p.QuerySelector(".pane-dot") is null ? "" : "*"))];

    private static async Task Pick(IRenderedComponent<MainLayout> layout, string label)
    {
        await layout.InvokeAsync(() => layout.Instance.OpenPalette());   // Alt+\
        await layout.InvokeAsync(() => layout.FindAll(".palette [role=option]").Single(o => o.TextContent.Contains(label)).Click());
    }

    [Fact(DisplayName = "Alt+\\ opens the command palette: Browser view, Search (not yet), Chat; a pick opens a new pane beside the tracked one")]
    public async Task PaletteOpensANewPaneBesideTheTrackedOne()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);

        await layout.InvokeAsync(() => layout.Instance.OpenPalette());
        IReadOnlyList<IElement> options = layout.FindAll(".palette [role=option]");
        Assert.Equal(["Browser view", "Search", "Chat"], options.Select(o => o.QuerySelector(".pal-name")!.TextContent.Trim()));
        Assert.True(options[1].HasAttribute("disabled"));   // a placeholder
        Assert.Contains("not yet", options[1].TextContent);
        await layout.InvokeAsync(() => layout.Find(".palette").KeyDown("Escape"));
        Assert.Empty(layout.FindAll(".palette"));
        Assert.Single(PanesOf(ctx).All);   // Esc opens nothing

        await Pick(layout, "Chat");
        Assert.Equal(["browser", "chat*"], Drawn(layout));   // beside the tracked pane, and tracked
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));   // Ctrl+Shift+Left
        Assert.Equal(["browser*", "chat"], Drawn(layout));
        await Pick(layout, "Browser view");
        Assert.Equal(["browser", "browser*", "chat"], Drawn(layout));   // a NEW pane right of the tracked one, not at the end
        await Pick(layout, "Chat");
        Assert.Equal(["browser", "browser", "chat*", "chat"], Drawn(layout));   // any number side by side
        Assert.Empty(layout.FindAll(".palette"));
    }

    /// <summary>The palette's option that holds the keyboard focus: the roving one (tabindex 0), which rtm.focusFirst focuses in the window.</summary>
    private static string Focused(IRenderedComponent<MainLayout> layout) =>
        layout.FindAll(".palette [role=option][tabindex='0']").Single().QuerySelector(".pal-name")!.TextContent.Trim();

    [Fact(DisplayName = "The command palette opens with its first option focused; Up/Down and Tab move over the disabled Search, Enter picks, Esc closes and gives the focus back")]
    public async Task PaletteByKeyboard()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);

        await layout.InvokeAsync(() => layout.Instance.OpenPalette());   // Alt+        Assert.Equal("Browser view", Focused(layout));
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.focusFirst");   // the window's focus goes there too
        Assert.Equal("-1", layout.Find(".palette [role=option][disabled]").GetAttribute("tabindex"));

        async Task Key(string key, bool shift = false) =>
            await layout.InvokeAsync(() => layout.Find(".palette [role=option][tabindex='0']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = key, ShiftKey = shift }));
        await Key("ArrowDown");
        Assert.Equal("Chat", Focused(layout));   // Search (not yet) is skipped
        await Key("ArrowDown");
        Assert.Equal("Browser view", Focused(layout));   // wraps
        await Key("ArrowUp");
        Assert.Equal("Chat", Focused(layout));
        await Key("Tab");
        Assert.Equal("Browser view", Focused(layout));
        await Key("Tab", shift: true);
        Assert.Equal("Chat", Focused(layout));
        await Key("Enter");
        Assert.Empty(layout.FindAll(".palette"));
        Assert.Equal(["browser", "chat*"], Drawn(layout));   // Enter picked Chat

        await layout.InvokeAsync(() => layout.Instance.OpenPalette());
        Assert.Equal("Browser view", Focused(layout));   // first again on every open
        await Key("Escape");
        Assert.Empty(layout.FindAll(".palette"));
        Assert.Equal(2, PanesOf(ctx).All.Count);   // Esc opens nothing
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.focusBack");   // the focus goes back where it was
    }

    [Fact(DisplayName = "Ctrl+Alt+Left/Right swaps the tracked pane with its neighbour; a click or Ctrl+Shift+Left/Right moves the yellow dot")]
    public async Task SwapAndTrack()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await Pick(layout, "Chat");
        await Pick(layout, "Browser view");
        Assert.Equal(["browser", "chat", "browser*"], Drawn(layout));

        await layout.InvokeAsync(() => layout.Instance.SwapPane(-1));   // Ctrl+Alt+Left: the tracked pane trades places with its left neighbour, the dot goes with it
        Assert.Equal(["browser", "browser*", "chat"], Drawn(layout));
        await layout.InvokeAsync(() => layout.Instance.SwapPane(-1));
        Assert.Equal(["browser*", "browser", "chat"], Drawn(layout));
        await layout.InvokeAsync(() => layout.Instance.SwapPane(-1));   // at the edge: nothing moves (no wrap, no stacking)
        Assert.Equal(["browser*", "browser", "chat"], Drawn(layout));

        await layout.InvokeAsync(() => layout.Instance.TrackPane(1));   // Ctrl+Shift+Right
        await layout.InvokeAsync(() => layout.Instance.TrackPane(1));
        Assert.Equal(["browser", "browser", "chat*"], Drawn(layout));
        await layout.InvokeAsync(() => layout.Instance.TrackPane(1));   // at the edge
        Assert.Equal(["browser", "browser", "chat*"], Drawn(layout));
        await layout.InvokeAsync(() => layout.FindAll("main.panes > section.pane")[0].PointerDown());   // a click on a pane
        Assert.Equal(["browser*", "browser", "chat"], Drawn(layout));
        Assert.Single(layout.FindAll(".pane-dot"));
    }

    [Fact(DisplayName = "Each chat pane has its own chat: a prompt in one is not in the other")]
    public async Task ChatPanesAreIndependent()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await Pick(layout, "Chat");
        await Pick(layout, "Chat");
        ChatSessions sessions = ctx.Services.GetRequiredService<ChatSessions>();
        Pane[] chats = [.. PanesOf(ctx).All.Where(p => p.IsChat)];
        Assert.Equal(2, chats.Length);
        ChatSession first = sessions.For(chats[0]), second = sessions.For(chats[1]);
        Assert.NotSame(first, second);
        Assert.Same(first, sessions.For(chats[0]));   // the pane keeps its chat

        await first.SendAsync("only in the first pane", repo.Path).WaitAsync(Wait);
        layout.WaitForAssertion(() => Assert.Contains("only in the first pane", layout.FindAll("main.panes > section.pane")[1].TextContent), Wait);
        Assert.DoesNotContain("only in the first pane", layout.FindAll("main.panes > section.pane")[2].TextContent);
        Assert.Empty(second.Turns);

        // a closed chat pane gives its chat up; a new one starts empty
        await layout.InvokeAsync(() => layout.Instance.ClosePane());   // the tracked one: the second chat
        Assert.Single(PanesOf(ctx).All, p => p.IsChat);
        Assert.Same(first, sessions.For(chats[0]));
    }

    [Fact(DisplayName = "The pane layout (kinds, order, widths) is saved in the user settings and restored at start")]
    public async Task LayoutIsSavedAndRestored()
    {
        await using FakeAcpAgent agent = new("reply");
        await using (ChatSession chat = new(agent, store: store))
        await using (BunitContext ctx = NewContext(agent, chat))
        {
            IRenderedComponent<MainLayout> layout = Layout(ctx);
            await Pick(layout, "Chat");
            await Pick(layout, "Browser view");
            await layout.InvokeAsync(() => layout.Instance.SwapPane(-1));   // browser, browser, chat
            await layout.InvokeAsync(() => layout.Instance.PaneWidthsChanged([300, 500, 400]));   // a drag of a splitter ended (app.js)
            Assert.Contains("--cols:", layout.Find("main.panes").GetAttribute("style"));
            SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
            Assert.Equal(["browser", "browser", "chat"], settings.Current.PaneLayout!.Select(p => p.Kind));
            Assert.Equal([300d, 500d, 400d], settings.Current.PaneLayout!.Select(p => p.Width ?? 0));
            settings.Flush();
        }

        await using ChatSession again = new(agent, store: store);
        await using BunitContext next = NewContext(agent, again);
        IRenderedComponent<MainLayout> restored = Layout(next);
        Assert.Equal(["browser*", "browser", "chat"], Drawn(restored));   // the first pane follows the window's address and is the tracked one
        string style = restored.Find("main.panes").GetAttribute("style") ?? "";
        Assert.Contains("300.0fr", style);
        Assert.Contains("500.0fr", style);
        Assert.Contains("400.0fr", style);
    }

    /// <summary>#wi267: the layout menu's pick (Board, List, Calendar) in the tracked pane.</summary>
    private static async Task ChooseView(IRenderedComponent<MainLayout> layout, string view)
    {
        await layout.InvokeAsync(() => layout.Find("button[aria-label=Layout]").Click());
        await layout.InvokeAsync(() => layout.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == view).Click());
    }

    private static string[] Views(BunitContext ctx) => [.. PanesOf(ctx).All.Select(p => p.Options?.View ?? "(no options)")];

    /// <summary>The window on the board with the layout's menu: one pane, then a second one opened from the palette (the tracked one).</summary>
    private static async Task<IRenderedComponent<MainLayout>> OnTheBoard(BunitContext ctx)
    {
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("");
        return layout;
    }

    [Fact(DisplayName = "Each pane keeps its own board view: Calendar in one and List in another leave each other as they were")]
    public async Task EachPaneKeepsItsOwnView()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = await OnTheBoard(ctx);

        await ChooseView(layout, "Calendar");
        Assert.Equal(["calendar"], Views(ctx));
        await Pick(layout, "Browser view");
        Assert.Equal(["calendar", "board"], Views(ctx));   // the new browser view opens on the board, not on the other pane's view
        await ChooseView(layout, "List");   // in the new pane, which is tracked
        Assert.Equal(["calendar", "list"], Views(ctx));   // the first pane stays on the calendar
        layout.WaitForAssertion(() => Assert.NotEmpty(layout.FindAll("section.pane[data-pane='1'] .rm-grid")), Wait);
        Assert.Empty(layout.FindAll("section.pane[data-pane='2'] .rm-grid"));

        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));
        await ChooseView(layout, "Board");
        Assert.Equal(["board", "list"], Views(ctx));   // the second pane stays on the list
        Assert.Equal("Board", layout.Find("button[aria-label=Layout] .nav-l").ChildNodes[0].TextContent.Trim());   // its text; the key follows it (#wi284)
        await layout.InvokeAsync(() => layout.Instance.TrackPane(1));
        Assert.Equal("List", layout.Find("button[aria-label=Layout] .nav-l").ChildNodes[0].TextContent.Trim());   // the menu shows the tracked pane's view
    }

    [Fact(DisplayName = "A new browser view opens on the board, whatever view the tracked pane shows")]
    public async Task ANewBrowserViewOpensOnTheBoard()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = await OnTheBoard(ctx);

        await ChooseView(layout, "Calendar");
        await Pick(layout, "Browser view");
        Assert.Equal("board", PanesOf(ctx).Active.Options?.View);
        Assert.Equal("Board", layout.Find("button[aria-label=Layout] .nav-l").ChildNodes[0].TextContent.Trim());   // its text; the key follows it (#wi284)
    }

    [Fact(DisplayName = "A new browser view opens on the board even when the tracked pane has no options of its own yet")]
    public void ANewBrowserViewOpensOnTheBoardWithoutTrackedOptions()
    {
        string root = repo.Path;
        SettingsStore settings = new(SettingsFile);
        settings.SaveBoard(root, new BoardOptions { View = "calendar" });   // the repository's saved view
        Panes panes = new();
        Assert.Null(panes.Active.Options);   // the tracked pane has read no options yet (a restart while it shows a work item)

        Pane added = panes.OpenBrowser(settings.Board(root), root);

        Assert.Equal("calendar", settings.Board(root).View);   // the repository keeps its view
        Assert.Equal("board", settings.Board(root, added).View);
    }

    [Fact(DisplayName = "The view of each pane is saved with the pane layout and restored at start")]
    public async Task EachPanesViewSurvivesARestart()
    {
        await using FakeAcpAgent agent = new("reply");
        await using (ChatSession chat = new(agent, store: store))
        await using (BunitContext ctx = NewContext(agent, chat))
        {
            IRenderedComponent<MainLayout> layout = await OnTheBoard(ctx);
            await ChooseView(layout, "Calendar");
            await Pick(layout, "Browser view");
            await ChooseView(layout, "List");
            SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
            Assert.Equal(["calendar", "list"], settings.Current.PaneLayout!.Select(p => p.Options?.View));
            settings.Flush();
        }

        await using ChatSession again = new(agent, store: store);
        await using BunitContext next = NewContext(agent, again);
        Layout(next);
        Assert.Equal(["calendar", "list"], Views(next));
    }

    // ── #wi267 1.2: every board option belongs to the pane, not only the view ──

    /// <summary>The layout menu's Organise and Filters sections drawn open, then a dropdown's pick (columns, rows, ...) in the tracked pane.</summary>
    private static async Task PickOption(IRenderedComponent<MainLayout> layout, string dropdown, string option)
    {
        await layout.InvokeAsync(() => layout.Find($"button[aria-label='{dropdown}']").Click());   // a dropdown is a Menu (#wi215 1.41): its options are the menu items of the list it opened
        await layout.InvokeAsync(() => layout.FindAll($".menu-pop[aria-label='{dropdown}'] [role=menuitem]").Single(i => i.TextContent.Trim() == option).Click());
    }

    /// <summary>The "filter by category" menu's pick of a category, in the tracked pane.</summary>
    private static async Task AddCategoryFilter(IRenderedComponent<MainLayout> layout, string category)
    {
        await layout.InvokeAsync(() => layout.Find("[data-filter=category] .menu-activator").Click());
        await layout.InvokeAsync(() => layout.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == category).Click());
    }

    private static async Task<IRenderedComponent<MainLayout>> WithOptionsOpen(BunitContext ctx)
    {
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.ToggleMenuSection("organise");   // the sections start folded
        settings.ToggleMenuSection("filters");
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);   // the options are in the expanded menu
        return await OnTheBoard(ctx);
    }

    [Fact(DisplayName = "Each pane keeps its own board options: a grouping and a filter changed in one leave the other as it was")]
    public async Task EachPaneKeepsItsOwnOptions()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = await WithOptionsOpen(ctx);
        await Pick(layout, "Browser view");   // a second pane, tracked, that starts as a copy of the first

        await PickOption(layout, "columns", "feature");
        await AddCategoryFilter(layout, "status");
        IReadOnlyList<Pane> panes = PanesOf(ctx).All;
        Assert.Equal("feature", panes[1].Options!.GroupBy);
        Assert.True(panes[1].Options!.Categories?.ContainsKey("status"));
        Assert.Equal("status", panes[0].Options!.GroupBy);   // the first pane stays as it was
        Assert.Null(panes[0].Options!.Categories);

        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        Assert.Equal("feature", settings.Board(ctx.Services.GetRequiredService<Workspace>().Root!).GroupBy);   // the repository keeps the last used, the seed of a new pane
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));
        Assert.Contains("status", layout.Find("[aria-label=columns]").TextContent);   // the menu shows the tracked pane's own
        Assert.Empty(layout.FindAll("[data-cat=status]"));
    }

    [Fact(DisplayName = "The options of each pane are saved with the pane layout and restored at start")]
    public async Task EachPanesOptionsSurviveARestart()
    {
        await using FakeAcpAgent agent = new("reply");
        await using (ChatSession chat = new(agent, store: store))
        await using (BunitContext ctx = NewContext(agent, chat))
        {
            IRenderedComponent<MainLayout> layout = await WithOptionsOpen(ctx);
            await PickOption(layout, "columns", "label");
            await Pick(layout, "Browser view");
            await PickOption(layout, "columns", "priority");
            await AddCategoryFilter(layout, "status");
            ctx.Services.GetRequiredService<SettingsStore>().Flush();
        }

        await using ChatSession again = new(agent, store: store);
        await using BunitContext next = NewContext(agent, again);
        Layout(next);
        IReadOnlyList<Pane> panes = PanesOf(next).All;
        Assert.Equal(["label", "priority"], panes.Select(p => p.Options!.GroupBy));
        Assert.Null(panes[0].Options!.Categories);
        Assert.True(panes[1].Options!.Categories?.ContainsKey("status"));
    }

    [Fact(DisplayName = "A split pane copies the tracked pane's options; a new browser view copies them but opens on the board")]
    public async Task SplitAndBrowserViewCopyTheOptions()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = await WithOptionsOpen(ctx);
        await ChooseView(layout, "Calendar");
        await PickOption(layout, "columns", "label");
        BoardOptions first = PanesOf(ctx).Active.Options!;
        Assert.Equal(("label", "calendar"), (first.GroupBy, first.View));

        Pane split = await layout.InvokeAsync(() => PanesOf(ctx).Split());
        Assert.Equal(("label", "calendar"), (split.Options!.GroupBy, split.Options.View));   // the same page: the same options, the calendar included
        Assert.Equal(first, split.Options);

        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));
        await Pick(layout, "Browser view");
        Pane browser = PanesOf(ctx).Active;
        Assert.Equal(("label", "board"), (browser.Options!.GroupBy, browser.Options.View));   // grouped by label as the tracked pane, but on the board
        Assert.Equal("calendar", PanesOf(ctx).All[0].Options!.View);
    }

    /// <summary>The widths the panes hold now, left to right (0: an equal share), as the layout is saved.</summary>
    private static double[] Widths(BunitContext ctx) => [.. PanesOf(ctx).All.Select(p => p.Width ?? 0)];

    /// <summary>Three panes (browser, browser, chat) with the widths 300, 500, 400 as if dragged; the chat, the last, is tracked.</summary>
    private static async Task<IRenderedComponent<MainLayout>> ThreeSized(BunitContext ctx)
    {
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await Pick(layout, "Browser view");
        await Pick(layout, "Chat");
        await layout.InvokeAsync(() => layout.Instance.PaneWidthsChanged([300, 500, 400]));
        return layout;
    }

    [Fact(DisplayName = "Opening a pane keeps the widths the other panes have")]
    public async Task OpeningKeepsTheOtherWidths()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await Pick(layout, "Browser view");
        await layout.InvokeAsync(() => layout.Instance.PaneWidthsChanged([300, 500]));
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));   // the first is tracked
        await Pick(layout, "Chat");   // a new pane between the two

        Assert.Equal(3, PanesOf(ctx).All.Count);
        Assert.Equal(500, Widths(ctx)[2]);   // the pane that was not the tracked one is as wide as it was
        Assert.Contains("500.0fr", layout.Find("main.panes").GetAttribute("style") ?? "");
    }

    [Fact(DisplayName = "A new pane takes half of the width of the tracked pane it opens beside")]
    public async Task NewPaneTakesHalfOfTheTracked()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = await ThreeSized(ctx);   // 300, 500, 400; the chat tracked
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));   // the second, 500, tracked
        await Pick(layout, "Browser view");

        Assert.Equal([300d, 250d, 250d, 400d], Widths(ctx));   // its 500 is shared by it and the new pane right of it
        Assert.Equal([300d, 250d, 250d, 400d], SettingsWidths(ctx));
    }

    private static double[] SettingsWidths(BunitContext ctx) => [.. ctx.Services.GetRequiredService<SettingsStore>().Current.PaneLayout!.Select(p => p.Width ?? 0)];

    [Fact(DisplayName = "A pane that leaves the screen keeps its last width in the layout and gets it back when shown again")]
    public async Task HiddenPaneKeepsItsWidth()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = await ThreeSized(ctx);   // 300, 500, 400; the chat tracked

        await layout.InvokeAsync(() => layout.Instance.FitChanged(2));   // only two fit: the first goes to the tab strip
        Assert.Equal(2, layout.FindAll("main.panes > section.pane").Count);
        await layout.InvokeAsync(() => layout.Instance.PaneWidthsChanged([450, 450]));   // a drag of the two shown
        Assert.Equal([300d, 450d, 450d], Widths(ctx));   // the hidden one is not forgotten
        Assert.Equal([300d, 450d, 450d], SettingsWidths(ctx));

        await Pick(layout, "Browser view");   // a pane opened while the first is in the tab strip does not reset it
        Assert.Equal([300d, 450d, 225d, 225d], Widths(ctx));

        await layout.InvokeAsync(() => layout.Instance.FitChanged(4));
        Assert.Equal(4, layout.FindAll("main.panes > section.pane").Count);
        string style = layout.Find("main.panes").GetAttribute("style") ?? "";
        Assert.Contains("300.0fr", style);   // back with the width it had
    }

    [Fact(DisplayName = "Closing a pane gives its width to its left neighbour")]
    public async Task ClosingGivesTheWidthToTheLeftNeighbour()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = await ThreeSized(ctx);   // 300, 500, 400; the chat tracked
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));   // the middle one
        await layout.InvokeAsync(() => layout.Instance.ClosePane());

        Assert.Equal(2, PanesOf(ctx).All.Count);
        Assert.Equal([800d, 400d], Widths(ctx));   // 300 + 500 to the left neighbour
    }

    [Fact(DisplayName = "With a chat pane tracked the side menu has its Chat filters and Chats sections; a click on the pane's prompt strip opens only the prompts browser over the pane")]
    public async Task ChatSectionsInTheMenuPromptsOverThePane()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await layout.InvokeAsync(() => ui.ToggleMenuExpanded());
        layout.WaitForAssertion(() => Assert.NotEmpty(layout.FindAll("nav.side.expanded")), Wait);
        Assert.Empty(layout.FindAll(".nav-sec-h[data-sec=chat-filters]"));   // a browser view tracked: no chat sections

        await Pick(layout, "Chat");
        layout.WaitForAssertion(() =>
        {
            Assert.NotNull(layout.Find("nav.side .nav-sec-h[data-sec=chat-filters]"));
            Assert.NotNull(layout.Find("nav.side .nav-sec-h[data-sec=chats]"));
        }, Wait);
        Assert.Empty(layout.FindAll(".nav-sec-h[data-sec=prompts]"));   // the prompts list is not in the menu
        Assert.Empty(layout.FindAll("section.pane .strip-open"));       // no three-dots button
        Assert.Empty(layout.FindAll("section.pane .chat-overlay"));

        // the sections open (folded at first, as every section) and act on the tracked pane's chat
        await layout.InvokeAsync(() => layout.Find("nav.side .nav-sec-h[data-sec=chat-filters]").Click());
        await layout.InvokeAsync(() => layout.Find("nav.side .nav-sec-h[data-sec=chats]").Click());
        layout.WaitForAssertion(() =>
        {
            Assert.NotNull(layout.Find("nav.side #sec-chat-filters-body .ov-kinds"));
            Assert.NotNull(layout.Find("nav.side #sec-chat-filters-body input.ov-search"));
            Assert.NotNull(layout.Find("nav.side #sec-chats-body button.ov-new"));
            Assert.NotNull(layout.Find("nav.side #sec-chats-body .ov-chats"));
        }, Wait);
        ChatSession tracked = ctx.Services.GetRequiredService<ChatSessions>().For(ui.Panes.Active);
        await layout.InvokeAsync(() => layout.FindAll("nav.side .ov-kinds button").Single(b => System.Text.RegularExpressions.Regex.Replace(b.TextContent, @"\[[a-z]+\]$", "").Trim() == "replies").Click());
        Assert.Contains("reply", tracked.Finder.Shown);

        // a click on the strip opens the prompts browser over the pane, and only it
        await layout.InvokeAsync(() => layout.Find("section.pane .prompt-strip").Click());
        layout.WaitForAssertion(() => Assert.NotNull(layout.Find("section.pane .chat-overlay .ov-prompts")), Wait);
        Assert.Empty(layout.FindAll(".chat-overlay .ov-kinds, .chat-overlay .ov-search, .chat-overlay .ov-chats, .chat-overlay .ov-new"));
        Assert.Empty(layout.FindAll("nav.side .chat-overlay"));

        // a browser view tracked again: the chat sections go
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));
        layout.WaitForAssertion(() => Assert.Empty(layout.FindAll(".nav-sec-h[data-sec=chat-filters], .nav-sec-h[data-sec=chats]")), Wait);
    }

    [Fact(DisplayName = "The chat sections of the side menu are not drawn again when the tracked chat's agent session opens, and a filter button found before still works")]
    public async Task ChatSectionsIgnoreTheAgentOpening()
    {
        await using FakeAcpAgent agent = new("reply") { StartHold = new(TaskCreationOptions.RunContinuationsAsynchronously) };   // the chat pane opens its agent session ahead: held until the sections are drawn
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.ToggleMenuSection("chat-filters");
        settings.ToggleMenuSection("chats");
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await layout.InvokeAsync(() => ui.ToggleMenuExpanded());
        await Pick(layout, "Chat");
        layout.WaitForAssertion(() => { Assert.NotNull(layout.Find("nav.side .ov-kinds")); Assert.NotNull(layout.Find("nav.side .ov-chats")); }, Wait);
        Assert.Same(chat, ctx.Services.GetRequiredService<ChatSessions>().For(ui.Panes.Active));
        IRenderedComponent<TaskManager.Components.Chat.ChatFilters> filters = layout.FindComponents<TaskManager.Components.Chat.ChatFilters>().Single();
        IRenderedComponent<TaskManager.Components.Chat.ChatList> chats = layout.FindComponents<TaskManager.Components.Chat.ChatList>().Single();
        (int filtersDrawn, int chatsDrawn, AngleSharp.Dom.IElement replies) = await layout.InvokeAsync(() =>
            (filters.RenderCount, chats.RenderCount, layout.FindAll("nav.side .ov-kinds button").Single(b => System.Text.RegularExpressions.Regex.Replace(b.TextContent, @"\[[a-z]+\]$", "").Trim() == "replies")));

        TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.Changed += () => { if (chat.AgentLine is null && agent.Received.Any(m => (string?)m["method"] == "session/new")) opened.TrySetResult(); };
        agent.StartHold!.SetResult();   // the session opens: the chat says so (the bar's line), its prompts stay as they were
        await opened.Task.WaitAsync(Wait);
        await layout.InvokeAsync(() => { });   // what the chat's news posted to the window has run

        Assert.Equal(filtersDrawn, filters.RenderCount);
        Assert.Equal(chatsDrawn, chats.RenderCount);
        await layout.InvokeAsync(() => replies.Click());   // the button found before the news: its handler is still the drawn one
        Assert.Contains("reply", chat.Finder.Shown);
    }

    [Fact(DisplayName = "Ctrl+Shift+> shows the empty right menu as a drop target and hides it again; it opens no pane")]
    public async Task CtrlShiftGreaterTogglesTheRightMenu()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Assert.Empty(layout.FindAll("nav.side-right"));   // no section on the right: hidden

        await layout.InvokeAsync(() => layout.Instance.ToggleRightMenu());   // Ctrl+Shift+>
        layout.WaitForAssertion(() => Assert.Equal("Drop a section here", layout.Find("nav.side-right .nav-drop-hint").TextContent.Trim()), Wait);
        Assert.Single(PanesOf(ctx).All);   // no chat pane any more
        Assert.Empty(layout.FindAll(".chat"));

        // a section dropped on it goes there, and the menu stays
        await layout.InvokeAsync(() => ui.DragSection("days"));
        await layout.InvokeAsync(() => layout.Find("nav.side-right").Drop());
        Assert.True(ctx.Services.GetRequiredService<SettingsStore>().MenuSectionOnRight("days"));
        layout.WaitForAssertion(() => Assert.NotNull(layout.Find("nav.side-right")), Wait);

        await layout.InvokeAsync(() => layout.Instance.ToggleRightMenu());   // again: hidden
        layout.WaitForAssertion(() => Assert.Empty(layout.FindAll("nav.side-right")), Wait);
        await layout.InvokeAsync(() => layout.Instance.ToggleRightMenu());
        layout.WaitForAssertion(() => Assert.NotNull(layout.Find("nav.side-right")), Wait);
        Assert.Single(PanesOf(ctx).All);
    }

    [Fact(DisplayName = "The chat's Settings label opens the chat settings as a page in a pane beside the tracked one, or goes to it when it is open")]
    public async Task SettingsLabelOpensAPane()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await Pick(layout, "Chat");
        Panes panes = PanesOf(ctx);

        await layout.InvokeAsync(() => layout.Find("section.pane .chat-settings-btn").Click());
        Assert.Equal(["nowhere", Panes.ChatPath, Panes.ChatSettingsPath], panes.All.Select(p => p.Path));   // beside the tracked chat pane, and tracked
        Assert.Equal(Panes.ChatSettingsPath, panes.Active.Path);
        IElement page = layout.Find("main.panes > section.pane.active .chat-settings-page");
        Assert.NotNull(page.QuerySelector(".chat-settings"));   // the chat's settings: connection, sandbox, board tools, retention
        Assert.Empty(layout.FindAll(".chat-settings-pop"));     // no popover any more
        Assert.Empty(layout.FindAll(".menu-backdrop"));

        // already open: the label goes to it, no second one
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));
        Assert.True(panes.Active.IsChat);
        await layout.InvokeAsync(() => layout.Find("section.pane.active .chat-settings-btn").Click());
        Assert.Equal(3, panes.All.Count);
        Assert.Equal(Panes.ChatSettingsPath, panes.Active.Path);
    }
    [Fact(DisplayName = "Arrow keys move the board's selected item only when the board pane itself has the focus, not a control in it or another pane")]
    public void ArrowsMoveTheBoardOnlyFromTheBoardPane()
    {
        foreach (string scenario in new[] { "board", "board-pane", "body-board-active", "single-board" })   // the board's wrapper, its pane, nothing focused with the board pane tracked, one pane
            Assert.True(MovingThroughMenusByKeyboardTests.PressArrowDown(scenario).Board is ["ArrowDown"], scenario);
        foreach (string scenario in new[] { "board-filter", "body-settings-active", "menu" })   // a control in the board pane, nothing focused with another pane tracked, another pane's menu
            Assert.True(MovingThroughMenusByKeyboardTests.PressArrowDown(scenario).Board is [], scenario);
    }

    [Fact(DisplayName = "A click or Tab into a pane focuses it (each pane is focusable), and the yellow dot follows the focus")]
    public async Task APaneTakesTheFocus()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await Pick(layout, "Chat");
        Assert.Equal(["browser", "chat*"], Drawn(layout));
        Assert.All(layout.FindAll("main.panes > section.pane"), p => Assert.Equal("-1", p.GetAttribute("tabindex")));   // a click on its background focuses the pane itself
        await layout.InvokeAsync(() => layout.FindAll("main.panes > section.pane")[0].FocusIn());
        Assert.Equal(["browser*", "chat"], Drawn(layout));
    }

    [Fact(DisplayName = "After swapping two panes and closing the first, Back in the remaining pane shows the board and a new browser view opens on the board")]
    public async Task BackToTheBoardAfterSwapAndClose()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(agent, chat);
        NavigationManager nav = ctx.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("");   // the board
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        string Address() => nav.ToBaseRelativePath(nav.Uri);

        await Pick(layout, "Browser view");   // a second pane, tracked
        Pane first = panes.All[0], second = panes.Active;
        await layout.InvokeAsync(() => panes.Navigate(panes.ItemTarget(second), "item/1"));   // a card on the second pane's board opens the item beside it, in the first pane (BoardPage)
        Assert.Equal("item/1", first.Path);
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));   // a click in the item's pane
        await layout.InvokeAsync(() => layout.Instance.SwapPane(1));   // Ctrl+Alt+Right: the item pane trades places
        Assert.Equal([second, first], panes.All);
        await layout.InvokeAsync(() => layout.Instance.TrackPane(-1));   // the board pane, now the first
        await layout.InvokeAsync(() => layout.Instance.ClosePane());     // Ctrl+W
        Assert.Equal([first], panes.All);
        Assert.Equal("item/1", Address());

        // a new browser view opens on the board, not on the item
        await Pick(layout, "Browser view");
        Assert.Equal("", panes.Active.Path);
        Assert.Equal("", Address());
        await layout.InvokeAsync(() => layout.Instance.ClosePane());
        Assert.Equal("item/1", Address());

        // Back in the remaining pane goes to the board
        IRenderedComponent<TaskManager.Components.Shared.BackButton> back = ctx.Render<TaskManager.Components.Shared.BackButton>();
        await back.InvokeAsync(() => back.Find(".sheet-close").Click());
        Assert.Equal("", Address());
        Assert.Equal("", panes.Active.Path);
    }
}
