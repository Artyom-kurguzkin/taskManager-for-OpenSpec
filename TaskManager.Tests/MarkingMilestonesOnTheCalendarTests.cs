using System.Globalization;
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
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi274 (decision #n1175): clicking a sprint line of the calendar offers "New milestone on the day"; choosing it makes a work item due that day with the milestone flag (x-rtm.milestone), opened for its
/// title as a new item is. A milestone is a diamond on its due day on the calendar and a small diamond before its title on the board, the list and the calendar's items; the item's Details have a toggle for it.
/// </summary>
public sealed class MarkingMilestonesOnTheCalendarTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-milestones-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static DateOnly D(string day) => DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);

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

    private IRenderedComponent<BoardPage> BoardIn(BunitContext ctx, string view, Func<BoardOptions, BoardOptions>? options = null)
    {
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.SaveBoard(repo.Path, (options ?? (o => o))(settings.Board(repo.Path) with { View = view }));
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement(view switch { "calendar" => ".rm-grid", "list" => ".tbl-wrap", _ => ".card, .board" }, Wait);
        return page;
    }

    private void Sprints(string length, string start)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.SetSprints(length, D(start)).Success);
        BoardConfigCache.Current();
    }

    private int Milestone(string title, string due)
    {
        int id = repo.CreateItem(title);
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.SetDue(id, D(due)).Success);
        Assert.True(WorkItemsApi.SetMilestone(id, true).Success);
        return id;
    }

    [Fact(DisplayName = "Clicking a sprint line of the calendar offers a new milestone on its day, with a letter key, and hovering the line names the day")]
    public async Task ClickingALineOffersAMilestone()
    {
        Sprints("2w", "2026-12-02");
        using BunitContext ctx = NewContext();
        IRenderedComponent<BoardPage> page = BoardIn(ctx, "calendar", o => o with { CalendarAt = D("2026-12-01") });
        page.WaitForElement(".rm-sprints i", Wait);
        AngleSharp.Dom.IElement line = page.Find(".rm-sprints i[data-sprint='2026-12-16']");
        Assert.Contains("16 Dec 2026", line.GetAttribute("data-hint"));   // the hover

        await page.InvokeAsync(() => line.Click());

        page.WaitForElement(".menu-pop", Wait);
        AngleSharp.Dom.IElement entry = Assert.Single(page.FindAll(".menu-pop [role=menuitem]"));
        Assert.Equal("New milestone on 16 Dec 2026", entry.TextContent.Trim());
        Assert.False(string.IsNullOrEmpty(entry.GetAttribute("data-key")), "the entry has a letter key");
    }

    [Fact(DisplayName = "Choosing the milestone makes a work item due on that day, flagged as a milestone and not started, and opens it for its title")]
    public async Task ChoosingItMakesTheItem()
    {
        Sprints("2w", "2026-12-02");
        using BunitContext ctx = NewContext();
        IRenderedComponent<BoardPage> page = BoardIn(ctx, "calendar", o => o with { CalendarAt = D("2026-12-01") });
        page.WaitForElement(".rm-sprints i", Wait);
        await page.InvokeAsync(() => page.Find(".rm-sprints i[data-sprint='2026-12-16']").Click());
        page.WaitForElement(".menu-pop", Wait);

        await page.InvokeAsync(() => page.Find(".menu-pop [role=menuitem]").Click());

        WorkItem made = default!;
        page.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
            made = Assert.Single(WorkItemsApi.GetAll(includeHidden: true));
            Assert.True(made.Milestone);   // the item is made, dated and flagged by one command: wait for it
        }, Wait);
        Assert.True(made.Milestone);
        Assert.Equal(D("2026-12-16"), made.Due);
        Assert.Null(made.Started);
        Assert.Equal("New work item", made.Title);
        page.WaitForAssertion(() => Assert.EndsWith($"item/{made.Id}", ctx.Services.GetRequiredService<NavigationManager>().Uri), Wait);   // opened, as a new item is
        Assert.Equal(made.Id, ctx.Services.GetRequiredService<UiService>().JustCreated);   // for its title
        Assert.Contains(repo.Events(made.Id), e => e.Kind == "milestone");
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".menu-pop")), Wait);
    }

    [Fact(DisplayName = "The calendar draws a milestone as a diamond on its due day instead of a bar, and an ordinary dated item still as a bar")]
    public void TheCalendarDrawsADiamond()
    {
        int ms = Milestone("Ship it", "2026-12-16");
        int bar = repo.CreateItem("A stretch of work");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetDates(bar, D("2026-12-07"), D("2026-12-11")).Success);
        using BunitContext ctx = NewContext();
        IRenderedComponent<BoardPage> page = BoardIn(ctx, "calendar", o => o with { CalendarAt = D("2026-12-01"), CalendarScale = "day" });
        page.WaitForElement(".rm-ms", Wait);

        AngleSharp.Dom.IElement diamond = page.Find($".rm-ms[data-id='{ms}']");
        DateOnly first = D(page.Find(".rm-grid").GetAttribute("data-start")!);
        Assert.Contains($"--x:{D("2026-12-16").DayNumber - first.DayNumber}", diamond.GetAttribute("style"));   // placed by its day
        Assert.Empty(page.FindAll($".rm-bar[data-id='{ms}']"));
        Assert.Single(page.FindAll($".rm-bar[data-id='{bar}']"));
        Assert.Empty(page.FindAll($".rm-ms[data-id='{bar}']"));
    }

    [Fact(DisplayName = "A milestone wears a small diamond before its title on the board, the list and the calendar, and an ordinary item does not")]
    public void TheBoardAndTheListMarkIt()
    {
        int ms = Milestone("Ship it", "2026-12-16");
        repo.CreateItem("Plain work");
        foreach (string view in new[] { "board", "list", "calendar" })
        {
            string settings = Path.Combine(Path.GetTempPath(), "rtm-ms-" + view + "-" + Guid.NewGuid().ToString("N")[..6] + ".json");
            using BunitContext ctx = new();
            ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
            ctx.Services.AddRadzenComponents();
            ctx.Services.AddSingleton(new SettingsStore(settings));
            ctx.Services.AddSingleton<Workspace>();
            Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
            Assert.True(ctx.Services.GetRequiredService<Workspace>().Opened.Wait(Wait));
            SettingsStore store = ctx.Services.GetRequiredService<SettingsStore>();
            store.SaveBoard(repo.Path, store.Board(repo.Path) with { View = view, CalendarAt = D("2026-12-01") });
            IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
            string title = view switch { "board" => ".card .band", "list" => ".row-title", _ => ".rm-lrow .rm-t" };
            page.WaitForElement(title, Wait);
            Assert.Equal(1, page.FindAll(".ms-mark").Count);
            Assert.Contains(page.FindAll(title), t => t.QuerySelector(".ms-mark") is not null && t.TextContent.Contains("Ship it"));
            Assert.DoesNotContain(page.FindAll(title), t => t.QuerySelector(".ms-mark") is not null && t.TextContent.Contains("Plain work"));
            File.Delete(settings);
        }
        Assert.True(ms > 0);
    }

    [Fact(DisplayName = "The item's Details have a milestone toggle with a letter key that sets and clears the flag")]
    public async Task TheDetailsToggleSetsAndClearsIt()
    {
        int id = repo.CreateItem("Toggle me");
        await using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{id}");
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, id));
        nav.WaitForElement(".nav-item-meta .kv[data-line=milestone] input[type=checkbox]", Wait);
        Assert.Matches(@"^milestone\[[a-z]+\]$", nav.Find(".nav-item-meta .kv[data-line=milestone] label").TextContent.Trim());
        Assert.False(nav.Find(".milestone-toggle").HasAttribute("checked"));

        await nav.InvokeAsync(() => nav.Find(".milestone-toggle").Change(true));
        nav.WaitForAssertion(() => { using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path); Assert.True(WorkItemsApi.Get(id)!.Milestone); }, Wait);
        Assert.Contains("milestone: true", File.ReadAllText(Path.Combine(WorkItemPath(id), ".openspec.yaml")));

        await nav.InvokeAsync(() => nav.Find(".milestone-toggle").Change(false));
        nav.WaitForAssertion(() => { using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path); Assert.False(WorkItemsApi.Get(id)!.Milestone); }, Wait);
        Assert.DoesNotContain("milestone", File.ReadAllText(Path.Combine(WorkItemPath(id), ".openspec.yaml")));
    }

    [Fact(DisplayName = "Dragging a milestone's diamond to another day moves its due date, as dragging a bar's middle does")]
    public async Task DraggingTheDiamondMovesItsDay()
    {
        // the script (app.js over Js/keys-harness.js, 26px a day): the diamond pressed and moved 52px; it moves two days as it goes, the release hands them over as a move, and is no click
        System.Text.Json.JsonElement js = System.Text.Json.JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness("rm-drag-ms")).RootElement.Clone();
        Assert.Equal("14", js.GetProperty("during").GetProperty("x").GetString());
        Assert.Equal("""[["BarDragged",8,"R","move",2]]""", js.GetProperty("calls").GetRawText());
        Assert.Equal(0, js.GetProperty("clicks").GetArrayLength());

        // the page: the diamond carries its day for the script; the release writes the new due day in one write and the diamond is drawn there
        int ms = Milestone("Ship it", "2026-12-16");
        await using BunitContext ctx = NewContext();
        IRenderedComponent<BoardPage> page = BoardIn(ctx, "calendar", o => o with { CalendarAt = D("2026-12-01"), CalendarScale = "day" });
        page.WaitForElement($".rm-ms[data-id='{ms}']", Wait);
        DateOnly first = D(page.Find(".rm-grid").GetAttribute("data-start")!);
        AngleSharp.Dom.IElement diamond = page.Find($".rm-ms[data-id='{ms}']");
        Assert.Equal((D("2026-12-16").DayNumber - first.DayNumber).ToString(CultureInfo.InvariantCulture), diamond.GetAttribute("data-x"));
        Assert.Equal("1", diamond.GetAttribute("data-d"));
        int before = repo.Events(ms).Count;
        IRenderedComponent<Roadmap> rm = page.FindComponent<Roadmap>();
        await rm.InvokeAsync(() => rm.Instance.BarDragged(ms, diamond.GetAttribute("data-root")!, "move", 3));
        page.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
            WorkItem it = WorkItemsApi.Get(ms)!;
            Assert.Equal(D("2026-12-19"), it.Due);
            Assert.Null(it.Started);   // a day not set stays unset
            Assert.True(it.Milestone);
        }, Wait);
        Assert.Equal(before + 1, repo.Events(ms).Count);   // one write, one event
        page.WaitForAssertion(() => Assert.Equal((D("2026-12-19").DayNumber - first.DayNumber).ToString(CultureInfo.InvariantCulture), page.Find($".rm-ms[data-id='{ms}']").GetAttribute("data-x")), Wait);
    }

    private string WorkItemPath(int id)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        return WorkItemsApi.Get(id)!.Path;
    }

    [Fact(DisplayName = "A milestone is a day: its due day, else its start; an ordinary item and a milestone with no day have none, and neither draws a bar for a milestone")]
    public void TheModelPlacesMilestones()
    {
        RoadmapWindow w = RoadmapModel.Window(D("2026-12-01"), "day");
        WorkItem Make(bool milestone, DateOnly? started, DateOnly? due) => new(1, "f", "p", "t", "Backlog", "low", [], [], [], new Dictionary<string, string>(), false, DateTime.Now, DateTime.Now, null, Started: started, Due: due, Milestone: milestone);
        Assert.Equal(D("2026-12-16"), RoadmapModel.MilestoneDay(Make(true, D("2026-12-10"), D("2026-12-16"))));
        Assert.Equal(D("2026-12-10"), RoadmapModel.MilestoneDay(Make(true, D("2026-12-10"), null)));
        Assert.Null(RoadmapModel.MilestoneDay(Make(true, null, null)));
        Assert.Null(RoadmapModel.MilestoneDay(Make(false, null, D("2026-12-16"))));
        Assert.Equal(w.DayOf(D("2026-12-16")), RoadmapModel.MilestoneX(Make(true, null, D("2026-12-16")), w));
        Assert.Null(RoadmapModel.MilestoneX(Make(true, null, D("2027-12-16")), w));
        Assert.Null(RoadmapModel.Bar(Make(true, null, D("2026-12-16")), w));
        Assert.NotNull(RoadmapModel.Bar(Make(false, null, D("2026-12-16")), w));
    }
}
