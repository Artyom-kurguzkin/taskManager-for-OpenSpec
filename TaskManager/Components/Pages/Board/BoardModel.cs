using Features;
using TaskManager.Components;
using Features.PublicDTOs;
using WorkItems;
using WorkItems.PublicDTOs;
using Notes.PublicDTOs;
using TaskManager.AppState;
using TaskManager.Helpers;

namespace TaskManager.Components.Pages;

/// <summary>What the board/list is showing. Remembered per repository in the settings file.</summary>
public sealed record BoardOptions(
    string GroupBy = "status",     // the columns: status | feature | label | priority | contributor | due | started
    string Swimlane = "none",      // the rows (board rows, list outer groups, roadmap groups): none or any column field
    string ColorBy = "status",     // what the card bands, list stripes and roadmap bars are coloured by: none or any column field
    string SortBy = "priority",    // priority | feature | who | modified | created | status | title | id | manual (my order)
    int SortDir = 1,
    string Who = "all",
    string Period = "all",         // due in: all | overdue | today | week | month | none
    string Category = "all",       // legacy; kept for deserialization, unused
    string Unit = "tasks",         // tasks | subtasks
    string View = "board",         // board | list
    bool Compact = false,          // the board: cards show only their title band
    bool ShowSubtasks = false,     // the list: every row shows its subtasks (otherwise only rows opened by their chevron)
    IReadOnlyList<string>? Hidden = null,   // ColumnKey of columns taken off the board
    IReadOnlyList<string>? Order = null,    // column and card (item:<id>) keys in the user's order; anything not listed keeps its usual place after them
    string? ListSettings = null,            // the list view's grid settings (column widths, order, sort, filters) as JSON
    DateOnly? ChangedFrom = null,           // the filter: only work that changed from this day ...
    DateOnly? ChangedTo = null,             // ... to this one (both set, or both null = off)
    IReadOnlyList<ChartSpec>? Charts = null,   // the Analytics view's charts; null = the two defaults (AnalyticsModel.DefaultCharts)
    TimeOnly? ChangedFromTime = null,       // the changed period's time within its first day (null = from 00:00) ...
    TimeOnly? ChangedToTime = null,         // ... and within its last day (null = to the end of it)
    string? ListGroupBy = null,             // the list's groups: none or any column field; null = never chosen, which the list shows as none (SettingsStore.Board fills it in)
    string? ListSwimlane = null,            // the list's subgroups, the same
    IReadOnlyList<StatusMerge>? Merges = null,   // status columns the user said mean the same thing, shown as one column when several projects are open (never written into a project)
    string Commit = "any",                       // the filter: any | uncommitted | a commit's short hash: only the work items whose files that commit (or the work tree) changed
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Categories = null,   // the filter by category: status | priority | label | feature to the values picked (an item needs one of them for each category); a missing or empty category filters nothing
    bool MergesInLogs = false,   // the merges are events in the projects' logs (#wi244), and Merges is what replaying them left: false = Merges is still what an older version saved here, and is written to the logs once
    string CalendarScale = "day",           // the calendar's column (#wi259): day | week | fortnight | month | year
    DateOnly? CalendarAt = null,            // the first day the calendar showed (its scroll spot); null = just before today
    bool? CalendarItemsOpen = null,         // the calendar's items column: null = never chosen, folded to a narrow rail (#wi259 n1021); only a click on its fold control sets it (the old CalendarItemsShut key, saved on every scroll, is no longer read)
    IReadOnlyList<string>? CardFields = null,   // the properties the board's expanded cards show (BoardModel.CardFields keys), less the ones the view arranges by; null = all of them (#wi265 1.3)
    IReadOnlyList<string>? Collapsed = null,    // ColumnKey of board columns collapsed to a narrow strip (name and count, no cards) that still takes drops (#wi278 2.4)
    int? CalendarItemsWidth = null)             // the calendar's items column width in px, dragged by its splitter (#wi256 1.1); null = the default (RoadmapModel.DefaultItemsWidth)
{
    /// <summary>The options as the list view reads them: its groups and subgroups in place of the board's columns and rows (none until chosen).</summary>
    public BoardOptions ForList() => this with { GroupBy = ListGroupBy ?? BoardModel.NoSwimlane, Swimlane = ListSwimlane ?? BoardModel.NoSwimlane };

    /// <summary>A changed period is set: items that did not change in it are left out.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ChangedOn => ChangedFrom is not null && ChangedTo is not null;
}

/// <summary>Statuses of different projects that mean the same thing ("completed", "Completed", "Done"): shown as one column called <see cref="Name"/>. A view setting, matched by exact status text.</summary>
public sealed record StatusMerge(string Name, IReadOnlyList<string> Statuses);

/// <summary><see cref="Absent"/>: a status column of another project that this project does not have (kept only so a shared header row stays aligned; a drop on it asks to add the status).</summary>
public sealed record BoardColumn(string Key, string Label, IReadOnlyList<WorkItem> Items, IReadOnlyList<string> Lanes, bool Absent = false);

/// <summary><see cref="Rows"/> is set when the options ask for rows: the section split by the row field, each row spanning every column.</summary>
public sealed record BoardSection(string? Category, IReadOnlyList<BoardColumn> Columns, IReadOnlyList<SwimRow>? Rows = null);

/// <summary>One value of a field (a column or a row): its key, its label and which items have it.</summary>
public sealed record FieldValue(string Key, string Label, Func<WorkItem, bool> Match);

/// <summary>One row across a section's columns. <see cref="Key"/> is the value a drop sets ("" for no rows, <see cref="BoardModel.NoRow"/> for "no value").</summary>
public sealed record SwimRow(string Key, string Label, IReadOnlyList<BoardColumn> Columns)
{
    /// <summary>The row's items, each once (an item in several columns is one item).</summary>
    public IReadOnlyList<WorkItem> Items => [.. Columns.SelectMany(c => c.Items).DistinctBy(i => i.Id)];
}

/// <summary>
/// A column's items in one row: the unit the arrow keys step in. <see cref="Column"/> and <see cref="Row"/> are the indexes in the section's
/// columns and rows; <see cref="Swim"/> is the row's key (null when the section has no rows); <see cref="Items"/> is the column holding only the row's items.
/// </summary>
public sealed record BoardCell(int Column, int Row, string? Swim, BoardColumn Items);

/// <summary>Where the arrow keys carry the selection: the cell, and the item to land in front of (null = last).</summary>
public sealed record ArrowMove(BoardCell Target, int? Before);

/// <summary>
/// One row of the list view: a work item in one of the board's columns (an item in several features appears once per column).
/// An empty column gets one row with no item, so the column still shows as a group. The flat properties feed the grid's
/// sorting and filtering.
/// </summary>
public sealed record GridRow(int Group, BoardColumn Column, string? Category, WorkItem? Item, int Position, string Feature, string Root = "", string Project = "", string Swim = "", string SwimLabel = "", int SwimIndex = 0, int OpenBugs = 0)
{
    public string Key => $"{Group}:{Swim}:{Item?.Id ?? 0}";   // an item in two row values of one column (features, people) is two rows
    public int Id => Item?.Id ?? 0;
    public string Title => Item?.Title ?? "";
    public string Status => Item?.Status ?? "";
    public string Label => Item?.Label ?? "";
    public string Contributors => Item is null ? "" : string.Join(", ", Item.Contributors);
    public string Priority => Item?.Priority ?? "";
    public int Progress => Item is null ? 0 : SubtaskTally.Percent(Item, OpenBugs);
    public DateTime? Modified => Item?.Modified;
    public DateTime? Started => Item?.Started?.ToDateTime(TimeOnly.MinValue);
    public DateTime? Due => Item?.Due?.ToDateTime(TimeOnly.MinValue);
    public DateTime? Moved => Item is null ? null : Item.Moved?.ToDateTime(TimeOnly.MinValue) ?? Item.Created.Date;   // never recorded: the creation date
}

/// <summary>Pure arrangement of work items into board sections and columns (no IO, so it is unit-tested directly).</summary>
public static class BoardModel
{
    /// <summary>The fields columns, rows and colour can use, in the side menu's order.</summary>
    public static readonly IReadOnlyList<string> Fields = ["status", "feature", "label", "priority", "contributor", "due", "started"];

    /// <summary>Row key of the row holding the items without a value (no feature, no label, no contributor): "" means "no rows at all".</summary>
    public const string NoRow = "~";

