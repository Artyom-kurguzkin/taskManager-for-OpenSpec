using Features.PublicDTOs;
using TaskManager.Components.Pages;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

public sealed class HidingEmptyCategoriesTests
{
    private static readonly Feature[] Features =
    [
        new("functional/banking", "Banking", "Functional"),
        new("functional/remittances", "Remittances", "Functional"),
        new("non-functional/security", "Security", "Non-Functional"),
    ];

    private static WorkItem W(int id, string status, string feature, string priority = "low") =>
        new(id, $"f{id}", $"/repo/f{id}", $"Item {id}", status, priority, ["Tom"],
            [new FeatureLink(feature, false)], [], new Dictionary<string, string>(),
            status == "Completed", new DateTime(2026, 9, 1), new DateTime(2026, 10, 1), null);

    // statuses in use: Backlog, In Progress, Completed; the built-in list has more (Planned, Confirmed, Blocked, In Review ...)
    private static readonly WorkItem[] Items =
    [
        W(1, "Backlog", "functional/banking"),
        W(2, "In Progress", "functional/banking", "high"),
        W(3, "Completed", "functional/banking"),
    ];

    private static readonly Dictionary<string, IReadOnlyList<string>> Lanes = [];

    private static IReadOnlyList<BoardSection> Build(BoardOptions o, params WorkItem[] items) => BoardModel.Build(items.Length == 0 ? Items : items, Features, Lanes, o);

    [Fact(DisplayName = "Empty status columns are not drawn by default")]
    public void EmptyStatusColumnsAreNotDrawn()
    {
        BoardSection section = Assert.Single(Build(new BoardOptions()));
        Assert.Equal(["Backlog", "In Progress", "Completed"], section.Columns.Select(c => c.Key));
        Assert.All(section.Columns, c => Assert.NotEmpty(c.Items));

        // by feature too: Remittances and Security hold nothing
        BoardSection byFeature = Assert.Single(Build(new BoardOptions(GroupBy: "feature")));
        Assert.Equal(["functional/banking"], byFeature.Columns.Select(c => c.Key));
    }

    [Fact(DisplayName = "Show empty draws the empty columns again")]
    public void ShowEmptyDrawsThemAgain()
    {
        BoardSection section = Assert.Single(Build(new BoardOptions(ShowEmpty: true)));
        Assert.True(section.Columns.Count > 3);
        Assert.Contains(section.Columns, c => c.Items.Count == 0);
        Assert.Equal(3, Build(new BoardOptions(GroupBy: "feature", ShowEmpty: true)).Single().Columns.Count);
    }

    [Fact(DisplayName = "A column empty in one project but not another is kept")]
    public void ColumnEmptyInOneProjectIsKept()
    {
        BoardOptions o = new();
        WorkItem[] other = [W(7, "In Review", "functional/remittances")];
        IReadOnlyList<BoardSection> a = BoardModel.Build(Items, Features, Lanes, o with { ShowEmpty = true });
        IReadOnlyList<BoardSection> b = BoardModel.Build(other, Features, Lanes, o with { ShowEmpty = true });
        IReadOnlyList<IReadOnlyList<BoardSection>> kept = BoardModel.DropEmpty([a, b], o);

        string[] keys = [.. kept[0][0].Columns.Select(c => c.Key)];
        Assert.Equal(keys, kept[1][0].Columns.Select(c => c.Key));   // one header row serves both projects
        Assert.Contains("In Review", keys);                            // empty in the first project, not in the second
        Assert.Contains("Backlog", keys);                              // empty in the second project, not in the first
        Assert.DoesNotContain("Blocked", keys);                        // empty in both
        Assert.Empty(kept[0][0].Columns.Single(c => c.Key == "In Review").Items);
    }

    [Fact(DisplayName = "Empty swimlane rows are not drawn")]
    public void EmptySwimlaneRowsAreNotDrawn()
    {
        BoardSection section = Assert.Single(Build(new BoardOptions(Swimlane: "feature")));
        SwimRow row = Assert.Single(section.Rows!);
        Assert.Equal("functional/banking", row.Key);
        Assert.Equal(section.Columns.Count, row.Columns.Count);   // the rows' cells stay in step with the columns

        Assert.Equal(3, Build(new BoardOptions(Swimlane: "feature", ShowEmpty: true)).Single().Rows!.Count);   // one row per feature, empty or not
    }

    [Fact(DisplayName = "Empty list groups are not drawn")]
    public void EmptyListGroupsAreNotDrawn()
    {
        BoardOptions list = new BoardOptions(ListGroupBy: "status").ForList();
        IReadOnlyList<GridRow> rows = BoardModel.Rows(Build(list), new Dictionary<string, string>());
        Assert.All(rows, r => Assert.NotNull(r.Item));   // no "No items" placeholder rows
        Assert.Equal(3, rows.Select(r => r.Group).Distinct().Count());

        IReadOnlyList<GridRow> shown = BoardModel.Rows(Build(list with { ShowEmpty = true }), new Dictionary<string, string>());
        Assert.Contains(shown, r => r.Item is null);
    }

