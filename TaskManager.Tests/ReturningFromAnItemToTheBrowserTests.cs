using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi289: the panes' small patches. 1.2 (#n1169, decision #n1173): Esc on a work item's page always turns that pane back into the browser, in the layout the pane last showed (list view when the pane was opened
/// from the browser with "Open in new pane"), never into another work item or a chat. 1.1 (#n1164): the feed's strip is fixed at its pane's right edge, so it must follow a pane that moves without resizing
/// (swapped with a neighbour of the same width), or it is left behind as a bar through the middle of the pane that took the place. #wi215 1.45 (#n1162): the feed's rows span the whole pane.
/// </summary>
public sealed class ReturningFromAnItemToTheBrowserTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-esc-item-").FullName;
    private readonly ChatStore store;

    public ReturningFromAnItemToTheBrowserTests() => store = new ChatStore(new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin)) { Secrets = () => [] };

    public void Dispose()
    {
        repo.Dispose();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private BunitContext NewContext(ChatSession chat)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        ctx.Services.AddSingleton(new ChatSessions(chat, () => new ChatSession(new FakeAcpAgent("reply"), store: store)));
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("nowhere");   // the browser panes show "Page not found": no board to draw
        return ctx;
    }

    private static IRenderedComponent<MainLayout> Layout(BunitContext ctx) => ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));

    private static Panes PanesOf(BunitContext ctx) => ctx.Services.GetRequiredService<UiService>().Panes;

    private static string AppFile(params string[] under)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!, "TaskManager", "wwwroot", .. under]));
    }

    [Fact(DisplayName = "Esc on a work item's page that was reached from another item returns the pane to the browser, not to the item it showed before")]
    public async Task EscOnAnItemReachedFromAnotherItemGoesToTheBrowser()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        await layout.InvokeAsync(() => { panes.Navigate(panes.Active, ""); panes.Navigate(panes.Active, "item/1"); panes.Navigate(panes.Active, "item/2"); });

        bool handled = await layout.Instance.BackPane();   // Esc

        Assert.True(handled);
        Assert.Equal("", panes.Active.Path);
        Assert.False(panes.Active.IsChat);
        Assert.False(await layout.Instance.BackPane());   // the browser has nowhere further back: Esc there does nothing to the pane
        Assert.Equal("", panes.Active.Path);
    }

    [Fact(DisplayName = "Esc on a work item's page opened in a pane that showed a chat before returns the pane to the browser, not to the chat")]
    public async Task EscOnAnItemAfterAChatGoesToTheBrowserNotTheChat()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        await layout.InvokeAsync(() => { panes.Navigate(panes.Active, Panes.ChatPath); panes.Navigate(panes.Active, "item/7"); });
        Assert.Equal(Panes.ChatPath, panes.Active.Trail.Last());   // the pane did show a chat before the item

        await layout.Instance.BackPane();

        Assert.Equal("", panes.Active.Path);
        Assert.Equal(Panes.BrowserKind, panes.Active.Kind);
        Assert.Empty(panes.Active.Trail);   // and forgets the way it came: the next Esc does not walk the old history
    }

    [Fact(DisplayName = "Esc on a work item's page returns the pane to the browser layout it last showed, whichever view that was")]
    public async Task EscReturnsToTheViewThePaneLastShowed()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        foreach (string view in new[] { "board", "list", "calendar" })
        {
            Pane pane = panes.Active;
            await layout.InvokeAsync(() =>
            {
                panes.SetOptions(pane, repo.Path, new BoardOptions { View = view });
                panes.Navigate(pane, "");
                panes.Navigate(pane, "item/3");
            });

            await layout.Instance.BackPane();

            Assert.Equal("", pane.Path);
            Assert.Equal(view, pane.Options!.View);   // the pane's own options are untouched: the browser draws the layout it had
        }
    }

    [Fact(DisplayName = "A pane opened on an item from the browser with Open in new pane returns to the browser in list view on Esc, and the pane it came from keeps its own view")]
    public async Task OpenInNewPaneThenEscShowsTheList()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        Pane source = panes.Active;
        BoardOptions boardView = new() { View = "board" };
        panes.SetOptions(source, repo.Path, boardView);

        Pane opened = await layout.InvokeAsync(() => panes.OpenItemFromBrowser("item/5", source.Options, repo.Path));   // what BoardPage's "Open in new pane" does
        Assert.Equal([source, opened], panes.All);
        Assert.Equal("item/5", opened.Path);

        await layout.Instance.BackPane();

        Assert.Equal("", opened.Path);
        Assert.Equal("list", opened.Options!.View);
        Assert.Equal("board", source.Options!.View);
        Assert.Equal(Panes.ListView, opened.Options.View);
    }

    [Fact(DisplayName = "Esc on a work item's page opened as a thread of the feed returns the pane to the browser too")]
    public async Task EscOnAThreadPaneGoesToTheBrowser()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        Pane thread = await layout.InvokeAsync(() => panes.OpenThread(4, "chat-1"));
        Assert.Equal("chat-1", thread.Thread);

        await layout.Instance.BackPane();

        Assert.Equal("", thread.Path);
        Assert.Null(thread.Thread);
    }

    [Fact(DisplayName = "Esc in a chat pane leaves the pane as it is and does not fall back on the window's history")]
    public async Task EscInAChatPaneStaysInTheChat()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        await layout.InvokeAsync(() => panes.Open(Panes.ChatPath));
        Pane chatPane = panes.Active;
        Assert.True(chatPane.IsChat);

        bool handled = await layout.Instance.BackPane();

        Assert.True(handled);   // true: the script does not call history.back, which would turn the chat pane into another page
        Assert.Equal(Panes.ChatPath, chatPane.Path);
    }

    [Fact(DisplayName = "Esc on a page that is not a work item's still goes back to the page the pane showed before")]
    public async Task EscOnOtherPagesStillWalksBack()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        Panes panes = PanesOf(ctx);
        await layout.InvokeAsync(() => { panes.Navigate(panes.Active, ""); panes.Navigate(panes.Active, "settings"); });

        await layout.Instance.BackPane();

        Assert.Equal("", panes.Active.Path);
    }

    [Fact(DisplayName = "The back button of a work item's page says it returns to the board, while the other pages' says it goes to the previous page")]
    public async Task TheItemPagesBackButtonSaysItReturnsToTheBoard()
    {
        int item = repo.CreateItem("Back hint");
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{item}");

        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        page.WaitForElement(".head .sheet-close", Wait);
        Assert.Equal("Back to the board (Esc)", page.Find(".head .sheet-close").GetAttribute("data-hint"));

        IRenderedComponent<TaskManager.Components.Shared.BackButton> other = ctx.Render<TaskManager.Components.Shared.BackButton>();
        Assert.Equal("Back to the previous page (Esc)", other.Find(".sheet-close").GetAttribute("data-hint"));
    }

    [Fact(DisplayName = "The feed's strip is placed again when its pane moves without changing size, so it is never left in the middle of the pane that took the place")]
    public void TheFeedStripFollowsAPaneThatMoves()
    {
        string js = AppFile("js", "chat.js");
        int start = js.IndexOf("function feedStrip(", StringComparison.Ordinal);
        Assert.True(start > 0);
        string body = js[start..js.IndexOf("function feedJump(", start, StringComparison.Ordinal)];
        // besides the pane's own scroll, size and content, the row of panes it sits in is watched: a swap moves the pane (and every strip) without any of the former changing
        Assert.Matches(@"host\.parentElement[\s\S]*new MutationObserver\(f\.update\)[\s\S]*observe\(host\.parentElement,\s*\{[^}]*childList:\s*true", body);
        Assert.Contains("f.po?.disconnect()", body);   // and let go with the strip
        string css = AppFile("css", "chat.css");
        Assert.Matches(@"\.feed-strip\s*\{[^}]*position:\s*fixed", css);   // (the reason: the strip is fixed, placed by the script)
    }

    [Fact(DisplayName = "The feed's rows span the whole width of the pane: the worklog has no maximum width")]
    public void TheWorklogSpansThePane()
    {
        string css = AppFile("css", "app.css");
        System.Text.RegularExpressions.Match rule = System.Text.RegularExpressions.Regex.Match(css, @"\.worklog\s*\{([^}]*)\}");
        Assert.True(rule.Success);
        Assert.DoesNotContain("max-width", rule.Groups[1].Value);
    }
}