    public static IReadOnlyList<BoardSection> Build(
        IReadOnlyList<WorkItem> items, IReadOnlyList<Feature> features, IReadOnlyDictionary<string, IReadOnlyList<string>> lanes, BoardOptions o, DateOnly? today = null,
        IReadOnlyList<FieldValue>? statusColumns = null)
    {
        DateOnly now = today ?? Ui.Today();
        List<WorkItem> visible = Visible(items, o, now, features);
        BoardColumn Col(FieldValue v) =>
            new(v.Key, v.Label, visible.Where(v.Match).ToList(), lanes.TryGetValue(v.Key, out IReadOnlyList<string>? l) ? l : []);

        // columns: the items without a value first (never hidden or reordered), then the values in the user's order
        IReadOnlyList<FieldValue> values = Values(o.GroupBy, items, visible, features, now, statusColumns);
        List<BoardColumn> columns =
        [
            .. values.Where(v => v.Key == Unassigned).Select(Col),
            .. Arrange(values.Where(v => v.Key != Unassigned), v => ColumnKey(o, v.Key), o, inPlace: o.GroupBy == "status").Select(Col),
        ];

        // rows: the same values for the row field, in the user's order without the hidden ones, each a copy of every column holding only the row's items
        List<SwimRow>? rows = o.Swimlane == NoSwimlane ? null :
        [
            .. Arrange(Values(o.Swimlane, items, visible, features, now, statusColumns), v => RowKey(o.Swimlane, v.Key == Unassigned ? NoRow : v.Key), o).Select(v =>
                new SwimRow(v.Key == Unassigned ? NoRow : v.Key, v.Label, [.. columns.Select(c => c with { Items = [.. c.Items.Where(v.Match)] })])),
        ];
        IReadOnlyList<BoardSection> built = [new(null, columns, rows)];
        return built;   // empty columns and rows stay: only the ones the user hid go (#wi278 2.1, n1082)
    }

    /// <summary>The items the options let through (contributor, due period and changed period), in the sort order.</summary>
    private static List<WorkItem> Visible(IReadOnlyList<WorkItem> items, BoardOptions o, DateOnly now, IReadOnlyList<Feature>? features = null)
    {
        IReadOnlySet<int>? changed = Changed(items, o);   // null: no changed period, nothing is left out for it
        IReadOnlySet<int>? touched = Touched(items, o);   // null: no commit chosen
        Func<WorkItem, bool> categories = CategoryFilter(o, features);
        return Sort(items.Where(i => (o.Who == "all" || i.Contributors.Contains(o.Who)) && InPeriod(i.Started, i.Due, o.Period, now) && (changed is null || changed.Contains(i.Id)) && (touched is null || touched.Contains(i.Id)) && categories(i)), o).ToList();
    }

    // ── The category filter: the side menu's "filter by category", one set of picks for every open project ──
    /// <summary>The categories the filter offers, in the menu's order.</summary>
    public static readonly IReadOnlyList<string> FilterCategories = ["status", "priority", "label", "feature"];

    /// <summary>The pick that stands for an item with no label, and the one for an item with no feature.</summary>
    public const string NoLabelPick = "Unlabeled", NoFeaturePick = "Unassigned";

    /// <summary>The values picked in a category (empty: the category filters nothing).</summary>
    public static IReadOnlyList<string> Picked(BoardOptions o, string category) =>
        o.Categories is { } c && c.TryGetValue(category, out IReadOnlyList<string>? picked) ? picked : [];

    /// <summary>
    /// Whether an item passes every category that has picks: for each, it has any picked value (status by name, merged names included; priority "high" or "low", low being
    /// not high; label, "Unlabeled" for none; feature by name, "Unassigned" for none). <paramref name="features"/> turns the item's feature paths into names.
    /// </summary>
    private static Func<WorkItem, bool> CategoryFilter(BoardOptions o, IReadOnlyList<Feature>? features)
    {
        List<Func<WorkItem, bool>> tests = [];
        foreach (string category in FilterCategories)
        {
            HashSet<string> picked = [.. Picked(o, category)];
            if (picked.Count == 0) continue;
            tests.Add(category switch
            {
                "status" => i => picked.Contains(i.Status) || (o.Merges ?? []).Any(m => picked.Contains(m.Name) && m.Statuses.Contains(i.Status)),
                "priority" => i => picked.Contains(i.Priority == "high" ? "high" : "low"),
                "label" => i => picked.Contains(string.IsNullOrEmpty(i.Label) ? NoLabelPick : i.Label),
                _ => i => i.Features.Count == 0 ? picked.Contains(NoFeaturePick) : i.Features.Any(f => picked.Contains(FeatureName(f.Path, features))),
            });
        }
        return tests.Count == 0 ? _ => true : i => tests.All(t => t(i));
    }

    private static string FeatureName(string path, IReadOnlyList<Feature>? features) => features?.FirstOrDefault(f => f.Path == path)?.Name ?? path;

    /// <summary>
    /// The values a category's pills offer, for the projects shown together: statuses in the board's merged column order (<paramref name="merges"/> folded in when several
    /// projects are shown), priority "high" and "low", the built-in labels, those typed by hand and "Unlabeled", feature names merged by name and "Unassigned".
    /// </summary>
    public static IReadOnlyList<string> CategoryValues(string category, IReadOnlyList<(IReadOnlyList<WorkItem> Items, IReadOnlyList<Feature> Features, IReadOnlyList<string> Statuses)> projects, IReadOnlyList<StatusMerge>? merges = null)
    {
        switch (category)
        {
            case "status":
                return [.. StatusColumns(projects.Select(p => p.Statuses), projects.Count > 1 ? merges : null).Select(v => v.Label)];
            case "priority":
                return ["high", "low"];
            case "label":
                return [.. WorkItemsApi.Labels, .. projects.SelectMany(p => p.Items).Select(i => i.Label).Where(l => !string.IsNullOrEmpty(l)).Select(l => l!).Except(WorkItemsApi.Labels).Distinct().Order(), NoLabelPick];
            default:
                return [.. projects.SelectMany(p => p.Features.Select(f => f.Name)).Distinct(), NoFeaturePick];
        }
    }

    /// <summary>What a pick shows as: priority values read "high" and "lower", the rest as they are.</summary>
    public static string PickLabel(string category, string value) => category == "priority" ? (value == "high" ? "high" : "lower") : value;

    /// <summary>
    /// A click on a value's pill, as the feed's kind pills take it: with every value on (no picks, or all of them) it keeps only that one; then a click adds or removes it.
    /// Taking out the last one, or putting the last one in, is every value on again, which is the empty list (no picks: the category filters nothing).
    /// </summary>
    public static IReadOnlyList<string> ClickPick(IReadOnlyList<string> values, IReadOnlyList<string> picked, string value)
    {
        List<string> on = [.. values.Where(picked.Contains)];
        List<string> next = on.Count == 0 || on.Count == values.Count ? [value] : on.Contains(value) ? [.. on.Where(v => v != value)] : [.. values.Where(v => v == value || on.Contains(v))];
        return next.Count == 0 || next.Count == values.Count ? [] : next;
    }

    /// <summary>The category filters that are set, as the Filters heading says them: "status: In Progress, Blocked".</summary>
    public static IReadOnlyList<string> CategoryLabels(BoardOptions o) =>
        [.. FilterCategories.Where(c => Picked(o, c).Count > 0).Select(c => $"{c}: {string.Join(", ", Picked(o, c).Select(v => PickLabel(c, v)))}")];

    // ── The commit filter: the side menu's selector for one commit, or the work not committed yet ──
    /// <summary>The commit selector's value for the work tree: the items whose files are changed or new.</summary>
    public const string UncommittedCommit = "uncommitted";

    /// <summary>
    /// The ids of the items the chosen commit (or the work tree) changed: the ones whose change folder holds a file it touched. Reads the current repository
    /// (call it inside the project's <c>Workspace.In</c>); null while no commit is chosen, which is "nothing is left out".
    /// </summary>
    public static IReadOnlySet<int>? Touched(IReadOnlyList<WorkItem> items, BoardOptions o)
    {
        if (string.IsNullOrEmpty(o.Commit) || o.Commit == "any") return null;
        return InChanges(items, o.Commit == UncommittedCommit ? GitCache.Uncommitted(OpenSpecStore.OpenSpecStoreApi.Version) : GitCache.ChangesOf(o.Commit));
    }