    [Fact(DisplayName = "Empty columns are not listed as hidden")]
    public void EmptyColumnsAreNotListedAsHidden()
    {
        BoardOptions o = new(Hidden: ["status:Completed", "status:Blocked"]);   // Completed holds an item, Blocked none; both hidden by hand
        Dictionary<string, int> counts = BoardModel.HiddenCounts(Items, Features, Lanes, o);
        Assert.Equal(1, counts["status:Completed"]);
        Assert.Equal(0, counts["status:Blocked"]);   // a column the user hid stays in the list, empty or not
        Assert.DoesNotContain("status:Planned", counts.Keys);   // an empty one nobody hid is not there

        BoardSection section = Assert.Single(BoardModel.Build(Items, Features, Lanes, o));
        Assert.DoesNotContain(section.Columns, c => c.Key is "Completed" or "Blocked");
    }

    // two projects as the page builds them: every category drawn first, the empty ones dropped after
    private static IReadOnlyList<IReadOnlyList<BoardSection>> Projects(BoardOptions o, params WorkItem[][] each) =>
        BoardModel.DropEmpty([.. each.Select(items => BoardModel.Build(items, Features, Lanes, o with { ShowEmpty = true }))], o);

    private static readonly WorkItem[] Quiet = [W(9, "Backlog", "functional/banking")];   // nothing In Progress or Blocked

    [Fact(DisplayName = "A list group empty in its own project is not drawn")]
    public void ListGroupEmptyInItsOwnProjectIsNotDrawn()
    {
        BoardOptions o = new BoardOptions(View: "list", ListGroupBy: "status", Categories: new Dictionary<string, IReadOnlyList<string>> { ["status"] = ["In Progress", "Blocked"] });
        WorkItem[] busy = [W(1, "In Progress", "functional/banking"), W(2, "In Progress", "functional/banking"), W(3, "Blocked", "functional/banking")];
        IReadOnlyList<IReadOnlyList<BoardSection>> kept = Projects(o.ForList(), busy, [W(7, "In Progress", "functional/banking")]);

        Assert.Equal(["In Progress", "Blocked"], kept[0][0].Columns.Select(c => c.Key));
        Assert.Equal(["In Progress"], kept[1][0].Columns.Select(c => c.Key));   // Blocked is empty in this project, though not in the other
        Assert.All(kept.SelectMany(p => BoardModel.Rows(p, new Dictionary<string, string>())), r => Assert.NotNull(r.Item));   // no "No items" row

        // the board keeps the shared header row: one set of columns for both
        IReadOnlyList<IReadOnlyList<BoardSection>> board = Projects(o with { View = "board", GroupBy = "status" }, busy, [W(7, "In Progress", "functional/banking")]);
        Assert.Equal(board[0][0].Columns.Select(c => c.Key), board[1][0].Columns.Select(c => c.Key));
    }

    [Fact(DisplayName = "A calendar group empty in its own project is not drawn")]
    public void CalendarGroupEmptyInItsOwnProjectIsNotDrawn()
    {
        BoardOptions o = new(View: "calendar", Categories: new Dictionary<string, IReadOnlyList<string>> { ["status"] = ["In Progress", "Blocked"] });
        WorkItem[] busy = [W(1, "In Progress", "functional/banking"), W(3, "Blocked", "functional/banking")];
        IReadOnlyList<IReadOnlyList<BoardSection>> kept = Projects(o, busy, [W(7, "In Progress", "functional/banking")]);

        Assert.Equal(["In Progress", "Blocked"], kept[0][0].Columns.Select(c => c.Key));
        Assert.Equal(["In Progress"], kept[1][0].Columns.Select(c => c.Key));
    }

    [Fact(DisplayName = "A project with nothing shown is not drawn")]
    public void ProjectWithNothingShownIsNotDrawn()
    {
        BoardOptions o = new(Categories: new Dictionary<string, IReadOnlyList<string>> { ["status"] = ["In Progress", "Blocked"] });
        WorkItem[] busy = [W(1, "In Progress", "functional/banking")];
        foreach (string view in new[] { "board", "list", "calendar" })
        {
            BoardOptions v = o with { View = view };
            IReadOnlyList<IReadOnlyList<BoardSection>> kept = Projects(view == "list" ? v.ForList() : v, busy, Quiet);
            Assert.Equal([true, false], BoardModel.DrawnProjects(kept, v));
        }

        // nothing shown in any project: everything is drawn as before, so the board is still there to add a first card
        IReadOnlyList<IReadOnlyList<BoardSection>> none = Projects(o, Quiet, Quiet);
        Assert.Equal([true, true], BoardModel.DrawnProjects(none, o));
        Assert.True(none[0][0].Columns.Count > 1);
    }

    [Fact(DisplayName = "Show empty draws empty projects and groups again")]
    public void ShowEmptyDrawsEmptyProjectsAndGroupsAgain()
    {
        BoardOptions o = new(View: "list", ListGroupBy: "status", ShowEmpty: true, Categories: new Dictionary<string, IReadOnlyList<string>> { ["status"] = ["In Progress", "Blocked"] });
        WorkItem[] busy = [W(1, "In Progress", "functional/banking"), W(3, "Blocked", "functional/banking")];
        IReadOnlyList<IReadOnlyList<BoardSection>> kept = Projects(o.ForList(), busy, Quiet);

        Assert.Equal([true, true], BoardModel.DrawnProjects(kept, o));
        Assert.Equal(kept[0][0].Columns.Select(c => c.Key), kept[1][0].Columns.Select(c => c.Key));
        Assert.Contains(BoardModel.Rows(kept[1], new Dictionary<string, string>()), r => r.Item is null);   // the empty group's "No items" row is back
    }
}
