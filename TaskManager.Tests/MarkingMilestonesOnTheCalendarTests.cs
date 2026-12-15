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
            page.WaitForAssertion(() =>
            {
                Assert.Single(page.FindAll(".ms-mark"));
                Assert.Contains(page.FindAll(title), t => t.QuerySelector(".ms-mark") is not null && t.TextContent.Contains("Ship it"));
                Assert.DoesNotContain(page.FindAll(title), t => t.QuerySelector(".ms-mark") is not null && t.TextContent.Contains("Plain work"));
            }, Wait);
            try { File.Delete(settings); } catch (IOException) { }   // the settings store may still be saving it: the temp folder keeps it then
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

    [Fact(DisplayName = "Several milestones can share a day: each keeps its own diamond in its own row, the sprint line still offers a new milestone, and dragging one moves only that one")]
    public async Task SeveralMilestonesShareADay()
    {
        // the script: the second diamond of a day is the one pressed and dragged (two days on); the first stays where it is
        System.Text.Json.JsonElement js = System.Text.Json.JsonDocument.Parse(MovingThroughMenusByKeyboardTests.RunKeysHarness("rm-drag-ms-same-day")).RootElement.Clone();
        Assert.Equal("""[["BarDragged",9,"R","move",2],["first-ms-at","12"]]""", js.GetProperty("calls").GetRawText());
        Assert.Equal(0, js.GetProperty("clicks").GetArrayLength());

        Sprints("2w", "2026-12-02");
        int a = Milestone("Beta", "2026-12-16"), b = Milestone("Release", "2026-12-16");
        await using BunitContext ctx = NewContext();
        IRenderedComponent<BoardPage> page = BoardIn(ctx, "calendar", o => o with { CalendarAt = D("2026-12-01"), CalendarScale = "day" });
        page.WaitForElement($".rm-ms[data-id='{b}']", Wait);
        DateOnly first = D(page.Find(".rm-grid").GetAttribute("data-start")!);
        string x = (D("2026-12-16").DayNumber - first.DayNumber).ToString(CultureInfo.InvariantCulture);

        // two diamonds on one day, one to a row, both placed by that day
        AngleSharp.Dom.IElement da = page.Find($".rm-ms[data-id='{a}']"), db = page.Find($".rm-ms[data-id='{b}']");
        Assert.Equal(x, da.GetAttribute("data-x"));
        Assert.Equal(x, db.GetAttribute("data-x"));
        Assert.NotSame(da.ParentElement, db.ParentElement);
        Assert.All(new[] { da, db }, d => Assert.Contains("rm-trow", d.ParentElement!.ClassName));

        // the line of that day still offers a new milestone
        await page.InvokeAsync(() => page.Find(".rm-sprints i[data-sprint='2026-12-16']").Click());
        page.WaitForElement(".menu-pop", Wait);
        Assert.Equal("New milestone on 16 Dec 2026", Assert.Single(page.FindAll(".menu-pop [role=menuitem]")).TextContent.Trim());
        await page.InvokeAsync(() => page.Find(".menu-pop [role=menuitem]").Click());
        page.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
            Assert.Equal(3, WorkItemsApi.GetAll(includeHidden: true).Count(i => i.Milestone && i.Due == D("2026-12-16")));
        }, Wait);

        // dragging the second moves it alone
        IRenderedComponent<Roadmap> rm = page.FindComponent<Roadmap>();
        await rm.InvokeAsync(() => rm.Instance.BarDragged(b, db.GetAttribute("data-root")!, "move", 2));
        page.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
            Assert.Equal(D("2026-12-18"), WorkItemsApi.Get(b)!.Due);
            Assert.Equal(D("2026-12-16"), WorkItemsApi.Get(a)!.Due);
        }, Wait);
    }

    private (int Bar, IRenderedComponent<BoardPage> Page, IRenderedComponent<Roadmap> Roadmap) CalendarWithABar(BunitContext ctx)
    {
        int bar = repo.CreateItem("A stretch of work");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetDates(bar, D("2026-12-07"), D("2026-12-11")).Success);
        IRenderedComponent<BoardPage> page = BoardIn(ctx, "calendar", o => o with { CalendarAt = D("2026-12-01"), CalendarScale = "day" });
        page.WaitForElement($".rm-bar[data-id='{bar}']", Wait);
        return (bar, page, page.FindComponent<Roadmap>());
    }

    [Fact(DisplayName = "Letting go of a bar with its end on a sprint start offers Make milestone on that day or Keep as is, with letter keys; making it sets the milestone with that due day")]
    public async Task AnEndOnASprintLineOffersAMilestone()
    {
        Sprints("2w", "2026-12-02");   // lines on 2, 16 and 30 December
        await using BunitContext ctx = NewContext();
        (int bar, IRenderedComponent<BoardPage> page, IRenderedComponent<Roadmap> rm) = CalendarWithABar(ctx);
        string root = page.Find($".rm-bar[data-id='{bar}']").GetAttribute("data-root")!;

        await rm.InvokeAsync(() => rm.Instance.BarDragged(bar, root, "end", 5));   // due 11 Dec to 16 Dec: a sprint start

        page.WaitForElement(".menu-pop", Wait);
        AngleSharp.Dom.IElement[] entries = [.. page.FindAll(".menu-pop [role=menuitem]")];
        Assert.Equal(["Make milestone on 16 Dec 2026", "Keep as is"], entries.Select(e => e.TextContent.Trim()));
        Assert.All(entries, e => Assert.False(string.IsNullOrEmpty(e.GetAttribute("data-key")), "each entry has a letter key"));
        Assert.NotEqual(entries[0].GetAttribute("data-key"), entries[1].GetAttribute("data-key"));

        await page.InvokeAsync(() => entries[0].Click());
        page.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
            WorkItem it = WorkItemsApi.Get(bar)!;
            Assert.True(it.Milestone);
            Assert.Equal(D("2026-12-16"), it.Due);
        }, Wait);
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".menu-pop")), Wait);
        page.WaitForAssertion(() => Assert.Single(page.FindAll($".rm-ms[data-id='{bar}']")), Wait);   // drawn as a diamond now
    }

    [Fact(DisplayName = "Keep as is leaves the item an ordinary bar ending on that day, and a move whose end lands on a sprint start asks too")]
    public async Task KeepAsIsAndAMoveThatLandsThere()
    {
        Sprints("2w", "2026-12-02");
        await using BunitContext ctx = NewContext();
        (int bar, IRenderedComponent<BoardPage> page, IRenderedComponent<Roadmap> rm) = CalendarWithABar(ctx);
        string root = page.Find($".rm-bar[data-id='{bar}']").GetAttribute("data-root")!;

        await rm.InvokeAsync(() => rm.Instance.BarDragged(bar, root, "move", 5));   // 12 to 16 Dec: the end lands on the line
        page.WaitForElement(".menu-pop", Wait);
        await page.InvokeAsync(() => page.FindAll(".menu-pop [role=menuitem]")[1].Click());   // Keep as is

        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".menu-pop")), Wait);
        page.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
            WorkItem it = WorkItemsApi.Get(bar)!;
            Assert.False(it.Milestone);
            Assert.Equal(D("2026-12-12"), it.Started);
            Assert.Equal(D("2026-12-16"), it.Due);
        }, Wait);
        Assert.Single(page.FindAll($".rm-bar[data-id='{bar}']"));
    }

    [Fact(DisplayName = "Any other drop asks nothing: an end off the lines, a start edge, no sprints, or a diamond")]
    public async Task OtherDropsAskNothing()
    {
        Sprints("2w", "2026-12-02");
        int ms = Milestone("Ship it", "2026-12-10");
        await using BunitContext ctx = NewContext();
        (int bar, IRenderedComponent<BoardPage> page, IRenderedComponent<Roadmap> rm) = CalendarWithABar(ctx);
        string root = page.Find($".rm-bar[data-id='{bar}']").GetAttribute("data-root")!;
        page.WaitForElement($".rm-ms[data-id='{ms}']", Wait);

        await rm.InvokeAsync(() => rm.Instance.BarDragged(bar, root, "end", 4));      // ends 15 Dec: no line
        await rm.InvokeAsync(() => rm.Instance.BarDragged(bar, root, "start", -3));   // the start edge: its end stays 15 Dec
        await rm.InvokeAsync(() => rm.Instance.BarDragged(ms, root, "move", 6));      // a diamond onto 16 Dec: already a milestone
        page.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
            Assert.Equal(D("2026-12-16"), WorkItemsApi.Get(ms)!.Due);
        }, Wait);
        Assert.Empty(page.FindAll(".menu-pop"));

        // the model: the start edge never asks even when it is what lands on a line; no sprints is no line
        SprintSetting two = new("2w", D("2026-12-02"));
        WorkItem Make(bool milestone) => new(1, "f", "p", "t", "Backlog", "low", [], [], [], new Dictionary<string, string>(), false, DateTime.Now, DateTime.Now, null, Started: D("2026-12-07"), Due: D("2026-12-11"), Milestone: milestone);
        Assert.Equal(D("2026-12-16"), RoadmapModel.SprintDrop(Make(false), "end", (D("2026-12-07"), D("2026-12-16")), two, 26));
        Assert.Equal(D("2026-12-16"), RoadmapModel.SprintDrop(Make(false), "move", (D("2026-12-12"), D("2026-12-16")), two, 26));
        Assert.Null(RoadmapModel.SprintDrop(Make(false), "start", (D("2026-12-16"), D("2026-12-16")), two, 26));
        Assert.Null(RoadmapModel.SprintDrop(Make(false), "end", (D("2026-12-07"), D("2026-12-15")), two, 26));
        Assert.Null(RoadmapModel.SprintDrop(Make(true), "move", (D("2026-12-12"), D("2026-12-16")), two, 26));
        Assert.Null(RoadmapModel.SprintDrop(Make(false), "end", (D("2026-12-07"), D("2026-12-16")), new SprintSetting("1w", D("2026-12-02")), 0.6));   // lines too close to be drawn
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