    /// <summary>The ids of the items whose files are changed or new in the work tree: the ones that carry the uncommitted marker (current repository, like <see cref="Touched"/>).</summary>
    public static IReadOnlySet<int> Uncommitted(IReadOnlyList<WorkItem> items) => InChanges(items, GitCache.Uncommitted(OpenSpecStore.OpenSpecStoreApi.Version));

    private static IReadOnlySet<int> InChanges(IReadOnlyList<WorkItem> items, IReadOnlySet<string> changes) =>
        changes.Count == 0 ? new HashSet<int>() : items.Where(i => changes.Contains(GitHistory.GitHistoryApi.ChangeName(i.Folder))).Select(i => i.Id).ToHashSet();

    /// <summary>What the item's metadata says about git (current repository): whether its files are changed or new in the work tree, and the newest commit that touched its folder (null when none did).</summary>
    public static (bool Uncommitted, GitHistory.PublicDTOs.CommitInfo? Commit) LastCommit(WorkItem item) =>
        (GitCache.Uncommitted(OpenSpecStore.OpenSpecStoreApi.Version).Contains(GitHistory.GitHistoryApi.ChangeName(item.Folder)), GitCache.LastCommitOf(item.Folder));

    /// <summary>The chosen commit as the menu says it ("commit: abc1234", "commit: uncommitted"); null while any commit is shown.</summary>
    public static string? CommitLabel(BoardOptions o) => string.IsNullOrEmpty(o.Commit) || o.Commit == "any" ? null : "commit: " + o.Commit;

    /// <summary>The items the options' contributor, due period and changed period let through (the Analytics view charts these).</summary>
    public static IReadOnlyList<WorkItem> Filtered(IReadOnlyList<WorkItem> items, BoardOptions o, DateOnly? today = null, IReadOnlyList<Feature>? features = null) => Visible(items, o, today ?? Ui.Today(), features);

    /// <summary>
    /// The values of a field, as columns and rows both show them: the items without a value first (only when some visible item has none),
    /// then the field's values. A multi-valued field (feature, contributor) matches an item against each of its values.
    /// </summary>
    public static IReadOnlyList<FieldValue> Values(string field, IReadOnlyList<WorkItem> all, IReadOnlyList<WorkItem> visible, IReadOnlyList<Feature> features, DateOnly now,
        IReadOnlyList<FieldValue>? statusColumns = null)
    {
        List<FieldValue> values = [];
        void Loose(bool any, string label, Func<WorkItem, bool> none) { if (any) values.Add(new(Unassigned, label, none)); }
        switch (field)
        {
            case "none":   // the list with no groups: one column with no name, holding every shown item
                values.Add(new(Unassigned, "", _ => true));
                break;
            case "contributor":
                Loose(visible.Any(i => i.Contributors.Count == 0), "No contributors", i => i.Contributors.Count == 0);
                values.AddRange(all.SelectMany(i => i.Contributors).Distinct().Order(StringComparer.OrdinalIgnoreCase).Select(p => new FieldValue(p, p, i => i.Contributors.Contains(p))));
                break;
            case "feature":
                Loose(visible.Any(i => i.Features.Count == 0), "Unassigned", i => i.Features.Count == 0);
                values.AddRange(features.Select(f => new FieldValue(f.Path, f.Name, i => i.Features.Any(x => x.Path == f.Path))));
                break;
            case "label":
                Loose(visible.Any(i => string.IsNullOrEmpty(i.Label)), "Unlabeled", i => string.IsNullOrEmpty(i.Label));
                IEnumerable<string> typed = all.Select(i => i.Label).Where(l => !string.IsNullOrEmpty(l)).Select(l => l!).Except(WorkItemsApi.Labels).Distinct().Order();   // a label typed into a change by hand
                values.AddRange(WorkItemsApi.Labels.Concat(typed).Select(l => new FieldValue(l, l, i => i.Label == l)));
                break;
            case "priority":
                values.Add(new("high", Ui.PriorityLabel("high"), i => i.Priority == "high"));
                values.Add(new("low", Ui.PriorityLabel("low"), i => i.Priority != "high"));
                break;
            case "due":
                values.AddRange(DuePeriods.Select(p => new FieldValue(p.Key, p.Label, i => Period(i.Due, now) == p.Key)));
                break;
            case "started":
                values.AddRange(StartPeriods.Select(p => new FieldValue(p.Key, p.Label, i => StartPeriod(i.Started, now) == p.Key)));
                break;
            default:
                // the project's own columns when given (BoardPage: its list, or several projects' merged); else the built-in list and any other status an item has
                values.AddRange(statusColumns ?? WorkItemsApi.Statuses.Concat(all.Select(i => i.Status)).Distinct().Select(s => new FieldValue(s, s, i => i.Status == s)).ToList());
                break;
        }
        return values;
    }

    // ── Status columns of several projects, and merging look-alikes ──
    /// <summary>
    /// The status columns for the projects shown together, in board order: every status of every project once (a status another project adds goes after the one before it in its own
    /// list), then each merge collapsed into one column called after the merge, at the place of its first status. Only the statuses a merge names (exactly) are folded into it.
    /// </summary>
    public static IReadOnlyList<FieldValue> StatusColumns(IEnumerable<IReadOnlyList<string>> projects, IReadOnlyList<StatusMerge>? merges = null)
    {
        List<string> order = [];
        foreach (IReadOnlyList<string> list in projects)
            for (int i = 0; i < list.Count; i++)
                if (!order.Contains(list[i])) order.Insert(i == 0 ? 0 : order.IndexOf(list[i - 1]) + 1, list[i]);

        List<FieldValue> columns = [];
        HashSet<string> taken = [];
        foreach (string status in order)
        {
            if (taken.Contains(status)) continue;
            if ((merges ?? []).FirstOrDefault(m => m.Statuses.Contains(status)) is StatusMerge merge)
            {
                HashSet<string> members = [.. merge.Statuses.Where(order.Contains)];
                taken.UnionWith(members);
                if (columns.All(c => c.Key != merge.Name)) columns.Add(new FieldValue(merge.Name, merge.Name, i => members.Contains(i.Status)));
            }
            else
            {
                taken.Add(status);
                if (columns.All(c => c.Key != status)) columns.Add(new FieldValue(status, status, i => i.Status == status));
            }
        }
        return columns;
    }

    /// <summary>Whether two sets of merges say the same (they are compared by what they hold, not by instance).</summary>
    public static bool SameMerges(IReadOnlyList<StatusMerge>? a, IReadOnlyList<StatusMerge>? b) =>
        (a ?? []).Count == (b ?? []).Count && (a ?? []).Zip(b ?? []).All(t => t.First.Name == t.Second.Name && t.First.Statuses.SequenceEqual(t.Second.Statuses));

    /// <summary>The merge a status column stands for (by its name), or null for a plain status.</summary>
    public static StatusMerge? MergeOf(BoardOptions o, string columnKey) => o.Merges?.FirstOrDefault(m => m.Name == columnKey);

    /// <summary>The merges after the columns (keys) are folded into one called <paramref name="name"/>; a column that is itself a merge brings its statuses along.</summary>
    public static BoardOptions Merge(BoardOptions o, IReadOnlyCollection<string> columns, string name)
    {
        name = name.Trim();
        List<string> statuses = [.. columns.SelectMany(c => MergeOf(o, c)?.Statuses ?? [c]).Distinct()];
        List<StatusMerge> kept = [.. (o.Merges ?? []).Where(m => !columns.Contains(m.Name) && m.Name != name)];
        return o with { Merges = [.. kept, new StatusMerge(name, statuses)] };
    }

    /// <summary>The merge called <paramref name="name"/> taken apart: its statuses are columns of their own again.</summary>
    public static BoardOptions Unmerge(BoardOptions o, string name)
    {
        List<StatusMerge> left = [.. (o.Merges ?? []).Where(m => m.Name != name)];
        return o with { Merges = left.Count == 0 ? null : left };
    }

    /// <summary>Whether a status column can be deleted from where it is seen: a status grouping, the column is a plain status (not a merge), the project has it, and it is not Backlog, In Progress or Completed.</summary>
    public static bool CanDeleteStatus(BoardOptions o, IReadOnlyList<string> projectStatuses, string columnKey) =>
        o.GroupBy == "status" && MergeOf(o, columnKey) is null && projectStatuses.Contains(columnKey) && !WorkItemsApi.FixedStatuses.Contains(columnKey);

