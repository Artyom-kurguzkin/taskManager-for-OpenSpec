using Bunit;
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
/// #wi265 1.3 (n1055, owner 6 Dec): the board's expanded cards leave out the properties the columns, rows or colour already show, and the menu's Organise section has a picker of the
/// other properties they show (feature, contributors, updated, subtasks, label, dates), saved with the board's view options.
/// </summary>
public sealed class ChoosingTheCardPropertiesTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-cardprops-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private static readonly BoardOptions Plain = new(GroupBy: "status", Swimlane: BoardModel.NoSwimlane, ColorBy: BoardModel.NoSwimlane);

    /// <summary>An item with a contributor, a label, dates and a subtask, on a board opened with these options; the item's id.</summary>
    private int Open(BunitContext ctx, BoardOptions options)
    {
        int id = repo.CreateItem("Carded");
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.True(WorkItemsApi.SetContributors(id, ["alice"]).Success);
            Assert.True(WorkItemsApi.SetLabel(id, "bug").Success);
            Assert.True(WorkItemsApi.SetDates(id, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 20)).Success);
            Assert.True(WorkItemsApi.AddSubtask(id, "a step").Success);
        }
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        ctx.Services.GetRequiredService<SettingsStore>().SaveBoard(workspace.Root!, options);
        return id;
    }

    private static List<string> Shown(IRenderedComponent<BoardPage> board, int id) =>
        [.. new[] { ".card-features", ".stamp-line", ".who-list", ".subs", ".tag.lbl", ".tag.dates" }.Where(s => board.FindAll($".card[data-id='{id}'] {s}").Count > 0)];

    [Fact(DisplayName = "An expanded card shows feature, updated, contributors, subtasks, label and dates until some are picked off")]
    public async Task EveryPropertyByDefault()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain);
        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        board.WaitForElement($".card[data-id='{id}'] .subs", Wait);

        Assert.Equal([".card-features", ".stamp-line", ".who-list", ".subs", ".tag.lbl", ".tag.dates"], Shown(board, id));
    }

    [Fact(DisplayName = "A property the board's columns, rows or colour show is not on the expanded card")]
    public async Task ArrangedPropertiesAreLeftOff()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain with { GroupBy = "label", Swimlane = "contributor", ColorBy = "due" });
        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        board.WaitForElement($".card[data-id='{id}'] .subs", Wait);

        List<string> shown = Shown(board, id);
        Assert.DoesNotContain(".tag.lbl", shown);   // the columns say the label
        Assert.DoesNotContain(".who-list", shown);   // the rows say the contributor
        Assert.Contains(".stamp-line", shown);
        Assert.Contains(".subs", shown);
    }

    [Fact(DisplayName = "A property picked off in the cards menu disappears from the expanded cards and is saved with the view options")]
    public async Task PickingAPropertyOff()
    {
        await using BunitContext ctx = new();
        int id = Open(ctx, Plain);
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        string root = ctx.Services.GetRequiredService<Workspace>().Root!;
        settings.ToggleMenuSection("organise");   // the sections start folded
        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        IRenderedComponent<SideNavOptions> menu = ctx.Render<SideNavOptions>(p => p.Add(c => c.ListView, "board"));
        board.WaitForElement($".card[data-id='{id}'] .who-list", Wait);

        await menu.InvokeAsync(() => menu.Find(".card-fields .menu-activator").Click());
        await menu.InvokeAsync(() => menu.Find("[data-card-field=contributor]").Click());

        board.WaitForAssertion(() => Assert.Empty(board.FindAll($".card[data-id='{id}'] .who-list")), Wait);
        Assert.Contains(".stamp-line", Shown(board, id));   // the others stay
        IReadOnlyList<string> saved = settings.Board(root).CardFields!;
        Assert.Equal(["dates", "feature", "label", "subtasks", "updated"], saved.Order());   // all but the contributors

        await menu.InvokeAsync(() => menu.Find(".card-fields .menu-activator").Click());
        await menu.InvokeAsync(() => menu.Find("[data-card-field=contributor]").Click());   // picked again: every one is on, which is the default (nothing saved)
        Assert.Null(settings.Board(root).CardFields);
        board.WaitForAssertion(() => Assert.NotEmpty(board.FindAll($".card[data-id='{id}'] .who-list")), Wait);
    }
}
