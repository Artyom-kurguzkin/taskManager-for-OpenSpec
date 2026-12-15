using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// #wi252: the work item's fields (feature, contributors, status, priority, label, dates, since, last commit) are a "Details" section of the side menu
/// on its page, on both the Worklog and the Linked tasks tabs, editable with the same controls the header had. The section folds while the feed is
/// scrolled away from its top and unfolds near the top again, unless it was folded by hand.
/// </summary>
public sealed class ShowingItemFieldsInTheSideMenuTests : IDisposable
{
    private readonly DemoRepo main = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-itemmeta-" + Guid.NewGuid().ToString("N")[..8] + ".json");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    public void Dispose()
    {
        main.Dispose();
        try { File.Delete(settingsFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private BunitContext NewContext()
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(main.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    /// <summary>The item's page and the expanded side menu, as the window shows them on item/{id}.</summary>
    private (IRenderedComponent<SideNav> Nav, IRenderedComponent<WorkItemPage> Page) Open(BunitContext ctx, int item, bool sectionOpen = true, bool expanded = true)
    {
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{item}");
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ui.SetMenuExpanded(expanded);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        if (!sectionOpen) settings.ToggleMenuSection(SideNav.DetailsFolded);   // a fresh settings file has the section open
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        nav.WaitForElement(expanded ? ".nav-item-meta" : ".nav-details-icon", Wait);
        return (nav, page);
    }

    private static bool Unfolded(IRenderedComponent<SideNav> nav) =>
        nav.FindAll(".nav-item-meta .nav-sec-body:not([hidden]) .status-field").Count == 1;

    [Fact(DisplayName = "The work item's fields are in the side menu's Details section, not in the page's header")]
    public async Task FieldsAreInTheSideMenu()
    {
        int item = main.CreateItem("Fields in the menu");
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, IRenderedComponent<WorkItemPage> page) = Open(ctx, item);

        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);
        foreach (string field in new[] { "feature", "contributors", "status", "priority", "label", "dates" })
            Assert.Contains(nav.FindAll(".nav-item-meta .kv > label"), l => System.Text.RegularExpressions.Regex.Replace(l.TextContent, @"\[[a-z]+\]$", "").Trim() == field);
        Assert.Empty(page.FindAll(".head.kvs"));
        Assert.Equal($"#wi{item}", page.Find(".head h2.num").TextContent.Trim());   // the number and the title stay in the header
    }

    // #wi265 1.1 (n1035): the Details are one component with the examine panel's, so the item page shows the 14-day activity sparkline too.
    [Fact(DisplayName = "The Details section shows the item's activity sparkline under a Summary heading")]
    public async Task DetailsShowTheSparkline()
    {
        int item = main.CreateItem("Busy");
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = Open(ctx, item);

        nav.WaitForAssertion(() => Assert.NotEmpty(nav.FindAll(".nav-item-meta .ex-velocity svg polyline")), Wait);
        Assert.Equal(14, nav.Find(".nav-item-meta .ex-velocity svg polyline").GetAttribute("points")!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains(nav.FindAll(".nav-item-meta .ex-sec"), h => h.TextContent.Trim() == "Summary");
    }

    [Fact(DisplayName = "The Details section shows on the Linked tasks tab too")]
    public async Task FieldsShowOnTheLinkedTab()
    {
        int item = main.CreateItem("Both tabs");
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, IRenderedComponent<WorkItemPage> page) = Open(ctx, item);

        await page.InvokeAsync(() => page.Find("input[name='item-view'][value='linked']").Change(true));

        page.WaitForElement(".view-linked", Wait);
        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);
    }

    [Fact(DisplayName = "A field edited in the side menu's Details section is written to the work item")]
    public async Task EditingInTheMenuWrites()
    {
        int item = main.CreateItem("Edit me");
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(WorkItemsApi.SetContributors(item, ["Ann", "Bob"]).Success);
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = Open(ctx, item);
        nav.WaitForAssertion(() => Assert.Equal(2, nav.FindAll(".nav-item-meta .contributors span.chip.x").Count), Wait);

        await nav.InvokeAsync(() => nav.FindAll(".nav-item-meta .contributors span.chip.x").First(c => c.TextContent.Trim() == "Bob").Click());

        nav.WaitForAssertion(() =>
        {
            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            Assert.Equal(["Ann"], WorkItemsApi.Get(item)!.Contributors);
        }, Wait);
        nav.WaitForAssertion(() => Assert.Single(nav.FindAll(".nav-item-meta .contributors span.chip.x")), Wait);   // the menu shows the change
    }

    [Fact(DisplayName = "The Details contributors show saved persons only, not the item's agent, and carry no agent review chip")]
    public async Task TheAgentIsNotAContributorInDetails()
    {
        int item = main.CreateItem("Agent worked here");
        using (OpenSpecStoreApi.InRepo(main.Path))
        {
            Assert.True(WorkItemsApi.SetContributors(item, ["Ann"]).Success);
            Assert.True(WorkItemsApi.StampAgent(item, "Claude wi9g").Success);
        }
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = Open(ctx, item);
        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);

        IElement contributors = nav.Find(".nav-item-meta .kv.contributors");
        Assert.Equal(["Ann"], contributors.QuerySelectorAll(".chip").Select(c => c.TextContent.Trim()));
        Assert.DoesNotContain("Claude wi9g", contributors.TextContent);

        Assert.Empty(nav.FindAll(".nav-item-meta .agent-chip"));   // no agent row in Details (owner, 5 Dec): the board marks agent work reviewed
        Assert.DoesNotContain("Claude wi9g", nav.Find(".nav-item-meta .kv.contributors").TextContent);
    }