    /// <summary>Whether a status column can be renamed from where it is seen: the same statuses that can be deleted (the project's own custom ones).</summary>
    public static bool CanRenameStatus(BoardOptions o, IReadOnlyList<string> projectStatuses, string columnKey) => CanDeleteStatus(o, projectStatuses, columnKey);

    /// <summary>The options after a status was renamed: its column key in the hidden and saved order lists, and its place in the merges (a merge's own name is the user's and stays).</summary>
    public static BoardOptions RenameStatus(BoardOptions o, string from, string to)
    {
        string oldKey = "status:" + from, newKey = "status:" + to;
        IReadOnlyList<string>? Keys(IReadOnlyList<string>? keys) => keys?.Contains(oldKey) == true ? [.. keys.Select(k => k == oldKey ? newKey : k)] : keys;
        IReadOnlyList<StatusMerge>? merges = o.Merges?.Any(m => m.Statuses.Contains(from)) == true
            ? [.. o.Merges.Select(m => m.Statuses.Contains(from) ? m with { Statuses = [.. m.Statuses.Select(s => s == from ? to : s)] } : m)]
            : o.Merges;
        return o with { Hidden = Keys(o.Hidden), Order = Keys(o.Order), Collapsed = Keys(o.Collapsed), Merges = merges };
    }

    /// <summary>
    /// The statuses a card dropped into a column can get in its own project: the column's key when it is a plain status the project has, else the merge's statuses that project has
    /// (<paramref name="projectStatuses"/>). One is the answer, several are for the user to pick from, none means the project cannot take the card there.
    /// </summary>
    public static IReadOnlyList<string> StatusesFor(BoardOptions o, IReadOnlyList<string> projectStatuses, string columnKey) =>
        MergeOf(o, columnKey) is StatusMerge m ? [.. projectStatuses.Where(m.Statuses.Contains)] : projectStatuses.Contains(columnKey) ? [columnKey] : [];

    /// <summary>
    /// The sections with the status columns the project does not have marked <see cref="BoardColumn.Absent"/> (statuses are per project, the columns of several projects are the union of their lists),
    /// or left out when <paramref name="keep"/> is false (no shared header row to stay aligned with). Other groupings are returned as they are.
    /// </summary>
    public static IReadOnlyList<BoardSection> MarkAbsent(IReadOnlyList<BoardSection> sections, BoardOptions o, IReadOnlyList<string> projectStatuses, bool keep)
    {
        if (o.GroupBy != "status") return sections;
        IReadOnlyList<BoardColumn> Mark(IReadOnlyList<BoardColumn> columns) => [.. columns.Select(c => StatusesFor(o, projectStatuses, c.Key).Count == 0 ? c with { Absent = true } : c).Where(c => keep || !c.Absent)];
        return [.. sections.Select(s => s with { Columns = Mark(s.Columns), Rows = s.Rows?.Select(r => r with { Columns = Mark(r.Columns) }).ToList() })];
    }

    /// <summary>
    /// What a status column's menu suggests: the fixed status the column is or looks like ("completed" and "Completed"), and every column among <paramref name="columns"/> that is it or looks
    /// like it, to merge in one click. Null when no other column looks like it.
    /// </summary>
    public static (string Fixed, IReadOnlyList<string> Columns)? LookAlikes(IEnumerable<string> columns, string column)
    {
        List<string> keys = [.. columns];
        string? target = WorkItemsApi.FixedStatuses.Contains(column) ? column : WorkItemsApi.LookAlikeOf(column);
        if (target is null) return null;
        List<string> same = [.. keys.Where(k => k != target && WorkItemsApi.LookAlikeOf(k) == target)];
        if (same.Count == 0) return null;
        return (target, [target, .. same]);
    }

    /// <summary>A section's rows: one row across all its columns when the options ask for none.</summary>
    public static IReadOnlyList<SwimRow> Swimlanes(BoardSection section) => section.Rows ?? [new("", "", section.Columns)];

    /// <summary>One shown item's place: its section, row and column (as <see cref="BoardCell"/>) and its index in the cell.</summary>
    private sealed record Spot(int Section, int Row, int Column, int Index, int Id);

    /// <summary>
    /// The selection after an arrow key (#wi290), one rule for the board, the list and the calendar. <paramref name="dir"/> is -1 up, 1 down, -2 left, 2 right; <paramref name="shown"/> gives a cell's
    /// ids as the view shows them (none for a folded one). The board walks its cards: up / down inside the cell, left / right to the nearest cell of the same row that has cards, at the same height
    /// (the last card when it is shorter). The list and the calendar read their cells as one run (<paramref name="rowGroups"/>: the calendar with rows reads row by row) and take up / down only.
    /// Bare, one selected item moves to its neighbour and several collapse to the outermost one in the direction; with <paramref name="extend"/> it is <see cref="KeyExtend"/> with the selection's
    /// ends as anchor and active end. At the end of the run nothing moves. The selected ids that are not shown are dropped.
    /// </summary>
    public static IReadOnlyList<int> KeySelect(IReadOnlyList<BoardSection> sections, bool board, bool rowGroups, Func<BoardCell, IReadOnlyList<int>> shown, IReadOnlyCollection<int> selected, int dir, bool extend)
    {
        if (extend) return KeyExtend(sections, board, rowGroups, shown, selected, null, null, dir).Ids;
        List<Spot> spots = Spots(sections, shown);
        List<Spot> chosen = [.. spots.Where(x => selected.Contains(x.Id)).DistinctBy(x => x.Id)];
        if (chosen.Count == 0 || dir == 0) return [.. chosen.Select(x => x.Id)];
        if (!board && Math.Abs(dir) != 1) return [.. selected.Intersect(chosen.Select(x => x.Id))];
        List<Spot> run = Run(spots, board, rowGroups);
        Spot outer;
        if (board)
        {
            IOrderedEnumerable<Spot> toward = dir switch
            {
                -1 => chosen.OrderBy(x => x.Index),
                1 => chosen.OrderByDescending(x => x.Index),
                -2 => chosen.OrderBy(x => x.Column),
                _ => chosen.OrderByDescending(x => x.Column),
            };
            outer = toward.ThenBy(x => x.Section).ThenBy(x => x.Row).ThenBy(x => x.Column).ThenBy(x => x.Index).First();
        }
        else
        {
            List<int> at = [.. chosen.Select(x => run.FindIndex(y => y.Id == x.Id))];
            outer = run[dir < 0 ? at.Min() : at.Max()];
        }
        if (chosen.Count > 1) return [outer.Id];
        return [Neighbour(spots, run, board, outer, dir).Id];
    }

    /// <summary>
    /// Shift+arrow (#wi290), as file managers do it: <paramref name="anchor"/> is where the selection began and <paramref name="lead"/> its active end. The arrow moves the active end to its
    /// neighbour (the same walk as <see cref="KeySelect"/>), and the items from the anchor to the new end are selected: on the board the rectangle of the anchor's row between their columns and
    /// heights, in the list and the calendar the stretch of the run between them. Going back toward the anchor shrinks the selection again. Items selected apart from that stretch (a Shift+click)
    /// stay. Without an anchor or an end among the selected, the selection's end against the direction is the anchor and the one in it the active end. Answers the ids in the view's order, the anchor and the new end.
    /// </summary>
    public static (IReadOnlyList<int> Ids, int? Anchor, int? Lead) KeyExtend(IReadOnlyList<BoardSection> sections, bool board, bool rowGroups, Func<BoardCell, IReadOnlyList<int>> shown,
        IReadOnlyCollection<int> selected, int? anchor, int? lead, int dir)
    {
        List<Spot> spots = Spots(sections, shown);
        List<Spot> run = Run(spots, board, rowGroups);
        List<Spot> chosen = [.. run.Where(x => selected.Contains(x.Id))];
        if (chosen.Count == 0) return ([], null, null);
        Spot? a = chosen.FirstOrDefault(x => x.Id == anchor), l = chosen.FirstOrDefault(x => x.Id == lead);
        if (a is null || l is null)
        {
            bool back = dir < 0;
            (a, l) = back ? (chosen[^1], chosen[0]) : (chosen[0], chosen[^1]);
        }
        if (dir == 0 || (!board && Math.Abs(dir) != 1)) return ([.. chosen.Select(x => x.Id)], a.Id, l.Id);
        Spot next = Neighbour(spots, run, board, l, dir);
        IEnumerable<Spot> Between(Spot from, Spot to)
        {
            if (!board) { int i = run.IndexOf(from), j = run.IndexOf(to); return run.Skip(Math.Min(i, j)).Take(Math.Abs(i - j) + 1); }
            if (from.Section != to.Section || from.Row != to.Row) return [from, to];
            return spots.Where(x => x.Section == from.Section && x.Row == from.Row
                && x.Column >= Math.Min(from.Column, to.Column) && x.Column <= Math.Max(from.Column, to.Column)
                && x.Index >= Math.Min(from.Index, to.Index) && x.Index <= Math.Max(from.Index, to.Index));
        }
        HashSet<int> was = [.. Between(a, l).Select(x => x.Id)], now = [.. Between(a, next).Select(x => x.Id)];
        return ([.. run.Where(x => now.Contains(x.Id) || (selected.Contains(x.Id) && !was.Contains(x.Id))).Select(x => x.Id)], a.Id, next.Id);
    }

