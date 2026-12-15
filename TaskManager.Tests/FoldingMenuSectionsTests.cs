using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>#wi215 1.5: every foldable section of the side menu starts folded; a section the user opens stays open, saved in the user settings.</summary>
public sealed class FoldingMenuSectionsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-fold-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private BunitContext NewContext(bool chat = false)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        if (chat) ctx.Services.AddSingleton(new ChatSession(new FakeAcpAgent()));   // the chat settings form's window chat
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        return ctx;
    }

    private static WorklogActions Actions() => new(() => { }, () => { }, () => { }, () => { }, () => { }, () => { });

    /// <summary>The side menu on a work item, expanded, with a worklog of two days and an outline of two headings.</summary>
    private static IRenderedComponent<SideNav> OnAnItem(BunitContext ctx, bool expanded = true)
    {
        int id = 1;
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{id}");
        WorklogActions actions = Actions();
        ui.OpenWorklog(actions);
        ui.SetWorklogDays([new WorklogDay(new DateTime(2026, 12, 3), "3 Dec", 2), new WorklogDay(new DateTime(2026, 12, 4), "4 Dec", 1)], actions);
        ui.SetOutline(new object(), null, [new OutlineEntry(2, "Why", "why"), new OutlineEntry(2, "What", "what")]);
        ui.SetMenuExpanded(expanded);   // before the menu is drawn: a change after it would redraw it, and a click made meanwhile would reach a menu that is then replaced
        return ctx.Render<SideNav>();
    }

    [Fact(DisplayName = "On a fresh settings file the board menu's Organise, Filters and Hidden sections start folded")]
    public void BoardSectionsStartFolded()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForAssertion(() => Assert.Equal(["organise", "filters", "hidden"], nav.FindAll(".nav-sec-h").Select(h => h.GetAttribute("data-sec"))), Wait);
        Assert.All(nav.FindAll(".nav-sec-h"), h => Assert.Equal("false", h.GetAttribute("aria-expanded")));
        Assert.All(nav.FindAll(".nav-sec-body"), b => Assert.True(b.HasAttribute("hidden")));
    }

    // #wi265 1.5 (n1062): both menus start collapsed on a fresh settings file; the right one is drawn only when a section is dragged to it
    [Fact(DisplayName = "On a fresh settings file both side menus start collapsed: the left one folded and the right one not drawn")]
    public void BothMenusStartCollapsed()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> left = ctx.Render<SideNav>();
        IRenderedComponent<SideNav> right = RightMenu(ctx);

        Assert.False(ctx.Services.GetRequiredService<UiService>().MenuExpanded);
        Assert.Null(ctx.Services.GetRequiredService<UiService>().RightMenuShown);
        Assert.Empty(left.FindAll("nav.side.expanded"));
        Assert.Empty(right.FindAll("nav"));
    }

    // #wi265 1.5 (n1062): a right menu that holds a section still starts hidden; Ctrl+Shift+> shows it, and a drop on it shows it too
    [Fact(DisplayName = "A right menu holding sections starts hidden, and Ctrl+Shift+> or a drop on it shows it")]
    public async Task RightMenuHoldingSectionsStartsHidden()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<SettingsStore>().SetMenuSectionSide("days", true);
        IRenderedComponent<SideNav> left = OnAnItem(ctx);
        IRenderedComponent<SideNav> right = RightMenu(ctx);
        left.WaitForAssertion(() => Assert.Equal(["outline"], Sections(left)), Wait);
        Assert.Empty(right.FindAll("nav"));   // days is on the right, but the menu starts hidden

        await right.InvokeAsync(() => ctx.Services.GetRequiredService<UiService>().ToggleRightMenu());   // Ctrl+Shift+>
        right.WaitForAssertion(() => Assert.Equal(["days"], Sections(right)), Wait);
        await right.InvokeAsync(() => ctx.Services.GetRequiredService<UiService>().ToggleRightMenu());   // hidden again
        right.WaitForAssertion(() => Assert.Empty(right.FindAll("nav")), Wait);

        // a section dragged onto the hidden right menu: shown while dragged, and still shown after the drop
        await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=outline]").DragStart());
        right.WaitForAssertion(() => Assert.NotNull(right.Find("nav.side-right")), Wait);
        await right.InvokeAsync(() => right.Find("nav.side-right").Drop());
        right.WaitForAssertion(() => Assert.Contains("outline", Sections(right)), Wait);
        Assert.NotNull(right.Find("nav.side-right"));
    }

    [Fact(DisplayName = "On a work item the side menu's Days and Outline sections start folded")]
    public void ItemSectionsStartFolded()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OnAnItem(ctx);

        nav.WaitForAssertion(() => Assert.Equal("false", nav.Find(".nav-sec-h[data-sec=days]").GetAttribute("aria-expanded")), Wait);
        Assert.Equal("false", nav.Find(".nav-sec-h[data-sec=outline]").GetAttribute("aria-expanded"));
        Assert.Empty(nav.FindAll(".nav-day"));   // a folded section draws nothing under its header
        Assert.Empty(nav.FindAll(".nav-out"));
        Assert.Single(nav.FindAll(".nav-add"));   // the Worklog block's Add entry is not in a fold
    }

    [Fact(DisplayName = "A side menu section the user opens is saved in the user settings and is open again next time")]
    public async Task OpenedSectionIsSaved()
    {
        repo.CreateItem("one");
        using (BunitContext ctx = NewContext())
        {
            IRenderedComponent<SideNav> nav = OnAnItem(ctx);
            await nav.InvokeAsync(() => nav.Find(".nav-sec-h[data-sec=days]").Click());
            nav.WaitForAssertion(() => Assert.Equal(2, nav.FindAll(".nav-day").Count), Wait);
            Assert.Empty(nav.FindAll(".nav-out"));   // only the section clicked opens
            ctx.Services.GetRequiredService<SettingsStore>().Flush();   // the app's debounced write, now
        }

        Assert.True(new SettingsStore(settingsFile).MenuSectionOpen("days"));
        using BunitContext again = NewContext();
        IRenderedComponent<SideNav> next = OnAnItem(again);
        next.WaitForAssertion(() => Assert.Equal("true", next.Find(".nav-sec-h[data-sec=days]").GetAttribute("aria-expanded")), Wait);
        Assert.Equal(2, next.FindAll(".nav-day").Count);
        Assert.Equal("false", next.Find(".nav-sec-h[data-sec=outline]").GetAttribute("aria-expanded"));
    }

    [Fact(DisplayName = "With Days folded the Description jump button is still shown")]
    public void DescriptionJumpStaysWithDaysFolded()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("item/1");
        WorklogActions actions = Actions();
        ui.OpenWorklog(actions);
        ui.SetWorklogDays([new WorklogDay(new DateTime(2026, 12, 4), "4 Dec", 1), new WorklogDay(DateTime.MinValue, "Description", 0, WorklogDay.DescriptionEntry)], actions);
        ui.SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForAssertion(() => Assert.Equal("false", nav.Find(".nav-sec-h[data-sec=days]").GetAttribute("aria-expanded")), Wait);
        Assert.Equal("Description", nav.Find(".nav-day-description").ChildNodes[0].TextContent);   // its text (the key [de] follows it, #wi284)   // outside the fold
        Assert.Empty(nav.FindAll(".nav-day:not(.nav-day-description)"));   // the days themselves stay folded
    }

    // #wi215 n996 (owner, 4 Dec): Description and Days are the feed's outline: one block below Add entry, divided from it by the dotted line used above Settings.
    [Fact(DisplayName = "Description and Days sit below Add entry in the feed outline, divided from it by a dotted line")]
    public void FeedOutlineBelowAddEntry()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("item/1");
        WorklogActions actions = Actions();
        ui.OpenWorklog(actions);
        ui.SetWorklogDays([new WorklogDay(new DateTime(2026, 12, 4), "4 Dec", 1), new WorklogDay(DateTime.MinValue, "Description", 0, WorklogDay.DescriptionEntry)], actions);
        ui.SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForElement(".nav-feed-outline", Wait);
        AngleSharp.Dom.IElement block = nav.Find(".nav-feed-outline");
        Assert.NotNull(block.QuerySelector(".nav-day-description"));
        Assert.NotNull(block.QuerySelector(".nav-sec-h[data-sec=days]"));
        Assert.Null(block.QuerySelector(".nav-add"));
        Assert.Single(nav.FindAll(".nav-worklog > .nav-add-menu + .nav-feed-outline"));   // right after Add entry, in the Worklog block

        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string css = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "app.css"));
        Assert.Matches(@"\.nav-feed-outline\s*\{[^}]*border-top:\s*2px dashed var\(--line-soft\)", css);   // the line above Settings
    }

    // #wi215 1.21 (n1004, owner, 4 Dec): the worklog's filter chips were all yellow; each takes the colour its kind of entry has in the feed, from the same class the feed's rows carry.
    [Fact(DisplayName = "Each worklog filter chip is coloured like its kind of entry in the feed, on and off")]
    public void WorklogChipsTakeTheirKindsColour()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OnAnItem(ctx);
        nav.WaitForElement(".nav-worklog .nav-pills", Wait);

        foreach (string kind in WorklogFilters.Kinds)
        {
            AngleSharp.Dom.IElement chip = nav.FindAll(".nav-worklog .nav-pills .nav-pill").Single(p => System.Text.RegularExpressions.Regex.Replace(p.TextContent, @"\[[a-z]+\]$", "").Trim() == kind);
            Assert.Contains("kind-" + kind.ToLowerInvariant(), chip.ClassList);
            Assert.Contains("wk-chip", chip.ClassList);
        }

        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string css = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "app.css"));
        foreach (string kind in WorklogFilters.Kinds)   // one colour per kind, from the theme's variables (no hex of its own)
            Assert.Matches(@"\.kind-" + kind.ToLowerInvariant() + @"\s*\{\s*--kind:[^}#]*var\(--[a-z]+\)[^}#]*\}", css);
        // #wi215 1.24 (n1011): solid only, like the Details pills: the kind's fill with dark text, no inner dot; off is the same pill dimmed, on is full
        Assert.DoesNotMatch(@"\.wk-chip::before", css);
        Assert.Matches(@"\.wk-chip\s*\{[^}]*background:\s*var\(--kind\);[^}]*color:\s*var\(--on-fill\);[^}]*opacity:\s*\.45", css);
        Assert.Matches(@"\.wk-chip\.is-sel\s*\{[^}]*opacity:\s*1", css);
    }

    // #wi215 1.24 (n1011, owner 4 Dec): "Solid coloring only": the Worklog tab had a grey border on its yellow fill, the chips an outline in their colour; a pill is one fill, no border of another colour.
    [Fact(DisplayName = "Every pill in the side menu and the feed is a solid fill with no border of another colour")]
    public void PillsAreSolidWithoutBorders()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string css = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "app.css"));
        // every rule for a chosen pill (.is-sel: the item's Worklog tab, a nav entry, an on filter), the menu's dropdown and date pills, and the agent's chip
        System.Text.RegularExpressions.MatchCollection rules = System.Text.RegularExpressions.Regex.Matches(css, @"(?<sel>[^{}]*(\.is-sel|\.dd\.nav-dd|\.dates-btn|\.agent-contrib)[^{}]*)\{(?<body>[^}]*)\}");
        Assert.NotEmpty(rules);
        foreach (System.Text.RegularExpressions.Match r in rules)
        {
            string body = r.Groups["body"].Value;
            Assert.DoesNotMatch(@"(border(-color)?|--stroke):\s*[^;]*var\(--(line|kind)\)", body);   // no outline in grey (--line) or in the kind's colour round a fill
        }
        Assert.Matches(@"\.is-sel\s*\{[^}]*--stroke:\s*transparent", css);   // a segment's chosen option (the Worklog tab) is its fill only
    }

    // #wi255 1.3: a second side menu on the right. A section header is dragged from one menu to the other (HTML5 drag and drop); the side of each section is saved in the user settings.

    /// <summary>The right menu, beside the left one rendered by the test.</summary>
    private static IRenderedComponent<SideNav> RightMenu(BunitContext ctx) => ctx.Render<SideNav>(p => p.Add(n => n.Right, true));

    private static string[] Sections(IRenderedComponent<SideNav> nav) => [.. nav.FindAll(".nav-sec-h").Select(h => h.GetAttribute("data-sec") ?? "")];

    [Fact(DisplayName = "A section header dragged to the right menu moves there, is saved, and comes back on the right next time")]
    public async Task SectionDraggedToTheRightMenu()
    {
        repo.CreateItem("one");
        using (BunitContext ctx = NewContext())
        {
            IRenderedComponent<SideNav> left = OnAnItem(ctx);
            IRenderedComponent<SideNav> right = RightMenu(ctx);
            left.WaitForAssertion(() => Assert.Equal(["days", "outline"], Sections(left)), Wait);
            Assert.Empty(right.FindAll("nav"));   // no section on the right: the right menu is hidden
            Assert.Equal("true", left.Find(".nav-sec-h[data-sec=days]").GetAttribute("draggable"));

            await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=days]").DragStart());
            right.WaitForAssertion(() => Assert.NotNull(right.Find("nav.side-right")), Wait);   // while a section is dragged, the right menu is there to drop on
            await right.InvokeAsync(() => right.Find("nav.side-right").Drop());

            left.WaitForAssertion(() => Assert.Equal(["outline"], Sections(left)), Wait);
            right.WaitForAssertion(() => Assert.Equal(["days"], Sections(right)), Wait);
            await right.InvokeAsync(() => right.Find(".nav-sec-h[data-sec=days]").Click());   // it folds and opens on the right as on the left
            right.WaitForAssertion(() => Assert.Equal(2, right.FindAll(".nav-day").Count), Wait);
            Assert.Empty(left.FindAll(".nav-day"));
            ctx.Services.GetRequiredService<SettingsStore>().Flush();
        }

        Assert.True(new SettingsStore(settingsFile).MenuSectionOnRight("days"));
        using BunitContext again = NewContext();
        IRenderedComponent<SideNav> left2 = OnAnItem(again);
        IRenderedComponent<SideNav> right2 = RightMenu(again);
        Assert.Empty(right2.FindAll("nav"));   // starts hidden, though it holds days
        await right2.InvokeAsync(() => again.Services.GetRequiredService<UiService>().SetRightMenuShown(true));   // Ctrl+Shift+> opens it
        right2.WaitForAssertion(() => Assert.Equal(["days"], Sections(right2)), Wait);
        Assert.Equal(["outline"], Sections(left2));

        // and back: dropped on the left menu, the section leaves the right one; the menu Ctrl+Shift+> opened stays, empty, as a drop target
        await right2.InvokeAsync(() => right2.Find(".nav-sec-h[data-sec=days]").DragStart());
        await left2.InvokeAsync(() => left2.Find("nav.side").Drop());
        left2.WaitForAssertion(() => Assert.Equal(["days", "outline"], Sections(left2)), Wait);
        right2.WaitForAssertion(() => Assert.Empty(Sections(right2)), Wait);
        Assert.False(again.Services.GetRequiredService<SettingsStore>().MenuSectionOnRight("days"));
    }

    [Fact(DisplayName = "The board's Filters section dragged to the right menu is drawn there and not on the left")]
    public async Task BoardSectionDraggedToTheRight()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> left = ctx.Render<SideNav>();
        IRenderedComponent<SideNav> right = RightMenu(ctx);
        left.WaitForAssertion(() => Assert.Equal(["organise", "filters", "hidden"], Sections(left)), Wait);

        await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=filters]").DragStart());
        await right.InvokeAsync(() => right.Find("nav.side-right").Drop());

        left.WaitForAssertion(() => Assert.Equal(["organise", "hidden"], Sections(left)), Wait);
        right.WaitForAssertion(() => Assert.Equal(["filters"], Sections(right)), Wait);
        await right.InvokeAsync(() => right.Find(".nav-sec-h[data-sec=filters]").Click());
        right.WaitForAssertion(() => Assert.False(right.Find("#sec-filters-body").HasAttribute("hidden")), Wait);

        // the right menu shows its sections also while the left one is the icon rail
        await left.InvokeAsync(() => ctx.Services.GetRequiredService<UiService>().ToggleMenuExpanded());
        left.WaitForAssertion(() => Assert.Empty(Sections(left)), Wait);
        Assert.Equal(["filters"], Sections(right));
    }

    [Fact(DisplayName = "A drag that ends without a drop leaves the sections where they were and hides the empty right menu")]
    public async Task DragWithoutDrop()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> left = OnAnItem(ctx);
        IRenderedComponent<SideNav> right = RightMenu(ctx);
        left.WaitForAssertion(() => Assert.Equal(["days", "outline"], Sections(left)), Wait);
        await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=outline]").DragStart());
        right.WaitForAssertion(() => Assert.NotNull(right.Find("nav.side-right")), Wait);
        await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=outline]").DragEnd());
        right.WaitForAssertion(() => Assert.Empty(right.FindAll("nav")), Wait);
        Assert.Equal(["days", "outline"], Sections(left));
    }

    // #wi215 1.10: Ctrl+N (app.js) presses the side menu's button marked data-ctrl-n: Add entry while a work item's worklog is open, else New work item.

    [Fact(DisplayName = "On the board Ctrl+N's target is the side menu's New work item button")]
    public void CtrlNOnTheBoardIsNewWorkItem()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForAssertion(() => Assert.Equal("New work item", nav.Find("[data-ctrl-n=item]").GetAttribute("aria-label")), Wait);
        Assert.Empty(nav.FindAll("[data-ctrl-n=entry]"));
    }

    [Fact(DisplayName = "On the settings pages the side menu has no New work item button")]
    public void NoNewWorkItemOnTheSettingsPages()
    {
        repo.CreateItem("one");
        foreach (string page in new[] { "settings", "chat-settings" })
        {
            using BunitContext ctx = NewContext();
            ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
            ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(page);
            IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

            nav.WaitForAssertion(() => Assert.Single(nav.FindAll(".nav-view-btn")), Wait);
            Assert.Empty(nav.FindAll("[aria-label='New work item']"));
            Assert.Empty(nav.FindAll("[data-ctrl-n=item]"));
        }
    }

    // #wi257 1.2 (n1027, owner 5 Dec): on the settings pages the Settings button is pointless too; the menu lists the open page's sections instead, a click scrolls to one.
    [Fact(DisplayName = "On the settings pages the side menu shows the page's sections instead of the Settings button")]
    public void SettingsOutlineInsteadOfTheSettingsButton()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("settings");
        IRenderedComponent<SettingsPage> page = ctx.Render<SettingsPage>();
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        string[] headings = [.. page.FindAll("[data-outline] h4[id]").Select(h => h.Id!)];
        Assert.True(headings.Length is >= 3 and <= 6, string.Join(", ", headings));   // a few groups, not a row per setting
        nav.WaitForAssertion(() => Assert.Equal(headings, nav.FindAll(".nav-settings-outline .nav-out").Select(b => b.GetAttribute("data-id"))), Wait);
        Assert.Empty(nav.FindAll("button[aria-label=Settings]"));
        Assert.Empty(nav.FindAll(".nav-sec-h[data-sec=outline]"));   // not the foldable Outline section: the page's sections are the menu here

        // the chat settings page the same way, with its own sections
        using BunitContext chat = NewContext(chat: true);
        chat.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        chat.Services.GetRequiredService<NavigationManager>().NavigateTo("chat-settings");
        IRenderedComponent<ChatSettingsPage> chatPage = chat.Render<ChatSettingsPage>();
        IRenderedComponent<SideNav> chatNav = chat.Render<SideNav>();
        string[] chatHeadings = [.. chatPage.FindAll("[data-outline] h3[id]").Select(h => h.Id!)];
        Assert.True(chatHeadings.Length >= 2, string.Join(", ", chatHeadings));
        chatNav.WaitForAssertion(() => Assert.Equal(chatHeadings, chatNav.FindAll(".nav-settings-outline .nav-out").Select(b => b.GetAttribute("data-id"))), Wait);
        Assert.Empty(chatNav.FindAll("button[aria-label=Settings]"));
    }

    [Fact(DisplayName = "A click on a section of the settings outline asks the page script to scroll to that section")]
    public async Task SettingsOutlineEntryScrollsToTheSection()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("settings");
        ctx.Render<SettingsPage>();
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForElement(".nav-settings-outline .nav-out", Wait);
        AngleSharp.Dom.IElement last = nav.FindAll(".nav-settings-outline .nav-out").Last();
        string id = last.GetAttribute("data-id")!;
        await nav.InvokeAsync(() => last.Click());
        nav.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.jumpToHeading" && Equals(i.Arguments[1], id)), Wait);
    }

    [Theory(DisplayName = "On a work item Ctrl+N's target is Add entry, whose menu opens with its first entry focused")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CtrlNOnAnItemIsAddEntry(bool expanded)
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OnAnItem(ctx, expanded);

        nav.WaitForAssertion(() => Assert.Single(nav.FindAll("[data-ctrl-n=entry]")), Wait);
        await nav.InvokeAsync(() => nav.Find("[data-ctrl-n=entry]").Click());
        nav.WaitForAssertion(() => Assert.Equal("Note", nav.FindAll(".nav-add-menu [role=menuitem][tabindex='0']").Single().TextContent.Trim()), Wait);
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.focusFirst");   // the arrows then move through the entries (MenuList)
    }

    // #wi215 1.12: the feed's "who" filter starts on the app's user; a change is kept for the pane as before.

    [Fact(DisplayName = "The worklog's who filter starts on the app's user, also before that user has an entry, and a change is kept for the next item")]
    public void WhoStartsOnMe()
    {
        UiService ui = new();
        WorklogActions first = Actions();
        ui.OpenWorklog(first, null, "Ann");
        ui.SetWorklogPeople(["Claude"], first, "Ann");
        Assert.Equal("Ann", ui.WorklogFilter.Who);
        Assert.Contains("Ann", ui.WorklogPeople);   // the dropdown can show the filter

        ui.SetWorklogPeople(["Ann", "Claude"], first, "Ann");
        Assert.Equal("Ann", ui.WorklogFilter.Who);
        ui.FilterWorklog(ui.WorklogFilter with { Who = "all" });
        WorklogActions next = Actions();
        ui.OpenWorklog(next, null, "Ann");   // the same pane moves to another item
        ui.SetWorklogPeople(["Ann"], next, "Ann");
        Assert.Equal("all", ui.WorklogFilter.Who);
    }

    [Fact(DisplayName = "The app's name, once git answers, replaces the stand-in name in a who filter the user did not set")]
    public void WhoFollowsTheResolvedName()
    {
        UiService ui = new();
        WorklogActions log = Actions();
        ui.OpenWorklog(log, null, "osuser");
        ui.SetWorklogPeople(["Ann"], log, "Ann");
        Assert.Equal("Ann", ui.WorklogFilter.Who);
        Assert.DoesNotContain("osuser", ui.WorklogPeople);
    }
}
