using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi285: a project gives a value of a colour field (a status, a label, a priority, a feature, a person) a palette colour of its own, saved in its openspec/config.yaml
/// (x-rtm.colours); the one colour function the board, list, calendar, charts and legend draw with reads it first, and "Default" takes it away.
/// </summary>
public sealed class ChoosingAGroupingValuesColourTests : IDisposable
{
    private readonly DemoRepo main = new();
    private readonly DemoRepo other = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-colours-" + Guid.NewGuid().ToString("N")[..8] + ".json");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    public void Dispose()
    {
        main.Dispose();
        other.Dispose();
        try { File.Delete(settingsFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Saves an override as the app does (the project's writer is the window's, here the command itself) and publishes the configuration the colours read.</summary>
    private static void Colour(DemoRepo repo, string field, string value, string? token)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        (bool ok, string message) = WorkItemsApi.SetColour(field, value, token);
        Assert.True(ok, message);
        BoardConfigCache.Current();
    }

    private static WorkItem Item(DemoRepo repo, string title, string? label = null, string? feature = null)
    {
        int id = repo.CreateItem(title);
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        if (label is not null) Assert.True(WorkItemsApi.SetLabel(id, label).Success);
        WorkItem item = WorkItemsApi.Get(id)!;
        return feature is null ? item : item with { Features = [new FeatureLink(feature, false)] };
    }

    [Fact(DisplayName = "A colour chosen for a status, a label or a feature is the colour the board gives its items")]
    public void AnOverrideChangesTheColourOfAValue()
    {
        WorkItem item = Item(main, "Coloured", label: "bug", feature: "billing");
        using (IDisposable scope = OpenSpecStoreApi.InRepo(main.Path))
        {
            BoardConfigCache.Current();
            Assert.Equal(Ui.Pick("billing"), BoardModel_ColourOf(item, "feature"));   // none yet: the stable pick by name
            Assert.Equal("--peach", BoardModel_ColourOf(item, "label"));
            Assert.Equal(Ui.Band(item.Status), BoardModel_ColourOf(item, "status"));
        }

        Colour(main, "status", item.Status, "--rose");
        Colour(main, "label", "bug", "--teal");
        Colour(main, "feature", "billing", "--orchid");

        using (IDisposable scope = OpenSpecStoreApi.InRepo(main.Path))
        {
            Assert.Equal("--rose", BoardModel_ColourOf(item, "status"));
            Assert.Equal("--teal", BoardModel_ColourOf(item, "label"));
            Assert.Equal("--orchid", BoardModel_ColourOf(item, "feature"));
            Assert.Equal("--rose", Ui.Band(item.Status));
            Assert.Equal("--teal", Ui.LabelColor("bug"));
            Assert.Equal("--orchid", BoardModel_ColourOf(item, "feature", BoardModel_Map("feature", item)));   // and the colour map the cards carry has it
        }
    }

    [Fact(DisplayName = "Choosing Default takes a value's colour override away and it has its own colour again")]
    public void DefaultRemovesTheOverride()
    {
        WorkItem item = Item(main, "Back to default", label: "bug");
        Colour(main, "label", "bug", "--teal");
        Colour(main, "status", item.Status, "--rose");
        Colour(main, "label", "bug", null);
        Colour(main, "status", item.Status, null);

        using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Equal("--peach", BoardModel_ColourOf(item, "label"));
        Assert.Equal(Ui.Band(item.Status), BoardModel_ColourOf(item, "status"));
        Assert.Empty(WorkItemsApi.GetColours());
        Assert.DoesNotContain("colours", File.ReadAllText(Path.Combine(main.Path, "openspec", "config.yaml")));
    }

    [Fact(DisplayName = "A colour override belongs to its project: another project keeps the built-in colour, and the choice is in the project's config.yaml")]
    public void OverridesArePerProject()
    {
        Colour(main, "status", "Blocked", "--teal");
        Colour(other, "status", "Blocked", "--sand");
        WorkItem item = Item(main, "Blocked one");

        using (IDisposable scope = OpenSpecStoreApi.InRepo(main.Path)) Assert.Equal("--teal", Ui.Band("Blocked"));
        using (IDisposable scope = OpenSpecStoreApi.InRepo(other.Path)) Assert.Equal("--sand", Ui.Band("Blocked"));
        DemoRepo third = new();
        try { using IDisposable scope = OpenSpecStoreApi.InRepo(third.Path); BoardConfigCache.Current(); Assert.Equal("--peach", Ui.Band("Blocked")); }
        finally { third.Dispose(); }

        string yaml = File.ReadAllText(Path.Combine(main.Path, "openspec", "config.yaml"));
        Assert.Contains("colours:", yaml);
        Assert.Contains("--teal", yaml);
        BoardConfigCache.Invalidate(main.Path);   // read again from the file, as another computer that pulled it does
        using (IDisposable scope = OpenSpecStoreApi.InRepo(main.Path)) { BoardConfigCache.Current(); Assert.Equal("--teal", Ui.Band("Blocked")); }
        Assert.NotNull(item);
    }

    [Fact(DisplayName = "A colour that is not a palette token is refused and nothing is written")]
    public void OnlyPaletteTokensAreAccepted()
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);
        (bool ok, _) = WorkItemsApi.SetColour("status", "Blocked", "#ff0000");
        Assert.False(ok);
        Assert.Empty(WorkItemsApi.GetColours());
    }