    private static List<Spot> Spots(IReadOnlyList<BoardSection> sections, Func<BoardCell, IReadOnlyList<int>> shown)
    {
        List<Spot> spots = [];
        for (int s = 0; s < sections.Count; s++)
            foreach (BoardCell c in Cells(sections[s]))
            {
                IReadOnlyList<int> ids = shown(c);
                for (int i = 0; i < ids.Count; i++) spots.Add(new(s, c.Row, c.Column, i, ids[i]));
            }
        return spots;
    }

    /// <summary>The shown items in the view's reading order: the board column by column, the list by its groups, the calendar with rows row by row.</summary>
    private static List<Spot> Run(List<Spot> spots, bool board, bool rowGroups) =>
        [.. spots.OrderBy(x => x.Section).ThenBy(x => board ? x.Row : rowGroups ? x.Row : x.Column).ThenBy(x => board ? x.Column : rowGroups ? x.Column : x.Row).ThenBy(x => x.Index).DistinctBy(x => x.Id)];

    /// <summary>The item an arrow goes to from <paramref name="from"/>, itself at the end of the run (see <see cref="KeySelect"/>).</summary>
    private static Spot Neighbour(List<Spot> spots, List<Spot> run, bool board, Spot from, int dir)
    {
        if (!board) return run[Math.Clamp(run.IndexOf(from) + dir, 0, run.Count - 1)];
        if (Math.Abs(dir) == 1) return spots.FirstOrDefault(x => x.Section == from.Section && x.Row == from.Row && x.Column == from.Column && x.Index == from.Index + dir) ?? from;
        int step = Math.Sign(dir);
        List<Spot> beyond = [.. spots.Where(x => x.Section == from.Section && x.Row == from.Row && (x.Column - from.Column) * step > 0)];
        if (beyond.Count == 0) return from;
        int to = step > 0 ? beyond.Min(x => x.Column) : beyond.Max(x => x.Column);
        List<Spot> cell = [.. beyond.Where(x => x.Column == to).OrderBy(x => x.Index)];
        return cell[Math.Min(from.Index, cell.Count - 1)];
    }

    /// <summary>
    /// The list view's rows, in board order: column by column, and with rows set the row values inside each column (in the board's row
    /// order, leaving out the ones with no items there), each cell's items in their sorted order. A group is a column
    /// (<see cref="GridRow.Group"/>) and carries the whole column; an empty column keeps one row with no item, so it still shows.
    /// </summary>
    public static IReadOnlyList<GridRow> Rows(IReadOnlyList<BoardSection> sections, IReadOnlyDictionary<string, string> featureNames,
        string root = "", string project = "", int firstGroup = 0, IReadOnlyDictionary<int, int>? openBugs = null)
    {
        List<GridRow> rows = [];
        int group = firstGroup, position = 0;
        string FeatureOf(WorkItem it) => it.Features.FirstOrDefault() is { } f ? featureNames.GetValueOrDefault(f.Path, f.Path) : "";
        foreach (BoardSection s in sections)
        for (int ci = 0; ci < s.Columns.Count; ci++)
        {
            BoardColumn c = s.Columns[ci];
            if (c.Absent) continue;   // a status this project does not have: no group
            int first = rows.Count;
            int lane = 0;
            foreach (SwimRow swim in Swimlanes(s))
            {
                foreach (WorkItem it in swim.Columns[ci].Items)
                    rows.Add(new(group, c, s.Category, it, position++, FeatureOf(it), root, project, swim.Key, swim.Label, lane, openBugs?.GetValueOrDefault(it.Id) ?? 0));
                lane++;
            }
            if (rows.Count == first) rows.Add(new(group, c, s.Category, null, position++, "", root, project));
            group++;
        }
        return rows;
    }

    /// <summary>The list column that repeats a field (every row of a group has the same value there), or null for none.</summary>
    public static string? FieldColumn(string field) => field switch
    {
        "status" => "Status",
        "label" => "Label",
        "feature" => "Feature",
        "priority" => "Priority",
        "contributor" => "Contributors",
        "due" => "Due",
        "started" => "Started",
        _ => null,
    };

    /// <summary>
    /// The fields a view arranges by, so it need not show them again on every item: board and calendar, the columns and rows; list, its groups and subgroups;
    /// all three, the colour field. Field names as in <see cref="Fields"/>; "none" and empty settings arrange by nothing. With <paramref name="filters"/> (the examined item's
    /// details, #wi215), a filter that leaves one value also names its field: a person picked in who (contributor), a category filtered to one value.
    /// </summary>
    public static IReadOnlySet<string> ArrangedFields(BoardOptions o, string view, bool filters = false)
    {
        BoardOptions arranged = view == "list" ? o.ForList() : o;
        IEnumerable<string?> fields = [arranged.GroupBy, arranged.Swimlane, o.ColorBy];
        if (filters)
            fields = fields.Append(o.Who != "all" ? "contributor" : null).Concat((o.Categories ?? new Dictionary<string, IReadOnlyList<string>>()).Where(c => c.Value.Count == 1).Select(c => c.Key));
        return new HashSet<string>(fields.Where(f => !string.IsNullOrEmpty(f) && f != NoSwimlane)!);
    }

    /// <summary>The properties an expanded card can show beyond its title: key (the field's name where the view can arrange by it) and the menu's label.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> CardFields =
        [("feature", "feature"), ("contributor", "contributors"), ("updated", "updated"), ("subtasks", "subtasks"), ("label", "label"), ("dates", "dates")];

    /// <summary>The property is picked for the cards (all are until the user picks); a card still leaves out the ones the view arranges by.</summary>
    public static bool PicksOnCard(BoardOptions o, string field) => o.CardFields?.Contains(field) ?? true;

    /// <summary>The list column that repeats the columns' grouping, or null.</summary>
    public static string? GroupedColumn(BoardOptions o) => FieldColumn(o.GroupBy);

    // ── Colour: a CSS variable for each item, from any field ──
    /// <summary>The twelve categorical colour tokens (CSS variables in app.css) features and contributors take in turn; --stone is the neutral "none".</summary>
    public static IReadOnlyList<string> Palette => Ui.Palette;

    /// <summary>
    /// The colour token (a CSS variable name from the palette) an item shows for a field: status → its band colour, label → the label pill's,
    /// priority → high peach / lower neutral, due and started → by period, feature and contributor → the palette entry at the first value's place in <paramref name="map"/> (see <see cref="ColourMap"/>; a value
    /// missing from it gets a stable pick by name), none (or anything else) → neutral.
    /// </summary>
    public static string ColourOf(WorkItem item, string field, DateOnly? today = null, IReadOnlyDictionary<string, string>? map = null)
    {
        DateOnly now = today ?? Ui.Today();
        return field switch
        {
            "status" => Ui.Colour("status", item.Status, map),
            "label" => Ui.Colour("label", item.Label ?? "", map),
            "priority" => Ui.Colour("priority", item.Priority, map),
            "due" => Ui.DueColor(Period(item.Due, now)),
            "started" => Ui.StartedColor(StartPeriod(item.Started, now)),
            "feature" => item.Features.Count > 0 ? Pick("feature", item.Features[0].Path, map) : "--stone",
            "contributor" => item.Contributors.Count > 0 ? Pick("contributor", item.Contributors[0], map) : "--stone",
            _ => "--stone",
        };
    }

