using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;
using Theme = TaskManager.Helpers.Theme;
using Themes = TaskManager.Helpers.Themes;

namespace TaskManager.Tests;

/// <summary>
/// #wi266: no window bar. The app starts at the top of the window; the window buttons float in the top-right corner (shown on hover, app.js and the window's input sink) with a grip
/// left of them that moves the window; the hints go to a footer the user can turn off in Settings ("Show hints", on for a new user).
/// </summary>
public sealed class HidingTheWindowBarTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-nobar-").FullName;
    private readonly ChatStore store;

    public HidingTheWindowBarTests() => store = new ChatStore(new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin)) { Secrets = () => [] };

    public void Dispose()
    {
        repo.Dispose();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private string SettingsPath => Path.Combine(temp, "settings.json");

    private BunitContext NewContext(ChatSession chat, bool detached = false, IWindowChrome? window = null)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(SettingsPath));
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

    private static IRenderedComponent<MainLayout> Render(BunitContext ctx) => ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));

    private static string[] Buttons(IRenderedComponent<MainLayout> layout) => layout.FindAll(".win-buttons .win-btn").Select(b => b.GetAttribute("data-hint") ?? "").ToArray();

    [Fact(DisplayName = "Show hints is on for a new user and is saved when switched off")]
    public void ShowHintsDefaultsToOnAndIsSaved()
    {
        Assert.True(new AppSettings().ShowHints);
        SettingsStore settings = new(SettingsPath);
        Assert.True(settings.Current.ShowHints);
        settings.Update(s => s with { ShowHints = false });
        settings.Flush();
        Assert.False(new SettingsStore(SettingsPath).Current.ShowHints);   // read back from the file
        File.WriteAllText(SettingsPath, "{\"Theme\":\"dark\"}");            // a file written before the setting existed
        Assert.True(new SettingsStore(SettingsPath).Current.ShowHints);
    }

    [Fact(DisplayName = "The layout has no window bar: the window buttons float in the top-right corner after a grip, and call the window; in a separate window too")]
    public async Task NoWindowBar()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        FakeWindowChrome window = new();
        await using BunitContext ctx = NewContext(chat, window: window);
        IRenderedComponent<MainLayout> layout = Render(ctx);

        Assert.Empty(layout.FindAll(".win-bar, .win-title, .win-icon, .win-hint"));
        Assert.Equal(["win-grip", "win-btn", "win-btn", "win-btn"], layout.Find(".win-buttons").Children.Select(e => e.ClassList[0]).ToArray());
        Assert.Equal(["Minimise", "Maximise", "Close"], Buttons(layout));
        layout.Find(".win-btn.win-min").Click();
        layout.Find(".win-btn.win-max").Click();
        Assert.Equal("Restore", Buttons(layout)[1]);
        layout.Find(".win-btn.win-close").Click();
        Assert.Equal(["minimize", "toggle-maximize", "close"], window.Calls);

        await using BunitContext detached = NewContext(chat, detached: true, window: new FakeWindowChrome("An item"));
        IRenderedComponent<MainLayout> other = Render(detached);
        Assert.Empty(other.FindAll(".win-bar"));
        Assert.Equal(["Minimise", "Maximise", "Close"], Buttons(other));

        await using BunitContext browser = NewContext(chat);   // no native window (a browser): no buttons, no grip
        Assert.Empty(Render(browser).FindAll(".win-buttons, .win-grip, .win-edge"));
    }

    [Fact(DisplayName = "The grip drags the window and a double-click on it maximises or restores; the top edge resizes the window except when maximised")]
    public async Task TheGripDragsAndTheTopEdgeResizes()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        FakeWindowChrome window = new();
        await using BunitContext ctx = NewContext(chat, window: window);
        IRenderedComponent<MainLayout> layout = Render(ctx);
        Assert.Equal(["top-left", "top", "top-right"], layout.FindAll(".win-edge").Select(e => e.GetAttribute("data-edge") ?? "").ToArray());
        Assert.False(string.IsNullOrEmpty(layout.Find(".win-grip").GetAttribute("data-hint")));

        await layout.InvokeAsync(() => layout.Instance.WindowDrag());              // app.js: a press on the grip
        await layout.InvokeAsync(() => layout.Instance.WindowResize("top"));       // app.js: a press on a .win-edge
        await layout.InvokeAsync(() => layout.Instance.WindowDoubleClicked());     // app.js: two presses on the grip
        Assert.Equal(["drag", "resize Top", "toggle-maximize"], window.Calls);
        layout.WaitForAssertion(() => Assert.Empty(layout.FindAll(".win-edge")));
    }

    [Fact(DisplayName = "The window buttons take the theme's title-bar colours")]
    public async Task TheButtonsFollowTheTheme()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat, window: new FakeWindowChrome());
        IRenderedComponent<MainLayout> layout = Render(ctx);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        foreach (Theme theme in new[] { Themes.Light, Themes.Dark, Themes.Novita })
        {
            settings.Update(s => s with { Theme = theme.Id });
            layout.WaitForAssertion(() =>
            {
                string style = layout.Find(".win-buttons").GetAttribute("style") ?? "";
                Assert.Contains($"--cap: {theme.Frame.Caption}", style);
                Assert.Contains($"--cap-ink: {theme.Frame.Text}", style);
            }, Wait);
        }
    }

    [Fact(DisplayName = "The hints footer is there while Show hints is on, empty for the page's script to fill, and gone when it is switched off in Settings")]
    public async Task TheFooterFollowsShowHints()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat, window: new FakeWindowChrome());
        IRenderedComponent<MainLayout> layout = Render(ctx);
        IElement footer = layout.Find("footer.hint-bar");
        Assert.Equal("", footer.TextContent);   // app.js writes the hovered or focused control's data-hint; Blazor never draws into it

        Panes panes = ctx.Services.GetRequiredService<UiService>().Panes;
        await layout.InvokeAsync(() => panes.Open("settings"));
        layout.WaitForAssertion(() => layout.Find("#f-show-hints"), Wait);
        Assert.True(layout.Find("#f-show-hints").HasAttribute("checked"));
        layout.Find("#f-show-hints").Change(false);
        Assert.False(ctx.Services.GetRequiredService<SettingsStore>().Current.ShowHints);
        layout.WaitForAssertion(() => Assert.Empty(layout.FindAll("footer.hint-bar")), Wait);

        layout.Find("#f-show-hints").Change(true);
        layout.WaitForAssertion(() => Assert.Single(layout.FindAll("footer.hint-bar")), Wait);
    }

    [Fact(DisplayName = "The first start without the window bar says once in the footer where the window buttons went")]
    public async Task TheFooterSaysWhereTheButtonsWentOnce()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using (BunitContext first = NewContext(chat, window: new FakeWindowChrome()))
        {
            IRenderedComponent<MainLayout> layout = Render(first);
            Assert.Equal("Window buttons: top-right corner", layout.Find("footer.hint-bar").GetAttribute("data-idle"));
            layout.WaitForAssertion(() => Assert.True(first.Services.GetRequiredService<SettingsStore>().Current.WindowButtonsShown), Wait);
            first.Services.GetRequiredService<SettingsStore>().Flush();   // as the app's exit does
        }
        await using BunitContext second = NewContext(chat, window: new FakeWindowChrome());
        Assert.Null(Render(second).Find("footer.hint-bar").GetAttribute("data-idle"));
    }

    [Fact(DisplayName = "The window controls are invisible until the pointer is over their strip or a button has focus, and the work item's header keeps its full width under them")]
    public void TheControlsAreInvisibleUntilHovered()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir)!;
        string css = File.ReadAllText(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"));
        Assert.Matches(@"\.win-buttons\s*\{[^}]*opacity:\s*0;[^}]*transition:\s*opacity\s", css);   // transparent but still in place: clickable and hit-testable
        Assert.DoesNotMatch(@"\.win-buttons\s*\{[^}]*(display:\s*none|visibility:\s*hidden|pointer-events:\s*none)", css);
        Assert.Matches(@"\.win-buttons:hover,[^{]*\.win-buttons:focus-within[^{]*\{[^}]*opacity:\s*1", css);
        Assert.Matches(@"\.sheet > \.head:not\(\.icons-first\)[^{]*\{[^}]*padding-right:\s*var\(--win-corner-w\)", css);   // the item header (.icons-first) is left out of the reserved corner
    }
}
