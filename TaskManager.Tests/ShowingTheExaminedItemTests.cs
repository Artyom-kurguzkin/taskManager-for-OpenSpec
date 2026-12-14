using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Components.Shared;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// The examined item's details (the side menu beside the board, list or calendar): the item page's Details, every field of it even when the view already shows it
/// by its columns, rows, colour or a filter (#wi277, which drops #wi215 1.4's leaving out), and a sparkline of its feed per day takes the place of the subtask count.
/// </summary>
public sealed class ShowingTheExaminedItemTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-examine-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static readonly BoardOptions Nothing = new(GroupBy: BoardModel.NoSwimlane, Swimlane: BoardModel.NoSwimlane, ColorBy: BoardModel.NoSwimlane);

    /// <summary>An item with every field set, examined on the board with these options.</summary>
    private IRenderedComponent<ExaminePanel> Examine(BunitContext ctx, BoardOptions options, Action<int>? link = null)
    {
        int id = repo.CreateItem("examined");
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.True(WorkItemsApi.SetContributors(id, ["alice"]).Success);
            Assert.True(WorkItemsApi.SetLabel(id, "bug").Success);
            Assert.True(WorkItemsApi.SetDates(id, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 20)).Success);
            (bool made, string why, Features.PublicDTOs.Feature? exports) = Features.FeaturesApi.CreateFeature(Features.FeaturesApi.Ungrouped, "Exports");
            Assert.True(made, why);
            Assert.True(WorkItemsApi.MoveFeature(id, exports!.Path).Success);
            link?.Invoke(id);
        }
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace ws = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(ws.Open(repo.Path).Success);
        ctx.Services.GetRequiredService<SettingsStore>().SaveBoard(ws.Root!, options);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ui.SetMenuExpanded(true);
        ui.Examine((ws.Root!, id));
        IRenderedComponent<ExaminePanel> panel = ctx.Render<ExaminePanel>();
        panel.WaitForAssertion(() => Assert.NotEmpty(panel.FindAll(".ex-title")), Wait);
        return panel;
    }

    private static List<string?> Lines(IRenderedComponent<ExaminePanel> panel) => [.. panel.FindAll("[data-line]").Select(l => l.GetAttribute("data-line"))];

    [Fact(DisplayName = "With nothing arranged or filtered the examined item shows its id, updated, dates, contributors, priority, feature, status and label")]
    public void EveryFieldWhenNothingArranged()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing);

        Assert.Contains("#wi", panel.Find(".ex-title").TextContent);
        List<string?> lines = Lines(panel);
        foreach (string field in new[] { "feature", "status", "priority", "label", "who", "dates", "since", "updated" }) Assert.Contains(field, lines);
        Assert.Contains("alice", panel.Find("[data-line=who]").TextContent);
    }

    // #wi265 1.1 (n1035): the examined item's details are the item page's Details (one component, ItemDetails), so the fields are edited from the board, and the feature is among them.
    [Fact(DisplayName = "The examined item's details are the item page's Details editors, with its feature, in Details, Summary and Subtasks sections")]
    public void TheSameDetailsAsTheItemPage()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing);

        foreach (string field in new[] { "feature", "contributors", "status", "priority", "label", "dates" })
            Assert.Contains(panel.FindAll(".examine .item-details .kv > label"), l => l.TextContent.Trim() == field);
        panel.WaitForAssertion(() => Assert.Contains("Exports", panel.Find(".examine .item-details .kv[data-line=feature]").TextContent), Wait);   // the feature's name comes with the details' read's choices
        Assert.Single(panel.FindAll(".examine .item-details .status-field"));
        Assert.Equal(["Summary", "Subtasks"], panel.FindAll(".examine .ex-sec").Select(h => h.TextContent.Trim()));   // the sections after the fields, each behind a divider
    }

    [Fact(DisplayName = "A field changed in the examined item's details is written to the work item")]
    public async Task EditingTheExaminedItemWrites()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing);
        int id = int.Parse(panel.Find(".ex-title .muted").TextContent.Trim()[3..]);

        // the details' read runs inline: the feature's name (it comes with that read's choices) says the panel is drawn from it, and no render is left to replace the handler under the click
        panel.WaitForAssertion(() => Assert.Contains("Exports", panel.Find(".examine .item-details .kv[data-line=feature]").TextContent), Wait);
        await panel.InvokeAsync(() => panel.FindComponent<ItemDetails>().Find(".contributors span.chip.x").Click());   // found in the details' own drawing, inside the dispatcher
        panel.WaitForAssertion(() =>
        {
            using IDisposable repo = OpenSpecStoreApi.InRepo(this.repo.Path);
            Assert.Empty(WorkItemsApi.Get(id)!.Contributors);
        }, Wait);
        panel.WaitForAssertion(() => Assert.Empty(panel.FindAll(".examine .contributors span.chip.x")), Wait);
    }

    // #wi277 (n1078, now #wi278 2.2): the browser view shows literally the item page's Details, the same fields, even those its columns, colour or a filter already show
    [Fact(DisplayName = "On a board grouped by status, coloured by feature and filtered to one contributor the examined item still shows every field of the item page's Details, editable")]
    public void ArrangedFieldsStayShown()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing with { GroupBy = "status", Swimlane = "priority", ColorBy = "feature", Who = "alice" });
        int id = int.Parse(panel.Find(".ex-title .muted").TextContent.Trim()[3..]);
        WorkItems.PublicDTOs.WorkItem item;
        using (OpenSpecStoreApi.InRepo(repo.Path)) item = WorkItemsApi.Get(id)!;
        IRenderedComponent<ItemDetails> page = ctx.Render<ItemDetails>(p => p.Add(d => d.Item, item).Add(d => d.Root, ctx.Services.GetRequiredService<Workspace>().Root!));   // as WorkItemPage draws it

        List<string?> lines = Lines(panel);
        foreach (string field in new[] { "feature", "who", "status", "priority", "label", "dates", "since", "updated" }) Assert.Contains(field, lines);
        Assert.Equal(page.FindAll(".item-details .kv > label").Select(l => l.TextContent.Trim()), panel.FindAll(".item-details .kv > label").Select(l => l.TextContent.Trim()));
        Assert.Single(panel.FindAll(".item-details .status-field"));
        Assert.Contains("alice", panel.Find("[data-line=who]").TextContent);
    }

    [Fact(DisplayName = "A person filter or a one-value category filter identifies its field; a filter of several values does not")]
    public void FiltersIdentifyFields()
    {
        BoardOptions o = Nothing with { Who = "alice", Categories = new Dictionary<string, IReadOnlyList<string>> { ["priority"] = ["high"], ["label"] = ["bug", "feature"] } };

        Assert.Equal(["contributor", "priority"], BoardModel.ArrangedFields(o, "board", filters: true).Order());
        Assert.Empty(BoardModel.ArrangedFields(o, "board"));   // the list and the cards keep their columns and chips: only the details read the filters
    }

    // #wi265 1.2 (n1049): opening is a double click on the item, so the panel offers no Open or Done links
    [Fact(DisplayName = "The examined item's panel offers no Open or Done links, only All subtasks on the board")]
    public void NoOpenOrDoneLinks()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing);

        Assert.Empty(panel.FindAll(".ex-acts"));
        Assert.DoesNotContain(panel.FindAll("button"), b => b.TextContent.Trim() is "Open" or "Done");
        Assert.Single(panel.FindAll("button.ex-all-subtasks"));
    }

    // #wi265 1.4 (n1056): the waiting rows link to the work items, as #wi links do everywhere else, with their titles
    [Fact(DisplayName = "The waiting rows link to the work items that wait on the examined item and that it waits on, with their titles")]
    public void WaitingRowsLinkToTheItems()
    {
        int waiter = repo.CreateItem("waiting item"), needed = repo.CreateItem("needed item");
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing, examined =>
        {
            Assert.True(WorkItemsApi.AddDependency(waiter, examined).Success);
            Assert.True(WorkItemsApi.AddDependency(examined, needed).Success);
        });

        panel.WaitForAssertion(() => Assert.Single(panel.FindAll(".ex-line[data-line=waiting] a")), Wait);
        Assert.Equal($"#wi{waiter} waiting item", panel.Find(".ex-line[data-line=waiting] a").TextContent.Trim());
        Assert.Equal($"item/{waiter}", panel.Find(".ex-line[data-line=waiting] a").GetAttribute("href"));
        Assert.Equal($"#wi{needed} needed item", panel.Find(".ex-line[data-line=needs] a").TextContent.Trim());
        Assert.Equal($"item/{needed}", panel.Find(".ex-line[data-line=needs] a").GetAttribute("href"));
        Assert.Equal(["waiting on it", "it waits on"], panel.FindAll(".ex-line[data-line=waiting] span, .ex-line[data-line=needs] span").Select(s => s.TextContent.Trim()));
    }

    [Fact(DisplayName = "The examined item shows a 14-day sparkline of its feed entries per day in place of the subtask count")]
    public void VelocitySparkline()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing);

        Assert.DoesNotContain("subtasks", Lines(panel));
        panel.WaitForAssertion(() => Assert.NotEmpty(panel.FindAll(".ex-velocity svg polyline")), Wait);
        string points = panel.Find(".ex-velocity svg polyline").GetAttribute("points")!;
        Assert.Equal(14, points.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Matches(@"\d+ entr(y|ies) in the last 14 days", panel.Find(".ex-velocity").GetAttribute("data-hint")!);
    }

    [Fact(DisplayName = "Feed entries are counted per day over the last 14 days, oldest day first")]
    public void CountsPerDay()
    {
        DateOnly today = new(2026, 12, 4);
        DateTime[] at = [new(2026, 12, 4, 9, 0, 0), new(2026, 12, 4, 10, 0, 0), new(2026, 12, 1, 8, 0, 0), new(2026, 11, 21, 8, 0, 0), new(2026, 11, 20, 8, 0, 0)];

        int[] perDay = Velocity.PerDay(at, today);

        Assert.Equal(14, perDay.Length);
        Assert.Equal(2, perDay[13]);   // today
        Assert.Equal(1, perDay[10]);   // 1 Dec
        Assert.Equal(1, perDay[0]);    // 21 Nov, the first of the 14 days
        Assert.Equal(4, perDay.Sum()); // 20 Nov is before them
    }
}