    /// <summary>A feature's or contributor's colour: the map's entry (which holds the project's override), the override, else a stable pick by name.</summary>
    private static string Pick(string field, string key, IReadOnlyDictionary<string, string>? map) =>
        map is not null && map.TryGetValue(key, out string? token) ? token : BoardConfigCache.ColourOverride(field, key) ?? Ui.Pick(key);

    /// <summary>
    /// The colour of each value of a colour field the project gave a colour of its own (#wi285), for every field; for a feature or contributor also the palette entry at the value's
    /// place in the field's value list (the board's feature list, the people list), cycling after twelve, an override first. Built from every item, so a filter never repaints a value.
    /// It is read inside the project's scope, and a change of an override changes it, so the cards that hold it draw again.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ColourMap(string field, IReadOnlyList<WorkItem> all, IReadOnlyList<Feature> features)
    {
        IReadOnlyDictionary<string, string> own = BoardConfigCache.ColoursOf(field);
        // a status, label or priority: every value the items have, with the colour of the project in scope (its override or the built-in one), so a card of this project
        // never falls back to the colours of another project the window has in scope (a multi-project board)
        if (field is "status" or "label" or "priority")
            return all.Select(i => field switch { "status" => i.Status, "label" => i.Label ?? "", _ => i.Priority }).Concat(own.Keys).Distinct().ToDictionary(v => v, v => Ui.Colour(field, v));
        if (field is not ("feature" or "contributor")) return new Dictionary<string, string>();
        string[] keys = [.. Values(field, all, all, features, Ui.Today()).Where(v => v.Key != Unassigned).Select(v => v.Key)];
        return keys.Select((k, n) => (k, n)).ToDictionary(x => x.k, x => own.TryGetValue(x.k, out string? token) ? token : Palette[x.n % Palette.Count]);
    }

    /// <summary>The fields whose values the project can give a colour of its own (#wi285); the period fields have their fixed colours.</summary>
    public static bool Recolourable(string field) => field is "status" or "label" or "priority" or "feature" or "contributor";

    /// <summary>What the colours mean: each value of the colour field that some shown item has, with its colour and its key (the side menu's legend).</summary>
    public static IReadOnlyList<(string Label, string Colour, string Key)> Legend(IReadOnlyList<WorkItem> items, IReadOnlyList<Feature> features, BoardOptions o, DateOnly? today = null)
    {
        if (!Fields.Contains(o.ColorBy)) return [];
        DateOnly now = today ?? Ui.Today();
        List<WorkItem> visible = Visible(items, o, now, features);
        // an item's colour comes from its first feature or contributor, so only those count for the legend
        string? Primary(WorkItem i) => o.ColorBy switch { "feature" => i.Features.FirstOrDefault()?.Path, "contributor" => i.Contributors.FirstOrDefault(), _ => null };
        bool Has(FieldValue v, WorkItem i) => o.ColorBy is "feature" or "contributor" ? (Primary(i) ?? Unassigned) == v.Key : v.Match(i);
        IReadOnlyDictionary<string, string> map = ColourMap(o.ColorBy, items, features);
        List<(string Label, string Colour, string Key)> legend = [];
        foreach (FieldValue v in Values(o.ColorBy, items, visible, features, now))
            if (visible.FirstOrDefault(i => Has(v, i)) is { } first) legend.Add((v.Label, ColourOf(first, o.ColorBy, now, map), v.Key));
        return legend;
    }

    // ── The changed period: the side menu's filter to what changed between two days ──
    /// <summary>
    /// The ids of the items that changed from <paramref name="from"/> to <paramref name="to"/>, both days included, by local day: some of the
    /// times <paramref name="logged"/> gives for it (its events and notes), its creation, or its files' last write falls in it.
    /// </summary>
    public static IReadOnlySet<int> ChangedIn(IReadOnlyList<WorkItem> items, Func<WorkItem, IEnumerable<DateTime>> logged, DateOnly from, DateOnly to,
        TimeOnly? fromTime = null, TimeOnly? toTime = null, Func<WorkItem, bool>? hasCreated = null)
    {
        return WorkItemsApi.ChangedIn(items, logged, from, to, fromTime, toTime, hasCreated);   // the rule is WorkItems': the same one an agent's filter gets
    }

    /// <summary>The changed period as the legend names it: "changed 10 Nov 20:00 – 11 Nov 06:00", the times only when set.</summary>
    public static string ChangedLabel(BoardOptions o) =>
        "changed " + Ui.Period(o.ChangedFrom, o.ChangedTo, o.ChangedFromTime, o.ChangedToTime);

    /// <summary>
    /// What <see cref="ChangedIn"/> gives for the board's changed period, reading each item's events.log and notes of the current repository
    /// (call it inside the project's <c>Workspace.In</c>); null while no period is set, which is "nothing is left out".
    /// </summary>
    public static IReadOnlySet<int>? Changed(IReadOnlyList<WorkItem> items, BoardOptions o)
    {
        if (o.ChangedFrom is not DateOnly from || o.ChangedTo is not DateOnly to) return null;
        return Notes.NotesApi.ChangedIn(items, from, to, o.ChangedFromTime, o.ChangedToTime);   // events and notes together: Notes' rule
    }

    /// <summary>How many items the board shows with the changed period, and how many the other filters leave without it: the legend's "3 of 36 shown". Null while no period is set.</summary>
    public static (int InPeriod, int Others)? ShownCount(IReadOnlyList<WorkItem> items, BoardOptions o, DateOnly? today = null, IReadOnlyList<Feature>? features = null)
    {
        if (!o.ChangedOn) return null;
        DateOnly now = today ?? Ui.Today();
        return (Visible(items, o, now, features).Count, Visible(items, o with { ChangedFrom = null, ChangedTo = null }, now, features).Count);
    }

    // ── Time periods (due and start dates) ──
    public static readonly IReadOnlyList<(string Key, string Label)> DuePeriods =
        [("overdue", "Overdue"), ("today", "Today"), ("week", "This week"), ("next", "Next week"), ("later", "Later"), ("none", "No due date")];
    public static readonly IReadOnlyList<(string Key, string Label)> StartPeriods =
        [("earlier", "Earlier"), ("week", "This week"), ("next", "Next week"), ("later", "Later"), ("none", "Not started")];

    /// <summary>Which due period a day falls in, seen from today: overdue | today | week (to Sunday) | next (next week) | later | none.</summary>
    public static string Period(DateOnly? day, DateOnly today)
    {
        if (day is not DateOnly d) return "none";
        DateOnly sunday = RoadmapModel.Monday(today).AddDays(6);
        return d < today ? "overdue" : d == today ? "today" : d <= sunday ? "week" : d <= sunday.AddDays(7) ? "next" : "later";
    }

    /// <summary>Which period work started in: earlier (before this week) | week | next | later | none.</summary>
    public static string StartPeriod(DateOnly? day, DateOnly today)
    {
        if (day is not DateOnly d) return "none";
        DateOnly monday = RoadmapModel.Monday(today);
        return d < monday ? "earlier" : d < monday.AddDays(7) ? "week" : d < monday.AddDays(14) ? "next" : "later";
    }

