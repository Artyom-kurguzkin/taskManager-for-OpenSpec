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
/// #wi215 1.4: the examined item's details (the side menu beside the board, list or calendar) leave out the fields the view already shows by its columns, rows,
/// colour or a one-value filter (the list's own rule, BoardModel.ArrangedFields), and a sparkline of its feed per day takes the place of the subtask count.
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
    private IRenderedComponent<ExaminePanel> Examine(BunitContext ctx, BoardOptions options)
    {
        int id = repo.CreateItem("examined");
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.True(WorkItemsApi.SetContributors(id, ["alice"]).Success);
            Assert.True(WorkItemsApi.SetLabel(id, "bug").Success);
            Assert.True(WorkItemsApi.SetDates(id, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 20)).Success);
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

    private static List<string?> Lines(IRenderedComponent<ExaminePanel> panel) => [.. panel.FindAll(".ex-line").Select(l => l.GetAttribute("data-line"))];

    [Fact(DisplayName = "With nothing arranged or filtered the examined item shows its id, updated, start, due, contributors, priority, feature, status and label")]
    public void EveryFieldWhenNothingArranged()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing);

        Assert.Contains("#wi", panel.Find(".ex-title").TextContent);
        List<string?> lines = Lines(panel);
        foreach (string field in new[] { "feature", "status", "priority", "label", "who", "started", "due", "updated" }) Assert.Contains(field, lines);
        Assert.Contains("alice", panel.Find(".ex-line[data-line=who] b").TextContent);
    }

    [Fact(DisplayName = "Fields the board's columns, colour and a contributor filter already show are left out of the examined item")]
    public void ArrangedFieldsLeftOut()
    {
        using BunitContext ctx = new();
        IRenderedComponent<ExaminePanel> panel = Examine(ctx, Nothing with { GroupBy = "status", ColorBy = "feature", Who = "alice" });

        List<string?> lines = Lines(panel);
        Assert.DoesNotContain("status", lines);
        Assert.DoesNotContain("feature", lines);
        Assert.DoesNotContain("who", lines);
        foreach (string field in new[] { "priority", "label", "started", "due", "updated" }) Assert.Contains(field, lines);
    }

    [Fact(DisplayName = "A person filter or a one-value category filter identifies its field; a filter of several values does not")]
    public void FiltersIdentifyFields()
    {
        BoardOptions o = Nothing with { Who = "alice", Categories = new Dictionary<string, IReadOnlyList<string>> { ["priority"] = ["high"], ["label"] = ["bug", "feature"] } };

        Assert.Equal(["contributor", "priority"], BoardModel.ArrangedFields(o, "board", filters: true).Order());
        Assert.Empty(BoardModel.ArrangedFields(o, "board"));   // the list and the cards keep their columns and chips: only the details read the filters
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
