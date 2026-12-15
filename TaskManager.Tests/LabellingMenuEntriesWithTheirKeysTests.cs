using System.Text.Json;
using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi284 (#n1153, decision #n1155): every entry of the side menu ends with its key, "+ New work item [ne]", worked out by MenuKeys from the entries' text (letters only, never digits), so it is the
/// same on every run. Typing the key presses the entry unless the cursor is in a field or a popup list or dialog is open (app.js); "Menu letter labels" in Settings (on for a new user) switches the
/// labels and the keys off, and replaces the old F keyboard hints. Work items in the browser get no labels (only the menu components draw them).
/// </summary>
public sealed class LabellingMenuEntriesWithTheirKeysTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-menukeys-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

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
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    /// <summary>The expanded board menu with its Organise and Filters sections open.</summary>
    private IRenderedComponent<SideNav> OpenMenu(BunitContext ctx)
    {
        repo.CreateItem("one");
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.ToggleMenuSection("organise");   // the sections start folded
        settings.ToggleMenuSection("filters");
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        nav.WaitForElement(".organise .field", Wait);
        return nav;
    }

    private static Dictionary<string, string> Labels(IRenderedComponent<SideNav> nav) =>
        nav.FindAll(".menu-key").ToDictionary(k => Regex.Replace(k.ParentElement!.TextContent, @"\s*\[[a-z]+\]$", "").Trim(), k => k.GetAttribute("data-menu-key")!);

    [Fact(DisplayName = "Every entry of the expanded side menu ends with its key in brackets, letters only: + New work item [ne], sort by [so], Settings [se]")]
    public void EntriesEndWithTheirKeys()
    {
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OpenMenu(ctx);

        Assert.Matches(@"^New work item\s*\[[a-z]+\]$", nav.Find("[data-ctrl-n=item]").TextContent.Trim());
        Assert.Matches(@"^Settings\s*\[[a-z]+\]$", nav.Find("button[aria-label=Settings]").TextContent.Trim());
        foreach (string row in new[] { "sort by", "columns", "rows", "colour", "cards", "contributor", "period", "commit", "changed" })
            Assert.Matches(@$"^{row}\[[a-z]+\]$", nav.FindAll(".organise label, .nav-filters label").Single(l => l.TextContent.StartsWith(row)).TextContent.Trim());
        Assert.Matches(@"^filter by category:\[[a-z]+\]$", nav.Find(".nav-cat-l").TextContent.Trim());
        Assert.Matches(@"^compact cards\s*\[[a-z]+\]$", nav.Find("[data-opt=compact]").TextContent.Trim());
        Assert.All(nav.FindAll(".nav-sec-h"), h => Assert.Matches(@"\[[a-z]+\]$", h.TextContent.Trim()));   // Organise, Filters, Hidden

        Assert.All(nav.FindAll(".menu-key"), k =>
        {
            Assert.Matches(@"^\[[a-z]+\]$", k.TextContent);                     // letters only: no digits, ever
            Assert.Equal("[" + k.GetAttribute("data-menu-key") + "]", k.TextContent);
        });
    }

    [Fact(DisplayName = "The keys come from MenuKeys over the entry texts: the same on every run, and two entries never share one")]
    public void KeysAreStableAcrossRuns()
    {
        Dictionary<string, string> first, second;
        using (BunitContext ctx = NewContext()) first = Labels(OpenMenu(ctx));
        File.Delete(settingsFile);
        using (BunitContext ctx = NewContext()) second = Labels(OpenMenu(ctx));
        Assert.Equal(first, second);   // same entries, same keys

        Assert.Equal(first.Count, first.Values.Distinct().Count());   // two entries never share a key
        Assert.All(first.Values, k => Assert.Matches("^[a-z]+$", k));
    }

    [Fact(DisplayName = "The side menu's keys avoid digits: none of its entries' keys holds one, and a digit comes in only where a number alone tells entries apart")]
    public void NoDigitsInKeys()
    {
        Assert.All(MenuKeyBook.Keys, k => Assert.Matches("^[a-z]+$", k.Value ?? throw new Xunit.Sdk.XunitException(k.Key + " has no key")));
        Assert.Equal(MenuKeyBook.Keys.Count, MenuKeyBook.Keys.Values.Distinct().Count());
        string?[] keys = MenuKeys.Compute([new("Release 2", null, true), new("Release 3", null, true), new("Tag 7", null, true), new("Share", null, true)]);
        Assert.Equal("t", keys[2]);
        Assert.Equal("s", keys[3]);
        Assert.Contains(keys[0]!, "2");   // the releases differ only in their number: it is in their keys
        Assert.Contains(keys[1]!, "3");
    }

    [Fact(DisplayName = "Folding a menu section or opening another one never changes another entry's key: the keys are worked out over every entry of the menu")]
    public void FoldingKeepsEveryKey()
    {
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OpenMenu(ctx);
        static Dictionary<string, string> Labels(IRenderedComponent<SideNav> nav) =>   // entry text (before its key; a folded section's summary follows the key) to key
            nav.FindAll(".menu-key").ToDictionary(k => Regex.Replace(k.ParentElement!.TextContent, @"\s*\[[a-z]+\].*$", "").Trim(), k => k.GetAttribute("data-menu-key")!);
        Dictionary<string, string> open = Labels(nav);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();

        settings.ToggleMenuSection("organise");   // fold Organise: its fields go, the rest stay
        nav.WaitForAssertion(() => Assert.Empty(nav.FindAll(".organise .field")), Wait);
        Dictionary<string, string> folded = Labels(nav);
        Assert.True(folded.Count < open.Count, "folding Organise took no entry away");
        Assert.All(folded, k => Assert.Equal(open[k.Key], k.Value));

        settings.ToggleMenuSection("hidden");   // open Hidden: a new entry comes, the others keep theirs
        nav.WaitForAssertion(() => Assert.NotEmpty(nav.FindAll("#f-hidden")), Wait);
        Dictionary<string, string> more = Labels(nav);
        Assert.All(folded, k => Assert.Equal(k.Value, more[k.Key]));
    }

    [Fact(DisplayName = "Every labelled entry the side menu draws has its text in the book's list, so its key is worked out with all of the others")]
    public void EveryLabelIsInTheBook()
    {
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OpenMenu(ctx);
        ctx.Services.GetRequiredService<SettingsStore>().ToggleMenuSection("hidden");
        nav.WaitForElement("#f-hidden", Wait);
        HashSet<string> keys = [.. MenuKeyBook.Keys.Values.OfType<string>()];
        Assert.All(nav.FindAll(".menu-key"), k => Assert.Contains(k.GetAttribute("data-menu-key")!, keys));
    }

    [Fact(DisplayName = "Menu letter labels is on for a new user; off, the side menu draws no labels, and on again they come back (the setting replaced the F keyboard hints)")]
    public void TheSettingSwitchesTheLabels()
    {
        Assert.True(new AppSettings().MenuLabels);
        Assert.Null(typeof(AppSettings).GetProperty("Hints"));                 // the old F setting is gone
        Assert.DoesNotContain(Shortcuts.Defaults, d => d.Id == "hints");

        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OpenMenu(ctx);
        Assert.NotEmpty(nav.FindAll(".menu-key"));
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();

        settings.Update(s => s with { MenuLabels = false });
        nav.WaitForAssertion(() => Assert.Empty(nav.FindAll(".menu-key")), Wait);
        Assert.Matches(@"^New work item$", nav.Find("[data-ctrl-n=item]").TextContent.Trim());

        settings.Update(s => s with { MenuLabels = true });
        nav.WaitForAssertion(() => Assert.NotEmpty(nav.FindAll(".menu-key")), Wait);
    }

    [Fact(DisplayName = "The Settings page has a Menu letter labels switch (checked by default, saved when switched off) and no keyboard hints row")]
    public void TheSettingsPageHasTheSwitch()
    {
        using BunitContext ctx = NewContext();
        IRenderedComponent<TaskManager.Components.Pages.SettingsPage> page = ctx.Render<TaskManager.Components.Pages.SettingsPage>();
        Assert.True(page.Find("#f-menu-labels").HasAttribute("checked"));
        Assert.Empty(page.FindAll("#f-hints"));
        Assert.DoesNotContain("Keyboard hints", page.Markup);
        page.Find("#f-menu-labels").Change(false);
        Assert.False(ctx.Services.GetRequiredService<SettingsStore>().Current.MenuLabels);
    }

    [Fact(DisplayName = "The window tells the script whether menu letter labels are on, on start and when the setting changes, so the popup lists' own [key] suffix follows it")]
    public void TheScriptIsToldTheSetting()
    {
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("nowhere");
        IRenderedComponent<MainLayout> layout = ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));
        bool Sent() => (bool)ctx.JSInterop.Invocations.Last(i => i.Identifier == "rtm.setMenuLabels").Arguments[0]!;
        layout.WaitForAssertion(() => Assert.True(Sent()), Wait);
        ctx.Services.GetRequiredService<SettingsStore>().Update(s => s with { MenuLabels = false });
        layout.WaitForAssertion(() => Assert.False(Sent()), Wait);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.setHints");
    }

    private static JsonElement Run(string scenario) => JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness(scenario)).RootElement;
    private static string[] Clicks(JsonElement r, string entry) => [.. r.GetProperty("clicks").GetProperty(entry).EnumerateArray().Select(c => c.GetString()!)];

    [Fact(DisplayName = "Typing a key presses its entry when the cursor is not in a field: n is New work item, se is Settings, so is the sort by field's button")]
    public void TypingAKeyPressesTheEntry()
    {
        JsonElement r = Run("menukey-pick");
        Assert.Equal(["click"], Clicks(r, "n"));
        Assert.Equal(["click"], Clicks(r, "se"));
        Assert.Equal(["click"], Clicks(r, "so"));
        Assert.Empty(r.GetProperty("calls").EnumerateArray());   // the entries are in the menu, not in a pane: no pane is activated
    }

    [Fact(DisplayName = "Typing in a text box does not press any entry")]
    public void TypingInAFieldDoesNothing()
    {
        JsonElement r = Run("menukey-field");
        Assert.Empty(Clicks(r, "n"));
        Assert.Empty(Clicks(r, "se"));
    }

    [Fact(DisplayName = "With Menu letter labels off the keys press nothing, and they work again when it is switched on")]
    public void OffMeansNoKeys() => Assert.Equal(["click"], Clicks(Run("menukey-off"), "n"));   // the first n (off) did nothing, the second (on) pressed the entry

    [Fact(DisplayName = "While a popup list or a dialog is open the menu's keys stay out of it: the list's own keys are typed")]
    public void AnOpenPopupKeepsItsKeys() => Assert.Empty(Clicks(Run("menukey-popup"), "n"));

    [Fact(DisplayName = "A labelled entry inside a pane that is not the active one makes that pane active before it acts")]
    public void AnEntryInAnotherPaneActivatesIt()
    {
        JsonElement r = Run("menukey-pane");
        JsonElement call = r.GetProperty("calls").EnumerateArray().Single();
        Assert.Equal("ActivatePane", call[0].GetString());
        Assert.Equal(2, call[1].GetInt32());
        Assert.Equal(["click"], Clicks(r, "zz"));
    }
}
