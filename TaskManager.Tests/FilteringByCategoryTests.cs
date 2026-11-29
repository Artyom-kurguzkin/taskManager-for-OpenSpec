using Features.PublicDTOs;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

public sealed class FilteringByCategoryTests
{
    // two open projects: the same feature name has a different path in each
    private static readonly Feature[] FeaturesA = [new("functional/banking", "Banking", "Functional"), new("functional/remittances", "Remittances", "Functional")];
    private static readonly Feature[] FeaturesB = [new("billing/banking", "Banking", "Billing"), new("billing/invoices", "Invoices", "Billing")];

    private static WorkItem W(int id, string status, string priority, string? label, params string[] features) =>
        new(id, $"f{id}", $"/repo/f{id}", $"Item {id}", status, priority, [],
            features.Select(f => new FeatureLink(f, false)).ToList(), [], new Dictionary<string, string>(),
            status == "Completed", new DateTime(2026, 9, 1), new DateTime(2026, 10, id), null, Label: label);

    private static readonly WorkItem[] ItemsA =
    [
        W(1, "In Progress", "high", "bug", "functional/banking"),
        W(2, "Backlog", "low", "feature", "functional/remittances"),
        W(3, "In Progress", "low", null),
        W(4, "Completed", "high", "bug", "functional/banking", "functional/remittances"),
    ];

    private static readonly WorkItem[] ItemsB =
    [
        W(11, "In Progress", "high", "feature", "billing/banking"),
        W(12, "Blocked", "low", "bug", "billing/invoices"),
        W(13, "In Progress", "low", "enhancement", "billing/invoices"),
    ];

    private static BoardOptions Pick(params (string Category, string[] Values)[] picks) =>
        new(SortBy: "id", Categories: picks.ToDictionary(p => p.Category, p => (IReadOnlyList<string>)p.Values));

    /// <summary>The ids both projects show under the options, as the board shows them: each project built on its own, with the shared status columns.</summary>
    private static int[] Shown(BoardOptions o)
    {
        IReadOnlyList<FieldValue> statuses = BoardModel.StatusColumns([WorkItems.WorkItemsApi.Statuses, WorkItems.WorkItemsApi.Statuses]);
        IEnumerable<WorkItem> Of(WorkItem[] items, Feature[] features) =>
            BoardModel.Build(items, features, new Dictionary<string, IReadOnlyList<string>>(), o, null, statuses).SelectMany(s => s.Columns).SelectMany(c => c.Items);
        return [.. Of(ItemsA, FeaturesA).Concat(Of(ItemsB, FeaturesB)).Select(i => i.Id).Order()];
    }

    [Fact(DisplayName = "Status filter keeps only items in the picked statuses across projects")]
    public void StatusAcrossProjects()
    {
        Assert.Equal([1, 3, 11, 13], Shown(Pick(("status", ["In Progress"]))));
        Assert.Equal([1, 3, 4, 11, 12, 13], Shown(Pick(("status", ["In Progress", "Completed", "Blocked"]))));
        Assert.Equal([1, 2, 3, 4, 11, 12, 13], Shown(new BoardOptions(SortBy: "id")));   // no filter: everything
        Assert.Equal([1, 3, 11, 13], BoardModel.Filtered([.. ItemsA, .. ItemsB], Pick(("status", ["In Progress"]))).Select(i => i.Id).Order());   // the analytics and the counts read the same filter
    }

    [Fact(DisplayName = "Two categories must both match")]
    public void CategoriesAreAnded()
    {
        Assert.Equal([1, 11], Shown(Pick(("status", ["In Progress"]), ("priority", ["high"]))));
        Assert.Equal([3, 13], Shown(Pick(("status", ["In Progress"]), ("priority", ["low"]))));   // low is every item that is not high
        Assert.Equal([1], Shown(Pick(("status", ["In Progress"]), ("priority", ["high"]), ("label", ["bug"]))));
    }

    [Fact(DisplayName = "Values of one category match any")]
    public void ValuesAreOred()
    {
        Assert.Equal([2, 3, 12], Shown(Pick(("status", ["Backlog", "In Progress", "Blocked"]), ("label", ["feature", "Unlabeled", "bug"]), ("priority", ["low"]))));
        Assert.Equal([1, 2, 4, 11, 12], Shown(Pick(("label", ["bug", "feature"]))));
    }