    /// <summary>
    /// The side menu's period filter: all | overdue | today | week | month | none. An item shows when its timeframe (started..due, a missing side is open)
    /// intersects the period; overdue keeps its meaning (a due date before today) and none is "no due date".
    /// </summary>
    public static bool InPeriod(DateOnly? started, DateOnly? due, string period, DateOnly today)
    {
        DateOnly from = started ?? DateOnly.MinValue, to = due ?? DateOnly.MaxValue;
        bool Meets(DateOnly first, DateOnly last) => from <= last && to >= first;
        return period switch
        {
            "overdue" => due < today,
            "today" => Meets(today, today),
            "week" => Meets(today, RoadmapModel.Monday(today).AddDays(6)),
            "month" => Meets(today, new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1)),
            "none" => due is null,
            _ => true,
        };
    }

    /// <summary>Key of a list column (Title, Status, …) in the hidden list, next to the board columns' keys.</summary>
    public static string ListColumnKey(string title) => "col:" + title;

    /// <summary>Column key for work items without a feature (grouping by feature) or without contributors (by contributor).</summary>
    public const string Unassigned = "";

    public static string FeatureKey(string path) => "feature:" + path;

    /// <summary>Key of a column under the current grouping, for the saved order / hidden lists.</summary>
    public static string ColumnKey(BoardOptions o, string column) => o.GroupBy switch
    {
        "feature" => FeatureKey(column),
        "label" => "label:" + column,
        "contributor" => "who:" + column,
        "priority" => "priority:" + column,
        "due" => "due:" + column,
        "started" => "started:" + column,
        "none" => "none:" + column,
        _ => "status:" + column,
    };

    /// <summary>Key of a row (<see cref="SwimRow.Key"/>) under a row field, for the saved order / hidden lists: each field keeps its own.</summary>
    public static string RowKey(string field, string row) => $"row:{field}:{row}";

    /// <summary>The rows the user hid under the current row field, in their usual order, with how many items (or subtasks, per the unit) each would hold.</summary>
    public static IReadOnlyList<(string Key, string Label, int Count)> HiddenRows(
        IReadOnlyList<WorkItem> items, IReadOnlyList<Feature> features, IReadOnlyDictionary<string, IReadOnlyList<string>> lanes, BoardOptions o, DateOnly? today = null)
    {
        if (o.Swimlane == NoSwimlane) return [];
        BoardOptions all = o with { Hidden = o.Hidden?.Where(k => !k.StartsWith($"row:{o.Swimlane}:")).ToList() };   // every row, but still without the hidden columns
        return [.. Build(items, features, lanes, all, today).SelectMany(Swimlanes)
            .Select(r => (Key: RowKey(o.Swimlane, r.Key), r.Label, Count: Count(r.Items, o.Unit)))
            .Where(r => IsHidden(o, r.Key))];
    }

    /// <summary>Readable name of a saved key (for the side menu's list of hidden columns).</summary>
    public static string KeyLabel(string key, IReadOnlyList<Feature> features) => key.Split(':', 2) switch
    {
        ["feature", string path] => features.FirstOrDefault(f => f.Path == path)?.Name ?? path,
        ["due", string p] => DuePeriods.FirstOrDefault(x => x.Key == p).Label ?? p,
        ["started", string p] => StartPeriods.FirstOrDefault(x => x.Key == p).Label ?? p,
        ["priority", string p] => Ui.PriorityLabel(p),
        [_, string name] => name,
        _ => key,
    };

    /// <summary>How many items (or subtasks, per the unit) each hidden column would hold, under the current filters.</summary>
    public static Dictionary<string, int> HiddenCounts(
        IReadOnlyList<WorkItem> items, IReadOnlyList<Feature> features, IReadOnlyDictionary<string, IReadOnlyList<string>> lanes, BoardOptions o, DateOnly? today = null)
    {
        Dictionary<string, int> counts = [];
        foreach (BoardColumn col in Build(items, features, lanes, o with { Hidden = null }, today).SelectMany(s => s.Columns))
            if (IsHidden(o, ColumnKey(o, col.Key))) counts[ColumnKey(o, col.Key)] = Count(col.Items, o.Unit);
        return counts;
    }

    /// <summary>How an agent ended each work item without doing it (a resolution: "Cancelled", "Duplicate of #wiN", "Superseded by #wiN"): the title of its newest resolution decision note, by item number.</summary>
    public static IReadOnlyDictionary<int, string> Resolutions(IEnumerable<Note> notes) =>
        notes.Where(n => n.IsDecision && (n.Title == "Cancelled" || n.Title.StartsWith("Duplicate of #wi", StringComparison.Ordinal) || n.Title.StartsWith("Superseded by #wi", StringComparison.Ordinal)))
            .GroupBy(n => n.WorkItemId).ToDictionary(g => g.Key, g => g.OrderByDescending(n => n.Created).ThenByDescending(n => n.Id).First().Title);

    public static bool IsHidden(BoardOptions o, string key) => o.Hidden?.Contains(key) ?? false;

    public static BoardOptions ToggleHidden(BoardOptions o, string key) =>
        o with { Hidden = IsHidden(o, key) ? o.Hidden!.Where(k => k != key).ToList() : [.. o.Hidden ?? [], key] };

    /// <summary>A board column collapsed to a narrow strip: its name and count, no cards, still a drop target (#wi278 2.4).</summary>
    public static bool IsCollapsed(BoardOptions o, string key) => o.Collapsed?.Contains(key) ?? false;

    /// <summary>Collapses or expands a column; the last one expanded leaves nothing saved.</summary>
    public static BoardOptions ToggleCollapsed(BoardOptions o, string key) =>
        o with { Collapsed = IsCollapsed(o, key) ? (o.Collapsed!.Where(k => k != key).ToList() is { Count: > 0 } rest ? rest : null) : [.. o.Collapsed ?? [], key] };

    /// <summary>
    /// The user's order first, then the rest in their usual order; hidden ones dropped unless asked for. With <paramref name="inPlace"/> the rest does not go last: each one
    /// follows the one before it in the usual order (a status the saved order does not hold yet goes where the projects' lists put it).
    /// </summary>
    public static IEnumerable<T> Arrange<T>(IEnumerable<T> items, Func<T, string> key, BoardOptions o, bool includeHidden = false, bool inPlace = false)
    {
        List<string> order = o.Order?.ToList() ?? [];
        List<T> usual = [.. items.Where(x => includeHidden || !IsHidden(o, key(x)))];
        if (!inPlace)
            return usual.Select((x, i) => (x, i))
                .OrderBy(t => order.IndexOf(key(t.x)) is int p and >= 0 ? p : order.Count + t.i)
                .Select(t => t.x);
        List<T> placed = [.. usual.Where(x => order.Contains(key(x))).OrderBy(x => order.IndexOf(key(x)))];
        for (int i = 0; i < usual.Count; i++)
            if (!order.Contains(key(usual[i]))) placed.Insert(i == 0 ? 0 : placed.IndexOf(usual[i - 1]) + 1, usual[i]);
        return placed;
    }

    /// <summary>
    /// Drag-and-drop: <paramref name="moving"/> keys land together, in their given order, in front of <paramref name="before"/>
    /// among <paramref name="siblings"/> (given in their shown order), or at the end when it is null.
    /// Returns <paramref name="o"/> itself when nothing would change.
    /// </summary>
    public static BoardOptions Insert(BoardOptions o, IReadOnlyList<string> siblings, IReadOnlyList<string> moving, string? before)
    {
        List<string> list = siblings.Except(moving).ToList();
        int at = before is null ? list.Count : list.IndexOf(before);
        if (at < 0) return o;   // dropped in front of itself, or of a column it doesn't share a row with
        list.InsertRange(at, moving);
        return list.SequenceEqual(siblings) ? o : o with { Order = [.. (o.Order ?? []).Except(list), .. list] };
    }

    /// <summary>
    /// "My order" taken from what is shown: every cell's cards (ids in their shown order) are written to the saved order, after anything else it holds, so switching to "my order"
    /// changes nothing on screen. ponytail: a card in several cells keeps the place of its first one (the order is per card).
    /// </summary>
    public static BoardOptions SeedOrder(BoardOptions o, IEnumerable<IReadOnlyList<int>> cells)
    {
        List<string> seed = [.. cells.SelectMany(c => c).Select(ItemKey).Distinct()];
        return o with { Order = [.. (o.Order ?? []).Except(seed), .. seed] };
    }

    /// <summary>Key of a card in the saved order (same list as column keys; the prefixes never collide).</summary>
    public static string ItemKey(int id) => "item:" + id;

    /// <summary>Cards dropped into <paramref name="column"/> (ids in their shown order) at the gap; any change switches the sort to "my order".</summary>
    public static BoardOptions PlaceCards(BoardOptions o, IReadOnlyList<int> column, IReadOnlyList<int> moving, int? before) =>
        Insert(o, [.. column.Select(ItemKey)], [.. moving.Select(ItemKey)], before is int b ? ItemKey(b) : null) is var placed && !ReferenceEquals(placed, o)
            ? placed with { SortBy = "manual", SortDir = 1 }
            : o;

    /// <summary>
    /// Arrow key: the selected cards (<paramref name="moving"/>, a subset of <paramref name="column"/>) move one step up (-1) or down (+1).
    /// A scattered selection first gathers into a block, at its top card going up or its bottom card going down.
    /// </summary>
    public static BoardOptions Step(BoardOptions o, IReadOnlyList<int> column, IReadOnlyList<int> moving, int dir)
    {
        List<int> block = column.Where(moving.Contains).ToList();
        if (block.Count == 0) return o;
        string? before = StepBefore([.. column.Select(ItemKey)], [.. block.Select(ItemKey)], dir);
        return PlaceCards(o, column, block, before is null ? null : int.Parse(before["item:".Length..]));
    }

    /// <summary>
    /// Arrow key on selected row headers (<paramref name="moving"/>, a subset of <paramref name="siblings"/>, the rows in their shown order):
    /// the same step as <see cref="Step"/>, on keys. Returns <paramref name="o"/> itself when nothing would change.
    /// </summary>
    public static BoardOptions StepKeys(BoardOptions o, IReadOnlyList<string> siblings, IReadOnlyList<string> moving, int dir)
    {
        List<string> block = siblings.Where(moving.Contains).ToList();
        return block.Count == 0 ? o : Insert(o, siblings, block, StepBefore(siblings, block, dir));
    }

    /// <summary>A section's cells, row by row (the board's order); without rows, one cell per column.</summary>
    public static IReadOnlyList<BoardCell> Cells(BoardSection section) =>
        [.. Swimlanes(section).SelectMany((r, ri) => r.Columns.Select((c, ci) => new BoardCell(ci, ri, section.Rows is null ? null : r.Key, c)))];

    /// <summary>The first cell holding every one of <paramref name="ids"/> (a selection spread over several cells has none: the arrow keys ask for one), or null.</summary>
    public static BoardCell? CellOf(IEnumerable<BoardCell> cells, IReadOnlyList<int> ids) =>
        ids.Count == 0 ? null : cells.FirstOrDefault(c => ids.All(id => c.Items.Items.Any(i => i.Id == id)));

    /// <summary>The cell in the neighbouring column (<paramref name="dir"/> -1 left, +1 right) in the same row, or null at the end.</summary>
    public static BoardCell? CellBeside(IEnumerable<BoardCell> cells, BoardCell from, int dir) =>
        cells.FirstOrDefault(c => c.Row == from.Row && c.Column == from.Column + dir);

    /// <summary>
    /// Arrow key up (-1) or down (+1) on selected cards or rows (<paramref name="moving"/>, ids in <paramref name="from"/>): when they sit together at the cell's edge
    /// in the key's direction (the top going up, the bottom going down) they leave it, landing at the end of the cell above (up) or the start of the one below
    /// (down), as a drop there would put them. On the board (<paramref name="list"/> false) that is the neighbouring row's cell, empty or not, and nothing
    /// beyond the first or last row. In the list it is the neighbouring subgroup that has rows, and past the group's last (first) subgroup the neighbouring
    /// group's first (last) one; a group with no rows has no subgroup to enter, so the rows keep theirs, in that group's cell for it. Null when they only step
    /// (inside the cell, or scattered: the step gathers them first) or when there is nothing beyond.
    /// The list's groups are the columns and its subgroups the rows. The calendar with rows reads the other way (<paramref name="rowGroups"/>): its groups are the rows and
    /// its subgroups the columns, so the same walk runs along the columns inside a row and on into the next row (#wi256 1.2).
    /// </summary>
    public static ArrowMove? EdgeMove(IReadOnlyList<BoardCell> cells, BoardCell from, IReadOnlyList<int> moving, int dir, bool list, Func<BoardCell, IReadOnlyList<int>>? shown = null, bool rowGroups = false)
    {
        shown ??= c => [.. c.Items.Items.Select(i => i.Id)];   // the ids of a cell as the user sees them (the list's header sort reorders them); the board's order when not given
        List<int> ids = [.. shown(from)];
        List<int> at = [.. ids.Select((id, n) => (id, n)).Where(x => moving.Contains(x.id)).Select(x => x.n)];
        if (at.Count == 0 || at[^1] - at[0] + 1 != at.Count) return null;
        if (dir < 0 ? at[0] != 0 : at[^1] != ids.Count - 1) return null;
        int step = Math.Sign(dir);
        BoardCell? Shown(IEnumerable<BoardCell> among) => dir < 0 ? among.LastOrDefault(c => c.Items.Items.Count > 0) : among.FirstOrDefault(c => c.Items.Items.Count > 0);   // the nearest one with rows going in
        BoardCell? target;
        if (!list) target = cells.FirstOrDefault(c => c.Column == from.Column && c.Row == from.Row + step);
        else
        {
            // a cell's group and its place in the group: the column and the row in the list, the row and the column in the calendar with rows
            Func<BoardCell, int> group = rowGroups ? c => c.Row : c => c.Column, within = rowGroups ? c => c.Column : c => c.Row;
            target = Shown(cells.Where(c => group(c) == group(from) && (dir < 0 ? within(c) < within(from) : within(c) > within(from))).OrderBy(within));
            if (target is null && cells.Any(c => group(c) == group(from) + step))
                target = Shown(cells.Where(c => group(c) == group(from) + step).OrderBy(within))
                    ?? cells.First(c => group(c) == group(from) + step && within(c) == within(from));
        }
        return target is null ? null : new(target, dir < 0 ? null : shown(target).Cast<int?>().FirstOrDefault());
    }

    /// <summary>The key a block (in <paramref name="all"/>'s order) lands in front of after one step up (-1) or down (+1), null for the end.</summary>
    private static string? StepBefore(IReadOnlyList<string> all, IReadOnlyList<string> block, int dir)
    {
        int top = all.ToList().IndexOf(block[0]), bottom = all.ToList().IndexOf(block[^1]);
        bool together = bottom - top + 1 == block.Count;
        List<string> others = all.Except(block).ToList();
        int at = !together ? (dir < 0 ? top : bottom - block.Count + 1)   // gather: the block starts where its top (or ends where its bottom) item is
               : Math.Clamp(top + dir, 0, others.Count);
        return at < others.Count ? others[at] : null;
    }

    /// <summary>The row field meaning "no rows".</summary>
    public const string NoSwimlane = "none";

    /// <summary>The list column that repeats the rows (every row of a group has the same value there), or null.</summary>
    public static string? SwimColumn(BoardOptions o) => FieldColumn(o.Swimlane);

    public static int Count(IEnumerable<WorkItem> items, string unit) => unit == "subtasks" ? items.Sum(i => i.Subtasks.Count) : items.Count();

    public static IEnumerable<WorkItem> Sort(IEnumerable<WorkItem> items, BoardOptions o)
    {
        Comparison<WorkItem> byPriority = (a, b) => (a.Priority == b.Priority ? 0 : a.Priority == "high" ? -1 : 1) is int p && p != 0 ? p : b.Modified.CompareTo(a.Modified);
        List<string> placed = o.Order?.ToList() ?? [];   // ponytail: IndexOf per compare, a dictionary if boards reach thousands of cards
        int Rank(WorkItem w) => placed.IndexOf(ItemKey(w.Id)) is int r and >= 0 ? r : int.MaxValue;
        Comparison<WorkItem> cmp = o.SortBy switch
        {
            "feature" => (a, b) => string.CompareOrdinal(a.Features.FirstOrDefault()?.Path ?? "~", b.Features.FirstOrDefault()?.Path ?? "~"),
            "label" => (a, b) => string.Compare(a.Label ?? "~", b.Label ?? "~", StringComparison.OrdinalIgnoreCase),
            "who" => (a, b) => string.Compare(a.Contributors.FirstOrDefault() ?? "~", b.Contributors.FirstOrDefault() ?? "~", StringComparison.OrdinalIgnoreCase),
            "modified" => (a, b) => b.Modified.CompareTo(a.Modified),
            "created" => (a, b) => b.Created.CompareTo(a.Created),
            "status" => (a, b) => IndexOf(a.Status).CompareTo(IndexOf(b.Status)),
            "title" => (a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase),
            "id" => (a, b) => a.Id.CompareTo(b.Id),
            "manual" => (a, b) => Rank(a).CompareTo(Rank(b)) is int r && r != 0 ? r : byPriority(a, b),
            _ => byPriority,
        };
        List<WorkItem> list = items.ToList();
        list.Sort((a, b) => (cmp(a, b) is int c && c != 0 ? c : a.Id.CompareTo(b.Id)) * o.SortDir);
        return list;
    }

    private static int IndexOf(string status) => WorkItemsApi.Statuses.ToList().IndexOf(status) is var at and >= 0 ? at : WorkItemsApi.Statuses.Count;   // a project's own statuses follow the built-in ones
}