    [Fact(DisplayName = "The side menu's legend names each value by its key so a swatch can recolour it, and shows its override")]
    public void TheLegendFollowsTheOverride()
    {
        WorkItem item = Item(main, "In the legend", label: "bug");
        Colour(main, "label", "bug", "--teal");
        using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);

        var legend = BoardModel.Legend([item], [], new BoardOptions { ColorBy = "label" });

        Assert.Equal(("bug", "--teal", "bug"), Assert.Single(legend));
    }

    [Fact(DisplayName = "A swatch on a status in Settings saves the picked palette colour for the project, and Default takes it away")]
    public async Task TheSettingsSwatchSavesTheColour()
    {
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(main.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        IRenderedComponent<StatusesSection> section = ctx.Render<StatusesSection>(p => p.Add(c => c.Root, main.Path));

        await section.Find("li[data-status='Blocked'] .sw-btn").ClickAsync(new());
        await section.FindAll("[data-colour-token='--rose']").Single().ClickAsync(new());

        section.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);
            Assert.Equal("--rose", WorkItemsApi.GetColours()["status"]["Blocked"]);
        }, Wait);
        section.WaitForAssertion(() => Assert.Contains("--rose", section.Find("li[data-status='Blocked'] .st-name").GetAttribute("style")), Wait);

        await section.Find("li[data-status='Blocked'] .sw-btn").ClickAsync(new());
        await section.FindAll("[data-colour-token='default']").Single().ClickAsync(new());
        section.WaitForAssertion(() =>
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);
            Assert.Empty(WorkItemsApi.GetColours());
        }, Wait);
    }

    [Fact(DisplayName = "Renaming a status carries its colour to the new name")]
    public void RenamingAStatusKeepsItsColour()
    {
        Colour(main, "status", "Blocked", "--teal");
        using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);
        (bool ok, string message) = WorkItemsApi.RenameStatus("Blocked", "Stuck");
        Assert.True(ok, message);
        IReadOnlyDictionary<string, string> statuses = WorkItemsApi.GetColours()["status"];
        Assert.Equal("--teal", statuses["Stuck"]);
        Assert.False(statuses.ContainsKey("Blocked"), "the old name kept the colour");
        BoardConfigCache.Current();
        Assert.Equal("--teal", Ui.Band("Stuck"));
    }

    [Fact(DisplayName = "On a board of several projects a card wears its own project's colours, band and label tag, not those of the project in scope")]
    public async Task ACardWearsItsOwnProjectsColours()
    {
        WorkItem item = Item(other, "Other's card", label: "bug");
        Colour(other, "label", "bug", "--sand");
        Colour(main, "label", "bug", "--teal");
        Colour(main, "status", item.Status, "--rose");
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> overrides;
        IReadOnlyDictionary<string, string> map;
        using (IDisposable scope = OpenSpecStoreApi.InRepo(other.Path))
        {
            overrides = BoardConfigCache.Snapshot().Colours;
            map = BoardModel.ColourMap("status", [item], []);
        }

        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        using IDisposable mainScope = OpenSpecStoreApi.InRepo(main.Path);   // the window's scope is the main project, whose overrides differ
        IRenderedComponent<WorkItemCard> card = ctx.Render<WorkItemCard>(p => p.Add(c => c.Item, item).Add(c => c.Options, new BoardOptions { ColorBy = "status" })
            .Add(c => c.Colours, map).Add(c => c.Overrides, overrides));

        Assert.Contains("--sand", card.Find(".tag.lbl").GetAttribute("style"));
        Assert.NotEqual("--rose", map[item.Status]);   // the other project's own status colour
        Assert.Contains($"var({map[item.Status]})", card.Find(".band").GetAttribute("style"));
    }

    private static string BoardModel_ColourOf(WorkItem item, string field, IReadOnlyDictionary<string, string>? map = null) =>
        BoardModel.ColourOf(item, field, null, map);

    private static IReadOnlyDictionary<string, string> BoardModel_Map(string field, WorkItem item) =>
        BoardModel.ColourMap(field, [item], [new Features.PublicDTOs.Feature("billing", "Billing", "")]);
}
