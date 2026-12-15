using System.Text.Json;
using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi284 1.11 (#n1161): not only the side menu's buttons and section heads but every control it holds ends with its key: the work item's Details fields (feature, contributors, status, priority,
/// label, dates), the worklog's kind pills and who, Show all days, the settings outline, the chat's event types, search and New chat, the examine panel's link.
/// A key opens its dropdown or picker, presses its pill or focuses its text box (app.js); the read-only lines (in a status since, updated, last commit) and the entries that are an icon, a date, a
/// chat or a heading of the page's text have none. #wi284 1.10 (#n1160): red fills carry black text and the key on them takes that colour.
/// </summary>
public sealed class GivingEveryMenuControlAKeyTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-allkeys-").FullName;

    public void Dispose()
    {
        repo.Dispose();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private BunitContext NewContext(ChatSession? chat = null)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        if (chat is not null)
        {
            ctx.Services.AddSingleton(chat);
            ctx.Services.AddSingleton(new ChatStore(new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin)) { Secrets = () => [] });
        }
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        Workspace ws = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(ws.Open(repo.Path).Success);
        Assert.True(ws.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    private static string KeyOf(AngleSharp.Dom.IElement label) => label.QuerySelector(".menu-key")?.GetAttribute("data-menu-key") ?? "";

    /// <summary>The expanded side menu and the page of a work item, as the window shows them on item/{id}.</summary>
    private (IRenderedComponent<SideNav> Nav, IRenderedComponent<WorkItemPage> Page) OnAnItem(BunitContext ctx, bool expanded = true)
    {
        int item = repo.CreateItem("Keys everywhere");
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{item}");
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(expanded);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        nav.WaitForElement(expanded ? ".nav-item-meta .status-field" : ".nav-details-icon", Wait);
        return (nav, page);
    }

    [Fact(DisplayName = "Every field of the work item's Details with a control ends its label with its key (feature [fe], contributors, status, priority, label, dates), and the read-only lines have none")]
    public void DetailsFieldsHaveKeys()
    {
        using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = OnAnItem(ctx);

        string[] fields = ["feature", "contributors", "status", "priority", "label", "dates"];
        List<string> keys = [];
        foreach (string field in fields)
        {
            AngleSharp.Dom.IElement label = nav.FindAll(".nav-item-meta .kv > label").SingleOrDefault(l => Regex.Replace(l.TextContent, @"\[[a-z]+\]$", "").Trim() == field)
                ?? throw new Xunit.Sdk.XunitException(field + " not found in: " + string.Join(" | ", nav.FindAll(".nav-item-meta .kv > label").Select(l => l.TextContent)));
            Assert.Matches(@"^[a-z]+$", KeyOf(label));
            Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Item][field == "contributors" ? "people" : field], KeyOf(label));   // the key of the field's fixed text, whatever else is folded or shown
            Assert.Matches(@"\[[a-z]+\]$", label.TextContent.Trim());   // the label ends with it
            keys.Add(KeyOf(label));
        }
        Assert.Equal(fields.Length, keys.Distinct().Count());
        // the date chips and the last commit are read-only: nothing to open, so no key
        foreach (AngleSharp.Dom.IElement row in nav.FindAll(".nav-item-meta .kv[data-line=since], .nav-item-meta .kv[data-line=updated], .nav-item-meta .kv.last-commit"))
            Assert.Empty(row.QuerySelectorAll(".menu-key"));
    }

    [Fact(DisplayName = "A Details key sits on the label of a row whose first control is the dropdown, picker or date button it opens")]
    public void DetailsKeysSitOnRowsWithAControl()
    {
        using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = OnAnItem(ctx);
        foreach (string field in new[] { "feature", "contributors", "status", "priority", "label", "dates" })
        {
            AngleSharp.Dom.IElement row = nav.Find($".nav-item-meta .kv[data-line={(field == "contributors" ? "who" : field == "dates" ? "dates" : field)}]");
            Assert.NotEmpty(row.QuerySelectorAll("label .menu-key"));
            Assert.NotNull(row.QuerySelector("button"));   // app.js presses the row's first button
        }
        // the rail's Details popover is a popup list with keys of its own: the side menu's keys are not drawn in it
        using BunitContext rail = NewContext();
        (IRenderedComponent<SideNav> railNav, _) = OnAnItem(rail, expanded: false);
        railNav.Find(".nav-details-icon").Click();
        railNav.WaitForElement(".nav-item-meta .kv", Wait);
        Assert.Empty(railNav.FindAll(".nav-item-meta .menu-key"));
    }

    [Fact(DisplayName = "The worklog's kind pills, who and the outline entries Description and Days end with their keys, from the fixed texts of the book")]
    public void WorklogControlsHaveKeys()
    {
        using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = OnAnItem(ctx);
        nav.WaitForElement(".nav-worklog .nav-pills", Wait);

        foreach (string kind in WorklogFilters.Kinds)
        {
            AngleSharp.Dom.IElement pill = nav.FindAll(".nav-worklog .nav-pills .nav-pill").Single(p => Regex.Replace(p.TextContent, @"\[[a-z]+\]$", "").Trim() == kind);
            Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Item][kind], pill.QuerySelector(".menu-key")?.GetAttribute("data-menu-key"));
        }
        Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Item]["who"], KeyOf(nav.FindAll(".nav-worklog .field > label").Single(l => l.TextContent.StartsWith("who"))));
        Assert.Matches(@"^Add entry\s*\[[a-z]+\]$", nav.Find(".nav-worklog .nav-add").TextContent.Trim());
    }

    [Fact(DisplayName = "Every key the side menu can draw has its text in the book's list for its page, and each list gives every entry its own letters-only key")]
    public void EveryDrawnTextIsInTheBook()
    {
        // the literal texts of every MenuKey in the app's markup, and the lists the others take their texts from
        string root = AppContext.BaseDirectory;
        while (root is not null && !Directory.Exists(Path.Combine(root, "TaskManager", "Components"))) root = Path.GetDirectoryName(root)!;
        HashSet<string> texts = [];
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "TaskManager", "Components"), "*.razor", SearchOption.AllDirectories))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "<MenuKey Text=\"([^\"@]+)\"")) texts.Add(m.Groups[1].Value);
        Assert.True(texts.Count >= 25, "found only " + texts.Count + " literal key texts");
        HashSet<string> everywhere = [.. MenuKeyBook.All.Values.SelectMany(l => l)];
        Assert.All(texts, t => Assert.Contains(t, everywhere));
        Assert.All(WorklogFilters.Kinds, k => Assert.Contains(k, MenuKeyBook.All[MenuKeyBook.Item]));
        Assert.All(PromptFinder.Kinds.Where(k => k.Label != "replies"), k => Assert.Contains(k.Label, MenuKeyBook.All[MenuKeyBook.Chat]));
        Assert.Contains("replies", MenuKeyBook.All[MenuKeyBook.Chat]);

        foreach ((string menu, IReadOnlyList<string> list) in MenuKeyBook.All)
        {
            Assert.True(list.Count == list.Select(t => t.ToLowerInvariant()).Distinct().Count(), menu + " lists a text twice: equal texts tell nothing apart");   // so neither would get a key
            IReadOnlyDictionary<string, string?> keys = MenuKeyBook.KeysOf[menu];
            Assert.All(list, t => Assert.Matches("^[a-z]+$", keys[t] ?? throw new Xunit.Sdk.XunitException($"{menu}: \"{t}\" has no key")));   // letters first: no entry needs a digit
            Assert.Equal(list.Count, list.Select(t => keys[t]).Distinct().Count());   // two entries shown together never share a key
        }
    }

    [Fact(DisplayName = "The side menu reads its keys from the list of the page it tracks: the board's, a work item's, an examined item's, a chat's or the settings pages'")]
    public void EachPageHasItsOwnList()
    {
        using BunitContext item = NewContext();
        (IRenderedComponent<SideNav> itemNav, _) = OnAnItem(item);
        Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Item]["Settings"], itemNav.Find("button[aria-label=Settings] .menu-key").GetAttribute("data-menu-key"));
        Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Item]["Add entry"], itemNav.Find(".nav-add .menu-key").GetAttribute("data-menu-key"));

        // leaving the item page for the board: the entries the two pages share read the board's keys again
        using BunitContext board = NewContext();
        repo.CreateItem("on the board");
        board.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> boardNav = board.Render<SideNav>();
        Assert.Equal(MenuKeyBook.Keys["New work item"], boardNav.Find("[data-ctrl-n=item] .menu-key").GetAttribute("data-menu-key"));
        board.Services.GetRequiredService<NavigationManager>().NavigateTo("item/1");
        boardNav.WaitForAssertion(() => Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Item]["Settings"], boardNav.Find("button[aria-label=Settings] .menu-key").GetAttribute("data-menu-key")), Wait);
        board.Services.GetRequiredService<NavigationManager>().NavigateTo("");
        boardNav.WaitForAssertion(() => Assert.Equal(MenuKeyBook.Keys["Settings"], boardNav.Find("button[aria-label=Settings] .menu-key").GetAttribute("data-menu-key")), Wait);
    }

    [Fact(DisplayName = "The settings pages' outline entries end with their keys, for the General tab's groups and the chat settings' sections")]
    public void SettingsOutlineHasKeys()
    {
        using BunitContext ctx = NewContext(new ChatSession(new FakeAcpAgent()));
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("settings");
        ctx.Render<SettingsPage>();
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        nav.WaitForElement(".nav-settings-outline .nav-out", Wait);
        Assert.All(nav.FindAll(".nav-settings-outline .nav-out"), b =>
            Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.SettingsPage][Regex.Replace(b.TextContent, @"\[[a-z]+\]$", "").Trim()], b.QuerySelector(".menu-key")?.GetAttribute("data-menu-key")));

        using BunitContext chat = NewContext(new ChatSession(new FakeAcpAgent()));
        chat.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        chat.Services.GetRequiredService<NavigationManager>().NavigateTo("chat-settings");
        chat.Render<ChatSettingsPage>();
        IRenderedComponent<SideNav> chatNav = chat.Render<SideNav>();
        chatNav.WaitForElement(".nav-settings-outline .nav-out", Wait);
        Assert.All(chatNav.FindAll(".nav-settings-outline .nav-out"), b =>
            Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.SettingsPage][Regex.Replace(b.TextContent, @"\[[a-z]+\]$", "").Trim()], b.QuerySelector(".menu-key")?.GetAttribute("data-menu-key")));
    }

    [Fact(DisplayName = "The chat menus end with keys: each event type, the search box and New chat")]
    public async Task ChatMenusHaveKeys()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession session = new(agent);
        await using BunitContext ctx = NewContext(session);
        MenuKeyBook book = new(ctx.Services.GetRequiredService<SettingsStore>()) { Context = MenuKeyBook.Chat };   // what the side menu sets for a chat pane
        IRenderedComponent<ChatFilters> filters = ctx.Render<ChatFilters>(p => p.AddCascadingValue(book));
        foreach ((string _, string label) in PromptFinder.Kinds)
        {
            AngleSharp.Dom.IElement kind = filters.FindAll(".ov-kinds button").Single(b => Regex.Replace(b.TextContent, @"\[[a-z]+\]$", "").Trim() == label);
            Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Chat][label], kind.QuerySelector(".menu-key")?.GetAttribute("data-menu-key"));
        }
        Assert.NotNull(filters.Find(".ov-search-row input.ov-search"));
        Assert.Equal(MenuKeyBook.KeysOf[MenuKeyBook.Chat]["find"], filters.Find(".ov-search-row .menu-key").GetAttribute("data-menu-key"));

        IRenderedComponent<ChatList> list = ctx.Render<ChatList>(p => p.AddCascadingValue(book));
        Assert.Matches(@"^New chat\s*\[[a-z]+\]$", list.Find(".ov-new").TextContent.Trim());
    }

    private static JsonElement Run(string scenario) => JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness(scenario)).RootElement;
    private static string[] Clicks(JsonElement r, string entry) => [.. r.GetProperty("clicks").GetProperty(entry).EnumerateArray().Select(c => c.GetString()!)];

    [Fact(DisplayName = "Typing a Details key presses the row's dropdown and the search key puts the cursor in the box")]
    public void KeysOpenFocusAndPick()
    {
        JsonElement r = Run("menukey-row");
        Assert.Equal(["click"], Clicks(r, "fe"));   // the row's first button: its dropdown opens
        Assert.Empty(Clicks(r, "sx"));              // a text box is focused, not pressed
        Assert.True(r.GetProperty("focused").GetBoolean());
    }

    private static string Css()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "app.css")) + "\n" + File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "chat.css"));
    }

    [Fact(DisplayName = "A key takes the text colour of the control it sits on, so on a red pill it is as black as the text")]
    public void KeyInheritsTheControlsColour()
    {
        string css = Css();
        Match key = Regex.Match(css, @"\n\s*\.menu-key\s*\{([^}]*)\}");
        Assert.True(key.Success);
        Assert.Matches(@"color:\s*inherit\s*;", key.Groups[1].Value);
        Assert.DoesNotContain("opacity", key.Groups[1].Value);   // no dimming of its own
        Assert.DoesNotMatch(@"\.menu-key[^{}]*\{[^}]*color:\s*var\(--ink-2\)", css);
    }

    [Fact(DisplayName = "Red fills only ever carry black text: the text on --alert-fill is the dark on-fill colour in every theme, and nothing red is filled with white text")]
    public void RedFillsCarryBlackText()
    {
        string css = Css();
        // every theme says what text goes on a red fill: the dark one, the same as on every pastel fill
        MatchCollection themes = Regex.Matches(css, @"--alert-fill:\s*#[0-9a-f]{6};\s*--on-alert:\s*var\(--on-fill\);");
        Assert.Equal(4, themes.Count);   // light, dark, Novita, Ayu Mirage
        Assert.DoesNotMatch(@"--on-alert:\s*#", css);   // no white (or any hex of its own)

        // every rule that fills with a red (--alert / --alert-fill) as a background names --on-alert for its text, none a white or a grey
        foreach (Match rule in Regex.Matches(css, @"([^{}]+)\{([^{}]*background(?:-color)?:\s*var\(--alert(?:-fill)?\)[^{}]*)\}"))
        {
            string body = rule.Groups[2].Value;
            if (Regex.IsMatch(body, @"(^|;)\s*color:")) Assert.Matches(@"(^|;)\s*color:\s*var\(--on-alert\)", body);
        }
        Assert.Matches(@"\.nav-btn\.nav-new\s*\{[^}]*background:\s*var\(--alert-fill\);[^}]*color:\s*var\(--on-alert\)", css);
        Assert.Matches(@"#blazor-error-ui\s*\{[^}]*background:\s*var\(--alert-fill\);[^}]*color:\s*var\(--on-alert\)", css);
        Assert.Matches(@"\.win-btn\.win-close:hover[^{]*\{[^}]*background:\s*var\(--alert-fill\);[^}]*color:\s*var\(--on-alert\)", css);
        Assert.DoesNotMatch(@"\.win-btn\.win-close[^{]*\{[^}]*color:\s*(#fff|rgba\(255)", css);   // the window's red close button no longer has a white cross
        Assert.DoesNotMatch(@"\.strip-dot\.marked\s*\{[^}]*background:\s*var\(--alert\)\s*;", css);
    }
}
