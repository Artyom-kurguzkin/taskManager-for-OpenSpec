using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi282 (owner, 14 Dec): a project's heading row (the list's project row, the board's project heading, the calendar's project row) shows how many of its work items are active
/// (not Backlog, not Completed) and a small activity line over the last 14 days, one component for the three views.
/// </summary>
public sealed class SummarisingAProjectInItsHeadingTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new(), other = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-projsum-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        other.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    internal static WorkItem Make(int id, string title, string status, DateTime? modified = null) =>
        new(id, "f" + id, "/f" + id, title, status, "high", [], [], [], new Dictionary<string, string>(), status == "Completed", DateTime.Today, modified ?? DateTime.Today, null);

    private static readonly DateOnly Day = new(2026, 12, 15);

    [Fact(DisplayName = "Work items in Backlog and Completed are not active and the others are")]
    public void ActiveItemsAreNotBacklogOrCompleted()
    {
        Assert.Equal(3, Velocity.Active([Make(1, "a", "Backlog"), Make(2, "b", "Planning"), Make(3, "c", "In Progress"), Make(4, "d", "Completed"), Make(5, "e", "Blocked")]));
    }

    [Fact(DisplayName = "A project's summary says its active work items and draws the last 14 days of changes as the examine panel's line")]
    public void SummaryShowsActiveCountAndActivityLine()
    {
        using BunitContext ctx = new();
        DateTime today = Day.ToDateTime(TimeOnly.MinValue);
        List<WorkItem> items = [Make(1, "a", "Backlog", today), Make(2, "b", "Planning", today), Make(3, "c", "In Progress", today.AddDays(-3)), Make(4, "d", "In Progress", today.AddDays(-30))];

        IRenderedComponent<ProjectSummary> summary = ctx.Render<ProjectSummary>(p => p.Add(c => c.Items, items).Add(c => c.Today, Day));

        Assert.Equal("3", summary.Find(".ps-active b").TextContent);
        Assert.Equal("3 items changed in the last 14 days", summary.Find(".ps-spark").GetAttribute("data-hint"));
        Assert.Equal(Velocity.Points(Velocity.PerDay(items.Select(i => i.Modified), Day)), summary.Find(".ps-spark polyline").GetAttribute("points"));
    }

    [Fact(DisplayName = "The calendar with several projects has a summary row for each project in front of its groups, in line with a row on the timeline")]
    public void CalendarHasAProjectRowPerProject()
    {
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        WorkItem a = Make(1, "Alpha", "Planning"), b = Make(2, "Beta", "Backlog");
        RoadmapSource Source(string root, params WorkItem[] items) =>
            new(root, root.Trim('/'), [new BoardSection(null, [new BoardColumn("Planning", "Planning", [.. items.Where(i => i.Status == "Planning")], []), new BoardColumn("Backlog", "Backlog", [.. items.Where(i => i.Status == "Backlog")], [])], null)], null, items, null);

        IRenderedComponent<Roadmap> several = ctx.Render<Roadmap>(p => p.Add(c => c.Multi, true).Add(c => c.Projects, [Source("/one", a, b), Source("/two", b)]));
        Assert.Equal(["one", "two"], several.FindAll(".rm-proj .rm-pname").Select(n => n.TextContent));
        Assert.Equal(["1", "0"], several.FindAll(".rm-proj .ps-active b").Select(n => n.TextContent));
        Assert.Equal(2, several.FindAll(".rm-prow").Count);

        IRenderedComponent<Roadmap> single = ctx.Render<Roadmap>(p => p.Add(c => c.Projects, [Source("/one", a, b)]));
        Assert.Empty(single.FindAll(".rm-proj"));
    }

    private IRenderedComponent<BoardPage> TwoProjects(BunitContext ctx, string view, out int mine)
    {
        mine = repo.CreateItem("Mine");
        other.CreateItem("Theirs");
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        Assert.True(workspace.OpenTab(other.Path).Success);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        foreach (string root in new[] { repo.Path, other.Path })
            settings.SaveBoard(root, settings.Board(root) with { View = view, ListGroupBy = "status", ListSwimlane = BoardModel.NoSwimlane });
        return ctx.Render<BoardPage>();
    }

    [Fact(DisplayName = "The board's heading of each project has the summary")]
    public async Task BoardHeadingsHaveTheSummary()
    {
        await using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = TwoProjects(ctx, "board", out int mine);
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".proj-h .proj-sum").Count), Wait);
        Assert.Equal(["0", "0"], page.FindAll(".proj-h .ps-active b").Select(n => n.TextContent));   // new items are in Backlog
    }

    [Fact(DisplayName = "The list's project row of each project has the summary")]
    public async Task ListProjectRowsHaveTheSummary()
    {
        await using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = TwoProjects(ctx, "list", out int mine);
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".proj-name ~ .proj-sum").Count), Wait);
    }
}
