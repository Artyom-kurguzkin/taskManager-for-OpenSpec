using System.Diagnostics;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi255 1.17: every popup menu is drawn by the shared Menu (its list a MenuList, like the command palette's) and takes the keyboard the same way: it opens with its first
/// enabled entry focused, Up/Down and Tab/Shift+Tab move (wrapping, over disabled entries), Enter picks, Esc closes and gives the focus back.
/// </summary>
public sealed class MovingThroughMenusByKeyboardTests : IDisposable
{
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-menukeys-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    [Fact(DisplayName = "The side menu's Add entry list opens with Note focused; Down skips the disabled Link test, Enter picks, Esc closes")]
    public async Task AddEntryByKeyboard()
    {
        repo.CreateItem("one");
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        List<string> picked = [];
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("item/1");
        ui.OpenWorklog(new WorklogActions(() => picked.Add("note"), () => picked.Add("decision"), () => picked.Add("document"), () => picked.Add("test"), () => picked.Add("commit"),
                                          () => picked.Add("subtask"), CanLinkTest: () => false));
        ui.SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        string Focused() => nav.FindAll(".nav-add-menu [role=menuitem][tabindex='0']").Single().TextContent.Trim();
        async Task Key(string key, bool shift = false) =>
            await nav.InvokeAsync(() => nav.Find(".nav-add-menu [role=menuitem][tabindex='0']").KeyDown(new KeyboardEventArgs { Key = key, ShiftKey = shift }));

        await nav.InvokeAsync(() => nav.Find(".nav-add").Click());
        Assert.Equal("Note", Focused());
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.focusFirst");
        await Key("ArrowUp");
        Assert.Equal("Link commit", Focused());   // wraps to the last
        await Key("ArrowUp");
        Assert.Equal("Link document", Focused());   // Link test is disabled: skipped
        await Key("Tab");
        Assert.Equal("Link commit", Focused());
        await Key("Enter");
        Assert.Equal(["commit"], picked);
        Assert.Empty(nav.FindAll(".nav-add-menu [role=menuitem]"));   // a pick closes the list

        await nav.InvokeAsync(() => nav.Find(".nav-add").Click());
        Assert.Equal("Note", Focused());
        await Key("Escape");
        Assert.Empty(nav.FindAll(".nav-add-menu [role=menuitem]"));
        Assert.Equal(["commit"], picked);
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.focusBack");

        await nav.InvokeAsync(() => nav.Find(".nav-add").Click());
        await nav.InvokeAsync(() => nav.FindAll(".nav-add-menu [role=menuitem]").Single(i => i.TextContent.Trim() == "Decision").Click());
        Assert.Equal(["commit", "decision"], picked);   // the mouse still picks
    }
    /// <summary>
    /// #wi255 #n982: presses ArrowDown on one element of a fake page under wwwroot/js/app.js (node, Js/keys-harness.js) and answers the keys the settings page's menu list got and
    /// the keys re-sent to the board's wrapper (BoardPage.KeyDown, which moves the selected item). The scenarios are the harness's.
    /// </summary>
    internal static (string[] Menu, string[] Board) PressArrowDown(string scenario)
    {
        using JsonDocument json = JsonDocument.Parse(RunKeysHarness(scenario));
        string[] Keys(string name) => [.. json.RootElement.GetProperty(name).EnumerateArray().Select(k => k.GetString()!)];
        return (Keys("menu"), Keys("board"));
    }

    /// <summary>Runs Js/keys-harness.js over wwwroot/js/app.js for one scenario and answers what it printed (JSON).</summary>
    internal static string RunKeysHarness(string scenario)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "js", "app.js"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        ProcessStartInfo start = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in new[] { Path.Combine(dir, "TaskManager.Tests", "Js", "keys-harness.js"), Path.Combine(dir, "TaskManager", "wwwroot", "js", "app.js"), scenario }) start.ArgumentList.Add(arg);
        using Process node = Process.Start(start)!;
        Task<string> error = node.StandardError.ReadToEndAsync();
        string output = node.StandardOutput.ReadToEnd();
        Assert.True(node.WaitForExit(30_000), "node did not finish");
        Assert.True(node.ExitCode == 0, error.Result);
        return output;
    }

    [Fact(DisplayName = "With the focus in the chat settings page's menu, ArrowDown moves the menu's selection and the board's selected item does not change")]
    public void FocusedMenuOwnsTheArrows()
    {
        (string[] menu, string[] board) = PressArrowDown("menu");
        Assert.Equal(["ArrowDown"], menu);   // MenuList's own handler gets the key: its current item moves
        Assert.Empty(board);                 // nothing is re-sent to the board in the other pane
        (menu, board) = PressArrowDown("settings-checkbox");   // any other control on the settings page keeps it too
        Assert.Empty(board);
    }

    // #wi258: the "New work item in…" project chooser (UiService.Choose, drawn by Overlays) is a MenuList like every popup list.
    [Fact(DisplayName = "The New work item in… project chooser opens with the first project focused; Up/Down and Tab move, Enter picks, Esc cancels")]
    public async Task ProjectChooserByKeyboard()
    {
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<TaskManager.Components.Shared.Overlays> overlays = ctx.Render<TaskManager.Components.Shared.Overlays>();
        (string, string)[] projects = [("C:/p/one", "one"), ("C:/p/two", "two"), ("C:/p/three", "three")];

        string Focused() => overlays.FindAll(".dialog .choices [tabindex='0']").Single().TextContent.Trim();
        async Task Key(string key, bool shift = false) =>
            await overlays.InvokeAsync(() => overlays.Find(".dialog .choices [tabindex='0']").KeyDown(new KeyboardEventArgs { Key = key, ShiftKey = shift }));

        Task<string?> picking = ui.Choose("New work item in…", "", projects);
        overlays.WaitForAssertion(() => Assert.Equal("one", Focused()));
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.focusFirst");
        Assert.Equal(3, overlays.FindAll(".dialog .choices [tabindex='-1'], .dialog .choices [tabindex='0']").Count);
        await Key("ArrowUp");
        Assert.Equal("three", Focused());   // wraps to the last
        await Key("ArrowDown");
        Assert.Equal("one", Focused());
        await Key("Tab");
        Assert.Equal("two", Focused());
        await Key("Enter");
        Assert.Equal("C:/p/two", await picking.WaitAsync(TimeSpan.FromSeconds(10)));
        overlays.WaitForAssertion(() => Assert.Empty(overlays.FindAll(".dialog")));

        picking = ui.Choose("New work item in…", "", projects);
        overlays.WaitForAssertion(() => Assert.Equal("one", Focused()));
        await Key("Escape");
        Assert.Null(await picking.WaitAsync(TimeSpan.FromSeconds(10)));
        overlays.WaitForAssertion(() => Assert.Empty(overlays.FindAll(".dialog")));
    }
}
