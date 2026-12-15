using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi281 (owner, 14 Dec): the board's dot on a work item with changes since the last commit is shown by the list's rows and the calendar's item rows too,
/// from the same set, with the same hint.
/// </summary>
public sealed class MarkingUncommittedItemsInEveryViewTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-dirtydot-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static void Git(string dir, params string[] args)
    {
        System.Diagnostics.ProcessStartInfo start = new("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) start.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(start)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    /// <summary>A committed item and a new one after the commit (its files are not committed); their ids.</summary>
    private (int Clean, int Changed) CommittedAndNew()
    {
        int clean = repo.CreateItem("Committed already");
        Git(repo.Path, "init", "-q");
        Git(repo.Path, "add", "-A");
        Git(repo.Path, "-c", "user.name=Test", "-c", "user.email=t@example.com", "commit", "-q", "-m", "first");
        return (clean, repo.CreateItem("Changed since"));
    }

    private IRenderedComponent<BoardPage> Page(BunitContext ctx, string view)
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
        settings.SaveBoard(repo.Path, settings.Board(repo.Path) with { View = view, ListGroupBy = "status", ListSwimlane = BoardModel.NoSwimlane, CalendarItemsOpen = true });   // the calendar's items column open: folded, it shows no dots (#wi256 1.3)
        return ctx.Render<BoardPage>();
    }

    [Fact(DisplayName = "The list's row of an item with uncommitted changes has the board's dot with the same hint, and a committed item's row has none")]
    public async Task ListRowsWearTheDot()
    {
        await using BunitContext ctx = new();
        (int clean, int changed) = CommittedAndNew();
        IRenderedComponent<BoardPage> page = Page(ctx, "list");
        page.WaitForElement($"tr[data-id='{clean}']", Wait);

        page.WaitForAssertion(() => Assert.Equal("Uncommitted changes", page.Find($"tr[data-id='{changed}'] .dirty-dot").GetAttribute("data-hint")), Wait);
        Assert.Empty(page.FindAll($"tr[data-id='{clean}'] .dirty-dot"));
    }

    [Fact(DisplayName = "The calendar's item row of an item with uncommitted changes has the board's dot before its number, and a committed item's row has none")]
    public async Task CalendarRowsWearTheDot()
    {
        await using BunitContext ctx = new();
        (int clean, int changed) = CommittedAndNew();
        IRenderedComponent<BoardPage> page = Page(ctx, "calendar");
        page.WaitForElement($".rm-row[data-id='{clean}']", Wait);

        page.WaitForAssertion(() => Assert.Equal("Uncommitted changes", page.Find($".rm-row[data-id='{changed}'] .dirty-dot").GetAttribute("data-hint")), Wait);
        Assert.Equal("rm-n", page.Find($".rm-row[data-id='{changed}'] .dirty-dot").NextElementSibling!.ClassName);
        Assert.Empty(page.FindAll($".rm-row[data-id='{clean}'] .dirty-dot"));
    }

    [Fact(DisplayName = "A calendar item row marked uncommitted by its project's set wears the dot and the others do not")]
    public void CalendarRowsFollowTheProjectsSet()
    {
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        WorkItem a = Item(1, "Alpha", "Planning"), b = Item(2, "Beta", "Planning");
        BoardColumn col = new("Planning", "Planning", [a, b], []);
        IRenderedComponent<Roadmap> cal = ctx.Render<Roadmap>(p => p
            .Add(c => c.ItemsOpen, true)
            .Add(c => c.Projects, [new RoadmapSource("/r", "r", [new BoardSection(null, [col], null)], null, [a, b], new HashSet<int> { 2 })]));

        Assert.Empty(cal.FindAll(".rm-row[data-id='1'] .dirty-dot"));
        Assert.Single(cal.FindAll(".rm-row[data-id='2'] .dirty-dot"));
    }

    internal static WorkItem Item(int id, string title, string status, DateTime? modified = null) => SummarisingAProjectInItsHeadingTests.Make(id, title, status, modified);
}
