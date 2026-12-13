using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// #wi278 2.1 (n1077, decision n1082, owner 8 Dec): the board never leaves out an empty column or row by itself, and the side menu has no "show empty" switch; only the
/// columns the owner hides go, to the Hidden section. 2.4: a column can be collapsed to a narrow strip with its name and count that still takes drops, saved with the view options.
/// </summary>
public sealed class ShowingEmptyAndCollapsedColumnsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-emptycols-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static readonly BoardOptions Plain = new(GroupBy: "status", Swimlane: BoardModel.NoSwimlane, ColorBy: BoardModel.NoSwimlane);

    /// <summary>One item in Backlog, the settings file written before the app reads it (<paramref name="patch"/> edits its text), the board's project opened; the item's id.</summary>
    private int Open(BunitContext ctx, BoardOptions options, Func<string, string>? patch = null)
    {
        int id = repo.CreateItem("Lonely");
        SettingsStore before = new(settingsFile);
        before.SaveBoard(repo.Path, options);
        before.Flush();
        if (patch is not null) File.WriteAllText(settingsFile, patch(File.ReadAllText(settingsFile)));
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return id;
    }

    private static List<string> Headers(IRenderedComponent<BoardPage> board) => [.. board.FindAll(".col-h h3").Select(h => h.TextContent.Trim())];

    private static IElement Column(IRenderedComponent<BoardPage> board, string key) => board.Find($"section.col[data-key='{key}']");

    private static async Task Pick(IRenderedComponent<BoardPage> board, string column, string choice)
    {
        await board.InvokeAsync(() => board.FindAll(".col-h").First(h => h.QuerySelector("h3")!.TextContent.Trim() == column).DoubleClick());
        board.WaitForElement("[role=menu]", Wait);
        await board.InvokeAsync(() => board.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == choice).Click());
    }

    [Fact(DisplayName = "An empty column is drawn on the board without any option, and the side menu has no show empty switch")]
    public async Task EmptyColumnsAreDrawn()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain);
        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        IRenderedComponent<SideNavOptions> menu = ctx.Render<SideNavOptions>(p => p.Add(c => c.ListView, "board"));
        board.WaitForElement($".card[data-id='{id}']", Wait);

        Assert.Contains("Backlog", Headers(board));
        Assert.Contains("In Progress", Headers(board));   // no card in it, still drawn
        Assert.NotEmpty(menu.FindAll("[data-opt=compact]"));
        Assert.Empty(menu.FindAll("[data-opt=empty]"));
        Assert.DoesNotContain("show empty", menu.Markup);
    }

    [Fact(DisplayName = "A show empty off saved by an older version does not hide the empty columns, and a column the user hides stays hidden")]
    public async Task OldSavedShowEmptyIsIgnored()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain with { Hidden = ["status:Completed"] },
            json =>
            {
                string old = json.Replace("\"Compact\": false,", "\"Compact\": false, \"ShowEmpty\": false,");   // as an older version wrote it, its default then
                Assert.Contains("\"ShowEmpty\": false", old);
                return old;
            });
        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        board.WaitForElement($".card[data-id='{id}']", Wait);

        Assert.Contains("In Progress", Headers(board));
        Assert.DoesNotContain("Completed", Headers(board));
    }

    [Fact(DisplayName = "Collapse column draws the column as a narrow strip with its name and count and none of its cards, saved with the view options, and Expand column brings the cards back")]
    public async Task CollapsingAColumn()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        string root = ctx.Services.GetRequiredService<Workspace>().Root!;
        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        board.WaitForElement($".card[data-id='{id}']", Wait);

        await Pick(board, "Backlog", "Collapse column");

        board.WaitForAssertion(() => Assert.Contains("shut", Column(board, "Backlog").ClassList), Wait);
        IElement strip = Column(board, "Backlog");
        Assert.Equal("Backlog", strip.QuerySelector(".col-h h3")!.TextContent.Trim());
        Assert.Equal("1", strip.QuerySelector(".col-h .count")!.TextContent.Trim());
        Assert.Empty(board.FindAll($".card[data-id='{id}']"));
        Assert.Equal(["status:Backlog"], settings.Board(root).Collapsed!);
        Assert.Contains("Backlog", Headers(board));   // collapsed, not hidden
        Assert.Null(settings.Board(root).Hidden);

        await Pick(board, "Backlog", "Expand column");

        board.WaitForElement($".card[data-id='{id}']", Wait);
        Assert.DoesNotContain("shut", Column(board, "Backlog").ClassList);
        Assert.Null(settings.Board(root).Collapsed);
    }

    [Fact(DisplayName = "A card dropped on a collapsed column moves into it and is not drawn there")]
    public async Task DroppingOnACollapsedColumn()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain with { Collapsed = ["status:In Progress"] });
        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        board.WaitForElement($".card[data-id='{id}']", Wait);
        Assert.Contains("shut", Column(board, "In Progress").ClassList);

        await board.InvokeAsync(() => board.Find($".card[data-id='{id}']").DragStart());
        await board.InvokeAsync(() => Column(board, "In Progress").Drop());

        board.WaitForAssertion(() =>
        {
            using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal("In Progress", WorkItemsApi.Get(id)!.Status);
        }, Wait);
        board.WaitForAssertion(() => Assert.Empty(board.FindAll($".card[data-id='{id}']")), Wait);
        board.WaitForAssertion(() => Assert.Equal("1", Column(board, "In Progress").QuerySelector(".col-h .count")!.TextContent.Trim()), Wait);
    }

    // ── #wi278 (owner, 8 Dec): the board, the list and the calendar are one browser with the same logic: a group collapses as a column does ──

    private static readonly BoardOptions List = Plain with { View = "list", ListGroupBy = "status", ListSwimlane = BoardModel.NoSwimlane };

    private static async Task PickInMenu(IRenderedComponent<BoardPage> page, IElement activator, string choice)
    {
        await page.InvokeAsync(() => activator.Click());
        page.WaitForElement("[role=menu]", Wait);
        await page.InvokeAsync(() => page.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == choice).Click());
    }

    private static IElement ListGroup(IRenderedComponent<BoardPage> page, string column) => page.Find($"[data-group='{column}']");

    [Fact(DisplayName = "Collapse group in a list group's menu leaves the group's heading and count and none of its rows, saved under the board column's key, and Expand group opens it again")]
    public async Task CollapsingAListGroup()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, List);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        string root = ctx.Services.GetRequiredService<Workspace>().Root!;
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement($"tr[data-id='{id}']", Wait);
        Assert.NotEmpty(page.FindAll("[data-group='In Progress']"));   // the empty group is drawn too

        await PickInMenu(page, page.Find("[aria-label='Group options for Backlog']"), "Collapse group");

        page.WaitForAssertion(() => Assert.Empty(page.FindAll($"tr[data-id='{id}']")), Wait);
        Assert.Contains("Backlog", ListGroup(page, "Backlog").TextContent);
        Assert.Equal("1", ListGroup(page, "Backlog").QuerySelector(".count")!.TextContent.Trim());
        Assert.Equal(["status:Backlog"], settings.Board(root).Collapsed!);

        await PickInMenu(page, page.Find("[aria-label='Group options for Backlog']"), "Expand group");

        page.WaitForElement($"tr[data-id='{id}']", Wait);
        Assert.Null(settings.Board(root).Collapsed);
    }

    [Fact(DisplayName = "A row dropped on a collapsed list group moves into it and is not drawn there")]
    public async Task DroppingOnACollapsedListGroup()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, List with { Collapsed = ["status:In Progress"] });
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement($"tr[data-id='{id}']", Wait);

        await page.InvokeAsync(() => page.Find($"tr[data-id='{id}']").DragStart());
        await page.InvokeAsync(() => ListGroup(page, "In Progress").Drop());

        page.WaitForAssertion(() =>
        {
            using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal("In Progress", WorkItemsApi.Get(id)!.Status);
        }, Wait);
        page.WaitForAssertion(() => Assert.Empty(page.FindAll($"tr[data-id='{id}']")), Wait);
        page.WaitForAssertion(() => Assert.Equal("1", ListGroup(page, "In Progress").QuerySelector(".count")!.TextContent.Trim()), Wait);
    }

    [Fact(DisplayName = "Collapse group in a calendar group's menu leaves the group's name and count and none of its items, saved under the board column's key, and its chevron expands it again")]
    public async Task CollapsingACalendarGroup()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain with { View = "calendar" });
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        string root = ctx.Services.GetRequiredService<Workspace>().Root!;
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement(".rm-lrow.rm-row", Wait);
        IElement Group(string name) => page.FindAll(".rm-group").First(g => g.QuerySelector(".rm-gname")!.TextContent.Trim() == name);
        Assert.Equal("0", Group("In Progress").QuerySelector(".rm-count")!.TextContent.Trim());   // the empty group is drawn too

        await PickInMenu(page, Group("Backlog").QuerySelector(".rm-gbtn")!, "Collapse group");

        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".rm-lrow.rm-row")), Wait);
        Assert.Equal("1", Group("Backlog").QuerySelector(".rm-count")!.TextContent.Trim());
        Assert.Equal("false", Group("Backlog").QuerySelector(".rm-chev")!.GetAttribute("aria-expanded"));
        Assert.Equal(["status:Backlog"], settings.Board(root).Collapsed!);

        await page.InvokeAsync(() => Group("Backlog").QuerySelector(".rm-chev")!.Click());

        page.WaitForElement(".rm-lrow.rm-row", Wait);
        Assert.Null(settings.Board(root).Collapsed);
    }

    [Fact(DisplayName = "The calendar with rows draws the empty rows and the empty columns inside them, as the board does")]
    public async Task CalendarEmptyRowsAreDrawn()
    {
        await using BunitContext ctx = new();
        Open(ctx, Plain with { View = "calendar", Swimlane = "priority" });
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement(".rm-lrow.rm-row", Wait);

        Assert.Equal(2, page.FindAll(".rm-group").Count);   // high and low, one of them empty
        Assert.Contains("In Progress", page.FindAll(".rm-subgroup .rm-sname").Select(s => s.TextContent.Trim()));
    }
}
