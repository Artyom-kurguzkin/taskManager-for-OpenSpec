using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi264: Ctrl +/- and Ctrl+0 zoom the region under the mouse (a pane, the side menu, the right menu), not the whole window. app.js finds the region and calls MainLayout.Zoom;
/// a pane's level is kept with the pane layout (Pane.Zoom; Split copies it), the menus' levels per computer. Levels go 50% to 200% in the browser's steps.
/// </summary>
public sealed class ZoomingAPaneTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-zoom-").FullName;
    private readonly ChatStore store;
    private string SettingsFile => Path.Combine(temp, "settings.json");

    public ZoomingAPaneTests() => store = new ChatStore(new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin)) { Secrets = () => [] };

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
        ctx.Services.AddSingleton(new SettingsStore(SettingsFile));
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
    private static string[] Toasts(BunitContext ctx) => [.. ctx.Services.GetRequiredService<UiService>().Toasts.Select(t => t.Text).Where(t => t.Contains('%'))];   // the zoom toasts (not the agent guide notice of the start)

    /// <summary>Two browser panes side by side, the second one tracked.</summary>
    private static async Task<IRenderedComponent<MainLayout>> TwoPanes(BunitContext ctx)
    {
        IRenderedComponent<MainLayout> layout = Layout(ctx);
        await layout.InvokeAsync(() => PanesOf(ctx).Split());
        return layout;
    }

    private static string Style(IRenderedComponent<MainLayout> layout, int pane) => layout.Find($"main.panes > section.pane[data-pane='{pane}']").GetAttribute("style") ?? "";

    [Fact(DisplayName = "Ctrl+= over a pane zooms only that pane (110%, then 125%), a toast names it, and the level is saved with the pane layout")]
    public async Task ZoomingAPaneZoomsOnlyIt()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = await TwoPanes(ctx);

        await layout.InvokeAsync(() => layout.Instance.Zoom("pane-1", 1));
        await layout.InvokeAsync(() => layout.Instance.Zoom("pane-1", 1));

        Assert.Contains("zoom:1.25", Style(layout, 1));
        Assert.DoesNotContain("zoom", Style(layout, 2));
        Assert.Equal(["Pane 1: 125%"], Toasts(ctx));   // the newer level replaces the older toast
        Assert.Equal([125, null], ctx.Services.GetRequiredService<SettingsStore>().Current.PaneLayout!.Select(p => p.Zoom));
    }

    [Fact(DisplayName = "Without a region under the mouse the tracked pane is zoomed; Ctrl+0 puts it back to 100%")]
    public async Task NoRegionZoomsTheTrackedPane()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<MainLayout> layout = await TwoPanes(ctx);

        await layout.InvokeAsync(() => layout.Instance.Zoom(null, -1));
        Assert.Contains("zoom:0.9", Style(layout, 2));
        Assert.Equal(90, PanesOf(ctx).Active.Zoom);

        await layout.InvokeAsync(() => layout.Instance.Zoom(null, 0));
        Assert.DoesNotContain("zoom", Style(layout, 2));
        Assert.Null(PanesOf(ctx).Active.Zoom);
        Assert.Contains("Pane 2: 100%", Toasts(ctx));
    }

    [Fact(DisplayName = "A pane's zoom is restored at start")]
    public async Task PaneZoomIsRestored()
    {
        await using FakeAcpAgent agent = new("reply");
        await using (ChatSession chat = new(agent, store: store))
        await using (BunitContext ctx = NewContext(chat))
        {
            IRenderedComponent<MainLayout> layout = await TwoPanes(ctx);
            await layout.InvokeAsync(() => layout.Instance.Zoom("pane-2", -1));
            await layout.InvokeAsync(() => layout.Instance.Zoom("pane-2", -1));
            ctx.Services.GetRequiredService<SettingsStore>().Flush();
        }

        await using ChatSession again = new(agent, store: store);
        await using BunitContext next = NewContext(again);
        IRenderedComponent<MainLayout> restored = Layout(next);
        Assert.Equal([null, 80], PanesOf(next).All.Select(p => p.Zoom));
        Assert.Contains("zoom:0.8", Style(restored, 2));
    }

    [Fact(DisplayName = "Split copies the tracked pane's zoom; a new browser view starts at 100%")]
    public async Task SplitCopiesTheZoom()
    {
        Panes panes = new();
        panes.SetZoom(panes.Active, 150);
        Pane split = panes.Split();
        Assert.Equal(150, split.Zoom);
        Pane browser = panes.OpenBrowser(null, null);
        Assert.Null(browser.Zoom);
    }

    [Fact(DisplayName = "Zoom stays between 50% and 200% in the browser's steps; a saved level out of range is read inside it")]
    public void ZoomIsClamped()
    {
        Assert.Equal(200, Enumerable.Range(0, 20).Aggregate((int?)null, (z, _) => ZoomLevels.Step(z, 1)));
        Assert.Equal(50, Enumerable.Range(0, 20).Aggregate((int?)null, (z, _) => ZoomLevels.Step(z, -1)));
        Assert.Equal(67, ZoomLevels.Step(75, -1));
        Assert.Null(ZoomLevels.Step(175, 0));
        Assert.Equal(110, ZoomLevels.Step(103, 1));   // between steps: the next one up

        Panes panes = new();
        panes.Restore([new SavedPane("browser", Zoom: 500), new SavedPane("browser", Zoom: 10), new SavedPane("browser", Zoom: 100)]);
        Assert.Equal([200, 50, null], panes.All.Select(p => p.Zoom));
        panes.SetZoom(panes.All[2], 30);
        Assert.Equal(50, panes.All[2].Zoom);
    }

    [Fact(DisplayName = "The side menu's and the right menu's levels are saved per computer, sent to the script and restored at start")]
    public async Task MenuLevelsAreSavedPerComputer()
    {
        await using FakeAcpAgent agent = new("reply");
        await using (ChatSession chat = new(agent, store: store))
        await using (BunitContext ctx = NewContext(chat))
        {
            IRenderedComponent<MainLayout> layout = Layout(ctx);
            await layout.InvokeAsync(() => layout.Instance.Zoom("menu", -1));
            await layout.InvokeAsync(() => layout.Instance.Zoom("right", 1));
            SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
            Assert.Equal((90, 110), (settings.MenuZoom, settings.RightMenuZoom));
            Assert.Equal(["Side menu: 90%", "Right menu: 110%"], Toasts(ctx));
            Assert.Equal(new object?[] { 90, 110 }, ctx.JSInterop.Invocations.Last(i => i.Identifier == "rtm.setZooms").Arguments);
            Assert.Null(PanesOf(ctx).Active.Zoom);   // the panes are not touched
            settings.Flush();
        }

        await using ChatSession again = new(agent, store: store);
        await using BunitContext next = NewContext(again);
        IRenderedComponent<MainLayout> restored = Layout(next);
        restored.WaitForAssertion(() => Assert.Equal(new object?[] { 90, 110 }, next.JSInterop.Invocations.Last(i => i.Identifier == "rtm.setZooms").Arguments), Wait);
    }

    [Fact(DisplayName = "The zoom keys are shortcuts the user can rebind: Ctrl+= zooms in, Ctrl+- zooms out, Ctrl+0 resets")]
    public void ZoomKeysAreShortcuts()
    {
        Assert.Equal("Ctrl+=", Shortcuts.Default("zoom-in"));
        Assert.Equal("Ctrl+-", Shortcuts.Default("zoom-out"));
        Assert.Equal("Ctrl+0", Shortcuts.Default("zoom-reset"));
    }
}
