using System.Globalization;
using Bunit;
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
/// #wi274 1.1 (#n1171, decision #n1172): a project has sprints of 1, 2 or 3 weeks (from a start day) or a month (the 1st of each month), kept in its openspec/config.yaml (x-rtm.sprints); the
/// calendar draws a thin muted vertical line where each sprint begins, at every resolution, and the calendar's Organise menu sets them.
/// </summary>
public sealed class DrawingSprintsOnTheCalendarTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly DemoRepo other = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-sprints-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        other.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static DateOnly D(string day) => DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static List<string> Starts(string length, string start, string from, string to) =>
        [.. RoadmapModel.SprintStarts(new SprintSetting(length, D(start)), D(from), D(to)).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))];

    private static void Set(DemoRepo r, string? length, string? start = null)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(r.Path);
        (bool ok, string message) = WorkItemsApi.SetSprints(length, start is null ? null : D(start));
        Assert.True(ok, message);
        BoardConfigCache.Current();
    }

    private IRenderedComponent<BoardPage> CalendarPage(BunitContext ctx, Func<BoardOptions, BoardOptions> options)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.SaveBoard(repo.Path, options(settings.Board(repo.Path) with { View = "calendar" }));
        IRenderedComponent<BoardPage> page = ctx.Render<BoardPage>();
        page.WaitForElement(".rm-grid", Wait);
        return page;
    }

    private static List<DateOnly> Lines(IRenderedComponent<BoardPage> page) => [.. page.FindAll(".rm-sprints i").Select(i => D(i.GetAttribute("data-sprint")!))];

    [Fact(DisplayName = "A one-week sprint begins every 7 days from the start day, before it as well")]
    public void OneWeek() =>
        Assert.Equal(["2026-12-02", "2026-12-09", "2026-12-16", "2026-12-23"], Starts("1w", "2026-12-09", "2026-12-01", "2026-12-25"));

    [Fact(DisplayName = "A two-week sprint begins every 14 days from the start day and a three-week one every 21")]
    public void TwoAndThreeWeeks()
    {
        Assert.Equal(["2026-11-25", "2026-12-09", "2026-12-23"], Starts("2w", "2026-12-09", "2026-11-20", "2026-12-25"));
        Assert.Equal(["2026-11-18", "2026-12-09", "2026-12-30"], Starts("3w", "2026-12-09", "2026-11-15", "2026-12-31"));
        Assert.Equal(["2026-12-09"], Starts("3w", "2026-12-09", "2026-12-09", "2026-12-09"));   // the first day of the window counts
    }

    [Fact(DisplayName = "A month sprint begins on the 1st of each month, whatever the start day")]
    public void Month() =>
        Assert.Equal(["2026-12-01", "2027-01-01", "2027-02-01"], Starts("month", "2026-12-09", "2026-11-30", "2027-02-01"));

    [Fact(DisplayName = "The calendar draws a line at each sprint start in its window, at the day, month and year resolutions")]
    public void LinesAreDrawn()
    {
        Set(repo, "2w", "2026-12-02");
        foreach (string scale in new[] { "day", "week", "month" })
        {
            using BunitContext ctx = new();
            IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarScale = scale, CalendarAt = D("2026-12-01") });
            page.WaitForElement(".rm-sprints i", Wait);
            DateOnly first = D(page.Find(".rm-grid").GetAttribute("data-start")!);
            int days = int.Parse(page.Find(".rm-grid").GetAttribute("data-days")!, CultureInfo.InvariantCulture);
            List<DateOnly> drawn = Lines(page);
            Assert.Equal(RoadmapModel.SprintStarts(new SprintSetting("2w", D("2026-12-02")), first, first.AddDays(days - 1)), drawn);
            Assert.Contains(D("2026-12-16"), drawn);
            Assert.All(drawn, d => Assert.Equal(0, (d.DayNumber - D("2026-12-02").DayNumber) % 14));
            string line = page.Find($".rm-sprints i[data-sprint='2026-12-16']").GetAttribute("style")!;
            Assert.Contains($"--x:{D("2026-12-16").DayNumber - first.DayNumber}", line);   // placed by its day, as the bars are
        }
    }

    [Fact(DisplayName = "Sprint lines that would be closer than 8 pixels are not drawn: weekly sprints at the year resolution, while longer ones still are")]
    public void TooCloseLinesAreSkipped()
    {
        double year = RoadmapModel.PxPerDay("year");
        Assert.Empty(RoadmapModel.SprintLines(new SprintSetting("1w", D("2026-12-02")), D("2026-01-01"), D("2026-12-31"), year));
        Assert.NotEmpty(RoadmapModel.SprintLines(new SprintSetting("2w", D("2026-12-02")), D("2026-01-01"), D("2026-12-31"), year));
        Assert.NotEmpty(RoadmapModel.SprintLines(new SprintSetting("month", default), D("2026-01-01"), D("2026-12-31"), year));
        Assert.Equal(Starts("1w", "2026-12-02", "2026-11-01", "2026-12-31").Count,
            RoadmapModel.SprintLines(new SprintSetting("1w", D("2026-12-02")), D("2026-11-01"), D("2026-12-31"), RoadmapModel.PxPerDay("month")).Count());

        Set(repo, "1w", "2026-12-02");
        using (BunitContext ctx = new())
        {
            IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarScale = "year", CalendarAt = D("2026-12-01") });
            Assert.Empty(page.FindAll(".rm-sprints i"));
        }
        Set(repo, "2w", "2026-12-02");
        using (BunitContext ctx = new())
        {
            IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarScale = "year", CalendarAt = D("2026-12-01") });
            page.WaitForElement(".rm-sprints i", Wait);
            Assert.Contains(D("2026-12-16"), Lines(page));
        }
    }

    [Fact(DisplayName = "A month sprint draws its lines on the 1st of each month")]
    public void MonthLines()
    {
        Set(repo, "month", "2026-12-02");
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarAt = D("2026-12-01") });
        page.WaitForElement(".rm-sprints i", Wait);
        Assert.All(Lines(page), d => Assert.Equal(1, d.Day));
        Assert.Contains(D("2027-01-01"), Lines(page));
    }

    [Fact(DisplayName = "With no sprints the calendar draws no sprint lines")]
    public void NoneDrawsNothing()
    {
        using BunitContext ctx = new();
        IRenderedComponent<BoardPage> page = CalendarPage(ctx, o => o with { CalendarAt = D("2026-12-01") });
        Assert.Empty(page.FindAll(".rm-sprints"));
        Assert.NotEmpty(page.FindAll(".rm-lines i"));   // the day lines are there
        Assert.Single(page.FindAll(".rm-today"));
        Set(repo, "1w", "2026-12-02");
        page.WaitForElement(".rm-sprints i", Wait);
        Set(repo, "none");
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".rm-sprints")), Wait);
    }

    [Fact(DisplayName = "Sprints belong to their project: they are in its config.yaml, another project has none, and none takes them away")]
    public void SprintsArePerProject()
    {
        Set(repo, "3w", "2026-12-07");
        using (IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal(new SprintSetting("3w", D("2026-12-07")), WorkItemsApi.GetSprints());
        using (IDisposable scope = OpenSpecStoreApi.InRepo(other.Path)) { BoardConfigCache.Current(); Assert.Null(WorkItemsApi.GetSprints()); Assert.Null(BoardConfigCache.Snapshot().Sprints); }
        string yaml = File.ReadAllText(Path.Combine(repo.Path, "openspec", "config.yaml"));
        Assert.Contains("sprints:", yaml);
        Assert.Contains("3w", yaml);
        BoardConfigCache.Invalidate(repo.Path);   // read again from the file, as another computer that pulled it does
        using (IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path)) { BoardConfigCache.Current(); Assert.Equal(new SprintSetting("3w", D("2026-12-07")), BoardConfigCache.Snapshot().Sprints); }

        Set(repo, "none");
        using (IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path)) Assert.Null(WorkItemsApi.GetSprints());
        Assert.DoesNotContain("sprints", File.ReadAllText(Path.Combine(repo.Path, "openspec", "config.yaml")));
    }

    [Fact(DisplayName = "A sprint length that is not 1w, 2w, 3w or month is refused and nothing is written")]
    public void UnknownLengthIsRefused()
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.False(WorkItemsApi.SetSprints("fortnight", D("2026-12-07")).Success);
        Assert.Null(WorkItemsApi.GetSprints());
    }

    [Fact(DisplayName = "With several projects the calendar draws the sprints of the first one that has some")]
    public void FirstProjectsSprintsWin()
    {
        RoadmapSource a = new("a", "a", []), b = new("b", "b", [], Sprints: new SprintSetting("1w", D("2026-12-07"))), c = new("c", "c", [], Sprints: new SprintSetting("2w", D("2026-12-07")));
        Assert.Equal(b.Sprints, RoadmapModel.SprintsOf([a, b, c]));
        Assert.Null(RoadmapModel.SprintsOf([a]));
    }

    private BunitContext SideMenuContext(string view = "calendar")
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
        repo.CreateItem("one");
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.SaveBoard(repo.Path, settings.Board(repo.Path) with { View = view });
        settings.ToggleMenuSection("organise");
        return ctx;
    }

    private void OrganiseHasNoSprintsOn(string view)
    {
        using BunitContext ctx = SideMenuContext(view);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        nav.WaitForElement(".organise .field.colour", Wait);
        Assert.Empty(nav.FindAll(".organise .field.sprints"));
        Assert.DoesNotContain(nav.FindAll(".organise label"), l => l.TextContent.StartsWith("sprints", StringComparison.Ordinal));
        Assert.DoesNotContain("sprints", TaskManager.Helpers.MenuKeyBook.Texts);
    }

    [Fact(DisplayName = "The calendar's Organise menu has no sprints option: they are set in the project's settings")]
    public void CalendarOrganiseHasNoSprints() => OrganiseHasNoSprintsOn("calendar");

    [Fact(DisplayName = "The board's Organise menu has no sprints option")]
    public void BoardOrganiseHasNoSprints() => OrganiseHasNoSprintsOn("board");

    private BunitContext SettingsContext()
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

    [Fact(DisplayName = "The project's settings have a Sprints row: choosing a length saves it for the project from this week's Monday, the start day can be changed, and none clears it")]
    public async Task SettingsRowSavesAndClearsTheSprints()
    {
        using BunitContext ctx = SettingsContext();
        IRenderedComponent<SprintsSection> row = ctx.Render<SprintsSection>(p => p.Add(c => c.Root, repo.Path));
        Assert.Equal("Sprints", row.Find("th").TextContent.Trim());
        Assert.Empty(row.FindAll(".sprint-start"));   // none: no start day to pick

        await row.InvokeAsync(() => row.Find("button.dd").Click());
        await row.InvokeAsync(() => row.FindAll(".menu-pop [role=menuitem]").Single(i => i.TextContent.Contains("2 weeks")).Click());
        DateOnly monday = RoadmapModel.Monday(DateOnly.FromDateTime(DateTime.Now));
        row.WaitForAssertion(() => Assert.Equal(monday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), row.Find(".sprint-start").GetAttribute("value")), Wait);
        using (IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal(new SprintSetting("2w", monday), WorkItemsApi.GetSprints());
        Assert.Contains("2w", File.ReadAllText(Path.Combine(repo.Path, "openspec", "config.yaml")));

        await row.InvokeAsync(() => row.Find(".sprint-start").Change("2026-12-09"));
        row.WaitForAssertion(() => Assert.Equal("2026-12-09", row.Find(".sprint-start").GetAttribute("value")), Wait);
        using (IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal(new SprintSetting("2w", D("2026-12-09")), WorkItemsApi.GetSprints());

        await row.InvokeAsync(() => row.Find("button.dd").Click());   // a month: the 1st of each month, no start day to pick
        await row.InvokeAsync(() => row.FindAll(".menu-pop [role=menuitem]").Single(i => i.TextContent.Trim().StartsWith("month")).Click());
        row.WaitForAssertion(() => Assert.Empty(row.FindAll(".sprint-start")), Wait);
        using (IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal("month", WorkItemsApi.GetSprints()!.Length);

        await row.InvokeAsync(() => row.Find("button.dd").Click());   // none
        await row.InvokeAsync(() => row.FindAll(".menu-pop [role=menuitem]").Single(i => i.TextContent.Trim() == "none").Click());
        row.WaitForAssertion(() => { using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path); Assert.Null(WorkItemsApi.GetSprints()); }, Wait);
        Assert.DoesNotContain("sprints", File.ReadAllText(Path.Combine(repo.Path, "openspec", "config.yaml")));
    }

    [Fact(DisplayName = "A project's settings tab draws the Sprints row after the Statuses")]
    public void SettingsTabHasTheRow()
    {
        string page = File.ReadAllText(Path.Combine(SourceRoot(), "TaskManager", "Components", "Pages", "Settings", "SettingsPage.razor"));
        Assert.True(page.IndexOf("<StatusesSection", StringComparison.Ordinal) is var statuses and > 0 && page.IndexOf("<SprintsSection", StringComparison.Ordinal) > statuses);
    }

    [Fact(DisplayName = "The sprint start day keeps its own width beside the length in Settings: its rule is in the page layer, where the settings table would otherwise stretch it across the row")]
    public void SettingsStartDayKeepsItsWidth()
    {
        // seen in the running app: in the nav layer the rule lost to the page layer's ".set-table .text-in { width: 100% }" and the date filled the row under the length
        string css = File.ReadAllText(Path.Combine(SourceRoot(), "TaskManager", "wwwroot", "css", "app.css"));
        int page = css.IndexOf("@layer page {", StringComparison.Ordinal), overlays = css.IndexOf("@layer overlays {", StringComparison.Ordinal);
        int rule = css.IndexOf(".set-table .sp-row .sprint-start {", StringComparison.Ordinal);
        Assert.True(page > 0 && rule > page && (overlays < 0 || rule < overlays), "the sprint start's width rule is in the page layer");
        Assert.Matches(@"\.set-table \.sp-row \.sprint-start \{[^}]*width: 11rem", css);
        Assert.DoesNotContain(".sp-row .sprint-start { width", css[..page]);   // not left in an earlier layer as well
    }

    private static string SourceRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("the source folder was not found");
    }
}
