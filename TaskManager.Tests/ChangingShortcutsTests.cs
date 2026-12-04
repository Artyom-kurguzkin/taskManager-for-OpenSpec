using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi257 1.3 (#n1028): the keyboard shortcuts are a setting. The Settings page's Shortcuts section lists every action with its chord; clicking a chord takes the next key
/// as the new one (Esc keeps the old, Backspace puts the default back); the script (app.js) matches the keys against the same map (rtm.setShortcuts) and the side menu's hints show it.
/// </summary>
public sealed class ChangingShortcutsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-shortcuts-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private BunitContext NewContext()
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    private static string Chord(IRenderedComponent<ShortcutsSection> section, string action) => section.Find($"[data-action={action}] .sc-key").TextContent.Trim();

    private static async Task Press(IRenderedComponent<ShortcutsSection> section, string code, bool ctrl = false, bool shift = false, bool alt = false, string? key = null) =>
        await section.InvokeAsync(() => section.Find("[data-capture-key]").KeyDown(new KeyboardEventArgs { Key = key ?? code, Code = code, CtrlKey = ctrl, ShiftKey = shift, AltKey = alt }));

    [Fact(DisplayName = "The Settings page's Shortcuts section lists every action with its default chord, written as the app writes it (Ctrl+Shift+<, Alt+\\)")]
    public async Task TheSectionListsTheDefaults()
    {
        await using BunitContext ctx = NewContext();
        IRenderedComponent<SettingsPage> page = ctx.Render<SettingsPage>();
        IElement section = page.Find("[data-shortcuts]");
        Assert.Equal(Shortcuts.Defaults.Count, section.QuerySelectorAll(".sc-row").Length);
        string Chord(string action) => section.QuerySelector($"[data-action={action}] .sc-key")!.TextContent.Trim();
        Assert.Equal("Ctrl+N", Chord("new-entry"));
        Assert.Equal("Ctrl+Shift+<", Chord("toggle-menu"));
        Assert.Equal("Ctrl+Shift+>", Chord("toggle-right-menu"));
        Assert.Equal("Alt+\\", Chord("open-palette"));
        Assert.Equal("Alt+Win+\\", Chord("open-window"));
        Assert.Equal("Ctrl+Alt+Left", Chord("swap-pane-left"));
        Assert.Equal("F", Chord("hints"));
        Assert.Empty(section.QuerySelectorAll(".sc-conflict"));
        Assert.True(section.QuerySelector(".sc-reset")!.HasAttribute("disabled"));   // nothing to reset
        await Task.CompletedTask;
    }

    [Fact(DisplayName = "Clicking a chord and pressing keys rebinds the action and saves it; a modifier alone waits; Esc keeps the old chord; Backspace puts the default back")]
    public async Task CapturingAKeyRebinds()
    {
        await using BunitContext ctx = NewContext();
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        IRenderedComponent<ShortcutsSection> section = ctx.Render<ShortcutsSection>();
        Assert.Equal("Ctrl+W", Chord(section, "close-pane"));

        await section.InvokeAsync(() => section.Find("[data-action=close-pane] .sc-key").Click());
        Assert.Single(section.FindAll("[data-capture-key]"));
        await Press(section, "ShiftLeft", shift: true, key: "Shift");   // a modifier alone: still waiting
        Assert.Single(section.FindAll("[data-capture-key]"));
        await Press(section, "KeyQ", ctrl: true, shift: true, key: "Q");
        Assert.Empty(section.FindAll("[data-capture-key]"));
        Assert.Equal("Ctrl+Shift+Q", Chord(section, "close-pane"));
        Assert.Equal("Ctrl+Shift+Q", settings.Current.Shortcuts?["close-pane"]);
        Assert.False(section.Find(".sc-reset").HasAttribute("disabled"));
        settings.Flush();
        Assert.Equal("Ctrl+Shift+Q", new SettingsStore(settingsFile).Current.Shortcuts?["close-pane"]);   // what the file holds

        await section.InvokeAsync(() => section.Find("[data-action=close-pane] .sc-key").Click());
        await Press(section, "Escape");
        Assert.Empty(section.FindAll("[data-capture-key]"));
        Assert.Equal("Ctrl+Shift+Q", Chord(section, "close-pane"));   // Esc changed nothing

        await section.InvokeAsync(() => section.Find("[data-action=close-pane] .sc-key").Click());
        await Press(section, "Backspace");
        Assert.Equal("Ctrl+W", Chord(section, "close-pane"));   // the default again
        Assert.Null(settings.Current.Shortcuts);   // only what differs from the defaults is kept
    }

    [Fact(DisplayName = "Two actions on one chord are flagged on both; Reset to defaults clears every change")]
    public async Task ConflictsAreFlagged()
    {
        await using BunitContext ctx = NewContext();
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.Update(s => s with { Shortcuts = new() { ["close-pane"] = "Ctrl+N" } });
        IRenderedComponent<ShortcutsSection> section = ctx.Render<ShortcutsSection>();
        Assert.Contains("Add entry", section.Find("[data-action=close-pane] .sc-conflict").TextContent);
        Assert.Contains("Close", section.Find("[data-action=new-entry] .sc-conflict").TextContent);
        Assert.Equal(2, section.FindAll(".sc-conflict").Count);

        await section.InvokeAsync(() => section.Find(".sc-reset").Click());
        Assert.Empty(section.FindAll(".sc-conflict"));
        Assert.Equal("Ctrl+W", Chord(section, "close-pane"));
        Assert.Null(settings.Current.Shortcuts);
    }

    [Fact(DisplayName = "A rebound chord is what the script's map gets (rtm.setShortcuts, on start and on change) and what the side menu's hint shows")]
    public async Task TheScriptAndTheHintsGetTheMap()
    {
        await using BunitContext ctx = NewContext();
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("nowhere");
        IRenderedComponent<MainLayout> layout = ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));
        IReadOnlyDictionary<string, string> Sent() => (IReadOnlyDictionary<string, string>)ctx.JSInterop.Invocations.Last(i => i.Identifier == "rtm.setShortcuts").Arguments[0]!;
        layout.WaitForAssertion(() => Assert.Equal("Ctrl+N", Sent()["new-entry"]), Wait);   // the defaults, once the script is ready
        Assert.Equal(Shortcuts.Defaults.Count, Sent().Count);

        settings.Update(s => s with { Shortcuts = new() { ["new-entry"] = "Ctrl+Shift+N" } });
        layout.WaitForAssertion(() => Assert.Equal("Ctrl+Shift+N", Sent()["new-entry"]), Wait);
        Assert.Equal("Ctrl+W", Sent()["close-pane"]);   // the whole map, the unchanged ones at their defaults

        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        Assert.Equal("New work item (Ctrl+Shift+N)", nav.Find("[data-ctrl-n=item]").GetAttribute("data-hint"));
        await Task.CompletedTask;
    }

    [Fact(DisplayName = "app.js matches the keys against the map: the rebound chord runs the action, the old one does nothing, and its own defaults are Shortcuts.Defaults")]
    public void AppJsMatchesTheMap()
    {
        using JsonDocument json = JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness("shortcut-rebound"));
        string[] calls = [.. json.RootElement.GetProperty("calls").EnumerateArray().Select(c => c[0].GetString()!)];
        Assert.Equal(["ClosePane"], calls);   // Ctrl+Shift+Q (rebound) closed the pane; Ctrl+W (the default, now unbound) did nothing
        Assert.Equal(["click"], json.RootElement.GetProperty("clicks").EnumerateArray().Select(c => c.GetString()));   // Ctrl+N, unchanged, pressed the New work item button

        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "js", "app.js"))) dir = Path.GetDirectoryName(dir);
        string js = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "js", "app.js"));
        foreach ((string id, _, string chord) in Shortcuts.Defaults) Assert.Contains($"\"{id}\": \"{chord.Replace("\\", "\\\\")}\"", js);   // the script's table before setShortcuts arrives
    }
}