    [Fact(DisplayName = "The page watches the top of its feed with one script call")]
    public async Task ThePageWatchesTheFeedTop()
    {
        int item = main.CreateItem("Watched");
        await using BunitContext ctx = NewContext();
        (_, IRenderedComponent<WorkItemPage> page) = Open(ctx, item);

        page.WaitForAssertion(() => Assert.Single(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.watchFeedTop"), Wait);
        Assert.Single(page.FindAll(".feed-top"));
    }

    [Fact(DisplayName = "Scrolling the feed away from its top folds the Details section, and back near the top unfolds it")]
    public async Task ScrollingFoldsAndUnfolds()
    {
        int item = main.CreateItem("Scroll me");
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, IRenderedComponent<WorkItemPage> page) = Open(ctx, item);
        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);

        await page.InvokeAsync(() => page.Instance.FeedTopChanged(true));
        nav.WaitForAssertion(() => Assert.False(Unfolded(nav)), Wait);
        Assert.False(ctx.Services.GetRequiredService<SettingsStore>().MenuSectionOpen(SideNav.DetailsFolded));   // the saved choice is not changed by a scroll

        await page.InvokeAsync(() => page.Instance.FeedTopChanged(false));
        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);
    }

    [Fact(DisplayName = "A Details section folded by hand stays folded when the feed comes back to its top")]
    public async Task FoldedByHandStaysFolded()
    {
        int item = main.CreateItem("Folded by hand");
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, IRenderedComponent<WorkItemPage> page) = Open(ctx, item);
        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);

        await nav.InvokeAsync(() => nav.Find(".nav-item-meta .nav-sec-h").Click());
        nav.WaitForAssertion(() => Assert.False(Unfolded(nav)), Wait);
        await page.InvokeAsync(() => page.Instance.FeedTopChanged(true));
        await page.InvokeAsync(() => page.Instance.FeedTopChanged(false));

        nav.WaitForAssertion(() => Assert.False(Unfolded(nav)), Wait);
    }

    [Fact(DisplayName = "A click on the Details header unfolds the section the scroll folded, and keeps it open")]
    public async Task AClickUnfoldsWhatTheScrollFolded()
    {
        int item = main.CreateItem("Open again");
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, IRenderedComponent<WorkItemPage> page) = Open(ctx, item);
        await page.InvokeAsync(() => page.Instance.FeedTopChanged(true));
        nav.WaitForAssertion(() => Assert.False(Unfolded(nav)), Wait);

        await nav.InvokeAsync(() => nav.Find(".nav-item-meta .nav-sec-h").Click());

        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);
        Assert.False(ctx.Services.GetRequiredService<SettingsStore>().MenuSectionOpen(SideNav.DetailsFolded));
    }

    [Fact(DisplayName = "The Details section starts open on a first visit and is the only open section; a fold by hand is saved")]
    public async Task DetailsStartsOpen()
    {
        int item = main.CreateItem("First visit");
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = Open(ctx, item);

        nav.WaitForAssertion(() => Assert.True(Unfolded(nav)), Wait);
        Assert.Equal("details", Assert.Single(nav.FindAll(".nav-sec-h.is-open")).GetAttribute("data-sec"));   // every other section starts folded
        Assert.Empty(ctx.Services.GetRequiredService<SettingsStore>().Current.OpenMenuSections ?? []);

        await nav.InvokeAsync(() => nav.Find(".nav-item-meta .nav-sec-h").Click());
        nav.WaitForAssertion(() => Assert.False(Unfolded(nav)), Wait);
        Assert.True(ctx.Services.GetRequiredService<SettingsStore>().MenuSectionOpen(SideNav.DetailsFolded));   // remembered
    }

    [Fact(DisplayName = "On the collapsed rail a Details icon opens the item's fields as a popover, with the same editors")]
    public async Task TheRailHasADetailsIcon()
    {
        int item = main.CreateItem("Rail me");
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(WorkItemsApi.SetContributors(item, ["Ann", "Bob"]).Success);
        await using BunitContext ctx = NewContext();
        (IRenderedComponent<SideNav> nav, _) = Open(ctx, item, expanded: false);
        Assert.Empty(nav.FindAll(".nav-item-meta"));   // no section on the rail
        Assert.Empty(nav.FindAll(".status-field"));

        await nav.InvokeAsync(() => nav.Find(".nav-details-icon").Click());

        nav.WaitForAssertion(() => Assert.Single(nav.FindAll(".menu-pop .nav-item-meta .status-field")), Wait);
        nav.WaitForAssertion(() => Assert.Equal(2, nav.FindAll(".menu-pop .contributors span.chip.x").Count), Wait);
        await nav.InvokeAsync(() => nav.FindAll(".menu-pop .contributors span.chip.x").First(c => c.TextContent.Trim() == "Bob").Click());
        nav.WaitForAssertion(() =>
        {
            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            Assert.Equal(["Ann"], WorkItemsApi.Get(item)!.Contributors);
        }, Wait);
        nav.WaitForAssertion(() => Assert.Single(nav.FindAll(".menu-pop .contributors span.chip.x")), Wait);   // the popover shows the change
    }

    [Fact(DisplayName = "The rail has no Details icon where no work item page is open")]
    public async Task NoDetailsIconWithoutAnItem()
    {
        await using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(false);

        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        Assert.Empty(nav.FindAll(".nav-details-icon"));
    }

    // #wi258 n1000 (owner, 4 Dec): a new work item is dated today, start and due, whoever makes it: the app's New work item and an agent's brief take the same road (NewItems.CreateNew).
    [Fact(DisplayName = "A new work item starts and is due today, made by the app or by an agent; an existing item keeps its dates")]
    public async Task ANewItemIsDatedToday()
    {
        int older = main.CreateItem("Made before");
        await using BunitContext ctx = NewContext();
        (bool ok, string message, int made) = await ctx.Services.GetRequiredService<Workspace>().CreateItem();
        Assert.True(ok, message);
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        WorkItems.PublicDTOs.CreatedWorkItem brief = WorkItemsApi.CreateFromBrief(new("By an agent", new string('w', 60), "- It changes.", null, null, "Backlog", null, null, null, null, null, null), "Claude test");
        Assert.True(brief.Id > 0, brief.Message);
        foreach (int id in new[] { made, brief.Id })
        {
            WorkItems.PublicDTOs.WorkItem item = WorkItemsApi.Get(id)!;
            Assert.Equal((today, today), (item.Started, item.Due));
        }
        Assert.Equal((null, null), (WorkItemsApi.Get(older)!.Started, WorkItemsApi.Get(older)!.Due));
    }
}
