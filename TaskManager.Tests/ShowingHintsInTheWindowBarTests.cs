using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Notes;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Helpers;
using Theme = TaskManager.Helpers.Theme;
using Themes = TaskManager.Helpers.Themes;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// #wi255 1.18: no tooltips. A control's hint is its <c>data-hint</c> attribute, which app.js writes into the hints footer (#wi266; the window bar's slot before) on hover and keyboard focus (one delegated
/// listener; that part is JS and not unit-testable). Every page the panes can show is drawn here with a demo repo and must carry no <c>title</c> attribute at all.
/// </summary>
public sealed class ShowingHintsInTheWindowBarTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-hints-").FullName;
    private readonly ChatStore store;

    public ShowingHintsInTheWindowBarTests() => store = new ChatStore(new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin)) { Secrets = () => [] };

    public void Dispose()
    {
        repo.Dispose();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private BunitContext NewContext(ChatSession chat, bool detached = false, IWindowChrome? window = null, TimeProvider? clock = null)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        if (clock is not null) ctx.Services.AddSingleton(clock);
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        if (detached) ctx.Services.AddSingleton(new AppMode { Detached = true });
        if (window is not null) ctx.Services.AddSingleton(window);
        ctx.Services.AddSingleton(new ChatSessions(chat, () => new ChatSession(new FakeAcpAgent("reply"), store: store)));
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("nowhere");
        return ctx;
    }

    private static string Offenders(IRenderedComponent<MainLayout> layout) =>
        string.Join("\n", layout.FindAll("[title]").Select(e => $"<{e.LocalName} class=\"{e.ClassName}\" title=\"{e.GetAttribute("title")}\">"));

    /// <summary>The elements with a title. Radzen's filter buttons (Clear, Apply) write their own, which no parameter turns off: app.js makes it a hint on the first hover.</summary>
    private static IEnumerable<IElement> Titled(IRenderedComponent<MainLayout> layout) => layout.FindAll("[title]").Where(e => !e.Matches(".rz-clear-filter, .rz-apply-filter"));

    [Fact(DisplayName = "No page carries a title attribute: the board in its four views, an item, a note, the settings, a chat and the chat settings use data-hint")]
    public async Task NoPageHasATitle()
    {
        int item = repo.CreateItem("A hinted item");
        int note;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.True(WorkItemsApi.AddSubtask(item, "a step").Success);
            Assert.True(WorkItemsApi.SetDates(item, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 9)).Success);
            (bool ok, string message, int id) = NotesApi.Create(item, "me", new DateTime(2026, 12, 3, 9, 0, 0));
            Assert.True(ok, message);
            note = id;
        }
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        FakeClock clock = new();   // the pages' coalescing windows end when the test says
        await using BunitContext ctx = NewContext(chat, clock: clock);
        IRenderedComponent<MainLayout> layout = ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));
        Panes panes = ctx.Services.GetRequiredService<UiService>().Panes;

        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        (string Path, string? View, string Drawn)[] pages = [("", "board", ".col-h[data-hint]"), ("", "list", ".row-title[data-hint]"), ("", "calendar", ".rm-grid"), ("", "analytics", ".an-chart"),
            ($"item/{item}", null, ".split-btn[data-hint]"), ($"note/{note}", null, ".note-grid"), ("settings", null, ".open-current-log[data-hint]"),
            (Panes.ChatPath, null, ".prompt-strip[data-hint]"), (Panes.ChatSettingsPath, null, ".chat-set-name[data-hint]")];
        foreach ((string path, string? view, string drawn) in pages)
        {
            if (view is not null) settings.SaveBoard(repo.Path, settings.Board(repo.Path) with { View = view });
            Pane pane = await layout.InvokeAsync(() => panes.Open(path));
            layout.WaitForAssertion(() => Assert.NotEmpty(layout.FindAll(drawn)), Wait);   // the page is drawn, its hints as data-hint
            await Quiet.WritersAsync();
            clock.Advance(TimeSpan.FromSeconds(1));   // the page's later renders (a board fills its columns after loading): its coalescing window ends
            await layout.InvokeAsync(() => { });
            layout.WaitForAssertion(() => Assert.True(!Titled(layout).Any(), $"'{path}' has title attributes:\n{Offenders(layout)}"), Wait);
            await layout.InvokeAsync(() => panes.Close(pane));
        }
    }

    // #wi266: the bar itself is gone (HidingTheWindowBarTests): the window buttons float in the corner, the hints are in a footer.

    [Fact(DisplayName = "The bar reports its window buttons' rectangles to the window in device pixels, once per layout, so the window can answer the system's hit test over them")]
    public async Task TheBarReportsTheButtonRectangles()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        FakeWindowChrome window = new();
        await using BunitContext ctx = NewContext(chat, window: window);
        IRenderedComponent<MainLayout> layout = ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));
        layout.WaitForAssertion(() => Assert.Single(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.watchWindowBar"), Wait);   // app.js measures .win-btn and calls back

        // app.js: getBoundingClientRect of minimise, maximise, close in CSS px, and devicePixelRatio (150 %)
        await layout.InvokeAsync(() => layout.Instance.WindowButtonsPlaced([[1142, 0, 46, 32], [1188, 0, 46, 32], [1234, 0, 46, 32]], 1.5));
        Assert.Equal(new WindowButtons(new ButtonBox(1713, 0, 69, 48), new ButtonBox(1782, 0, 69, 48), new ButtonBox(1851, 0, 69, 48)), Assert.Single(window.Placed));
        await layout.InvokeAsync(() => layout.Instance.WindowButtonsPlaced([[1142, 0, 46, 32], [1188, 0, 46, 32], [1234, 0, 46, 32]], 1.5));
        Assert.Single(window.Placed);   // the same layout again: the window is not moved
        await layout.InvokeAsync(() => layout.Instance.WindowButtonsPlaced([[100.4, 0, 46, 32]], 1));
        Assert.Single(window.Placed);   // not three buttons: nothing to place
    }

    [Fact(DisplayName = "The window's hit test answers HTMINBUTTON, HTMAXBUTTON and HTCLOSE over the three buttons and lets every other point through to the page; a click acts on the release over the pressed button")]
    public void TheHitTestNamesTheButtons()
    {
        WindowButtons buttons = new(new ButtonBox(1713, 0, 69, 48), new ButtonBox(1782, 0, 69, 48), new ButtonBox(1851, 0, 69, 48));
        Assert.Equal(8, WindowFrame.HitTest(buttons, 1713, 0));      // HTMINBUTTON: its top-left pixel
        Assert.Equal(9, WindowFrame.HitTest(buttons, 1800, 20));     // HTMAXBUTTON: Windows 11 shows the snap layouts while it is hovered
        Assert.Equal(20, WindowFrame.HitTest(buttons, 1919, 47));    // HTCLOSE: its bottom-right pixel
        Assert.Equal(-1, WindowFrame.HitTest(buttons, 1919, 48));    // HTTRANSPARENT: under the bar
        Assert.Equal(-1, WindowFrame.HitTest(buttons, 1712, 10));    // left of the buttons: the bar's hint, a drag
        Assert.Equal(-1, WindowFrame.HitTest(null, 1800, 20));        // not reported yet
        Assert.Equal(new ButtonBox(1713, 0, 207, 48), buttons.Bounds);   // the input window over the buttons

        ButtonPress press = new();
        Assert.Null(press.Down(9));
        Assert.Equal(WindowButton.Maximize, press.Up(9));      // press and release on maximise: it maximises
        Assert.Null(press.Down(20));
        Assert.Null(press.Up(9));                              // pressed close, released on maximise: nothing, as a native caption button
        Assert.Null(press.Up(9));
        Assert.Null(press.Down(8));
        press.Leave();
        Assert.Null(press.Up(8));                              // the pointer left in between: the press is dropped
        Assert.Equal(WindowButton.Close, press.Down(20) ?? press.Up(20));
    }

    [Fact(DisplayName = "A button the window reports hovered or pressed is lit on the page and its hint shows in the bar; leaving clears both")]
    public async Task TheWindowLightsTheButtons()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        FakeWindowChrome window = new();
        await using BunitContext ctx = NewContext(chat, window: window);
        IRenderedComponent<MainLayout> layout = ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));
        layout.WaitForAssertion(() => Assert.Single(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.watchWindowBar"), Wait);

        window.Light(WindowButton.Maximize, pressed: false);
        window.Light(WindowButton.Close, pressed: true);
        window.Light(null, pressed: false);
        layout.WaitForAssertion(() => Assert.Equal(["max False", "close True", " False"],
            ctx.JSInterop.Invocations.Where(i => i.Identifier == "rtm.windowButton").Select(i => $"{i.Arguments[0]} {i.Arguments[1]}").ToArray()), Wait);
    }
}
