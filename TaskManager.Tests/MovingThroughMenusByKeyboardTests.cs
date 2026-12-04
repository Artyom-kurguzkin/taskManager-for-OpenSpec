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
}