    [Fact(DisplayName = "A feature filter matches by name across projects")]
    public void FeatureByName()
    {
        // "Banking" is two different paths, one per project; both match by name
        Assert.Equal([1, 4, 11], Shown(Pick(("feature", ["Banking"]))));
        Assert.Equal([1, 2, 4, 11], Shown(Pick(("feature", ["Banking", "Remittances"]))));   // item 4 has both and shows once
        Assert.Equal([12, 13], Shown(Pick(("feature", ["Invoices"]))));
    }

    [Fact(DisplayName = "Unlabeled and Unassigned match items without one")]
    public void ItemsWithoutOne()
    {
        Assert.Equal([3], Shown(Pick(("label", ["Unlabeled"]))));
        Assert.Equal([3], Shown(Pick(("feature", ["Unassigned"]))));
        Assert.Equal([2, 3], Shown(Pick(("feature", ["Unassigned", "Remittances"]), ("status", ["Backlog", "In Progress"]), ("priority", ["low"]))));
    }

    [Fact(DisplayName = "A category with every value picked filters nothing")]
    public void EveryValueFiltersNothing()
    {
        IReadOnlyList<(IReadOnlyList<WorkItem>, IReadOnlyList<Feature>, IReadOnlyList<string>)> projects =
            [(ItemsA, FeaturesA, WorkItems.WorkItemsApi.Statuses), (ItemsB, FeaturesB, WorkItems.WorkItemsApi.Statuses)];
        int[] everything = Shown(new BoardOptions(SortBy: "id"));
        foreach (string category in BoardModel.FilterCategories)
            Assert.Equal(everything, Shown(Pick((category, [.. BoardModel.CategoryValues(category, projects)]))));

        Assert.Equal(everything, Shown(Pick(("status", []))));           // an empty list filters nothing
        Assert.Equal(everything, Shown(new BoardOptions(SortBy: "id", Categories: new Dictionary<string, IReadOnlyList<string>>())));

        // the value lists: statuses in board order, features merged by name, the items without one last
        Assert.Equal(WorkItems.WorkItemsApi.Statuses, BoardModel.CategoryValues("status", projects));
        Assert.Equal(["Banking", "Remittances", "Invoices", "Unassigned"], BoardModel.CategoryValues("feature", projects));
        Assert.Equal(["high", "low"], BoardModel.CategoryValues("priority", projects));
        Assert.Equal([.. WorkItems.WorkItemsApi.Labels, "Unlabeled"], BoardModel.CategoryValues("label", projects));
    }

    [Fact(DisplayName = "Category filter survives a settings round trip")]
    public void SettingsRoundTrip()
    {
        string file = Path.Combine(Path.GetTempPath(), "rtm-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            new SettingsStore(file).SaveBoard(@"C:\repo", Pick(("status", ["In Progress", "Blocked"]), ("priority", ["high"])));

            BoardOptions loaded = new SettingsStore(file).Board(@"C:\repo");

            Assert.Equal(["In Progress", "Blocked"], BoardModel.Picked(loaded, "status"));
            Assert.Equal(["high"], BoardModel.Picked(loaded, "priority"));
            Assert.Empty(BoardModel.Picked(loaded, "label"));
            Assert.Equal([1, 11], Shown(loaded));
            Assert.Null(new SettingsStore(file).Board(@"C:\other").Categories);
        }
        finally { File.Delete(file); }
    }

    [Fact(DisplayName = "Filters summary names the category and its values")]
    public void SummaryNamesIt()
    {
        Assert.Empty(BoardModel.CategoryLabels(new BoardOptions()));
        Assert.Equal(["status: In Progress"], BoardModel.CategoryLabels(Pick(("status", ["In Progress"]))));
        Assert.Equal(["status: In Progress, Blocked", "priority: high", "label: bug"], BoardModel.CategoryLabels(Pick(("label", ["bug"]), ("priority", ["high"]), ("status", ["In Progress", "Blocked"]))));
        Assert.Empty(BoardModel.CategoryLabels(Pick(("status", []))));
    }
}
