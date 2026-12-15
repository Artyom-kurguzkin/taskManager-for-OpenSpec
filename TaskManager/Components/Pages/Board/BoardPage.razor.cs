using Features;
using Features.PublicDTOs;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Radzen;
using Radzen.Blazor;
using TaskManager.Components.Pages;
using TaskManager.Components.Shared;
using TaskManager.AppState;
using TaskManager.BackgroundJobs;
using TaskManager.Helpers;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Components.Pages;

public partial class BoardPage
{
    [Inject] private SettingsStore Settings { get; set; } = default!;
    [Inject] private IServiceProvider Provider { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;

    /// <summary>One open repository on the board: its items and features, and the columns they fall into under the current options.</summary>
    private sealed record Project(string Root, string Name, IReadOnlyList<WorkItem> Items, IReadOnlyList<Feature> Features,
        IReadOnlyDictionary<string, string> Names, IReadOnlyList<BoardSection> Sections, IReadOnlyDictionary<string, string> Colours, IReadOnlyList<string> Statuses,
        IReadOnlySet<int> Dirty,   // the items with uncommitted changes (the card's marker; empty while a commit is chosen)
        IReadOnlySet<int> Waiting,   // #wi255 1.34: the items whose chat waits on the owner (the second, red dot): one set for the card, the list's row and the calendar's row
        IReadOnlySet<int> Failing,   // the items a linked test of which failed in the newest results (the card's marker)
        IReadOnlyDictionary<int, int> Bugs,   // each item's unresolved bugs: open subtasks too (SubtaskTally)
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Overrides)   // the project's colour overrides (#wi285), by identity
    {
        public IEnumerable<(string? Category, BoardColumn Column)> Flat => Sections.SelectMany(s => s.Columns.Select(c => (s.Category, c)));
    }

    private BoardOptions O = new();
    /// <summary>The options as this view reads them: the list's own groups and subgroups (flat until chosen) stand in for the board's columns and rows.</summary>
    private BoardOptions Opt => View == "list" ? O.ForList() : O;

    /// <summary>The pane this board sits in while the window is split (null with one pane): a work item opened from it goes to the neighbouring pane.</summary>
    [CascadingParameter] public Pane? Pane { get; set; }
    private string View => O.View;
    /// <summary>#wi267: this page's pane (with one pane the window's only one); every board option is the pane's own, not the repository's.</summary>
    private Pane Mine => Pane ?? Popups.Panes.Active;
    /// <summary>This pane's options for the repository (a pane that has none yet starts from the repository's saved ones).</summary>
    private BoardOptions Saved(string root) => Settings.Board(root, Mine);
    private List<Project> projects = [];   // the visible projects (open tabs not hidden), in tab order
    private readonly HashSet<(string Root, int Id)> selected = [];   // a number is only unique within its project
    private (string Root, int Id)? keyAnchor, keyLead;   // #wi290: where a Shift+arrow selection began (the last item clicked or reached by an arrow) and its active end
    private readonly HashSet<string> selectedProjects = [];          // project headings Shift-clicked, to move with the arrow keys

    /// <summary>Shift / Ctrl / ⌘-click on a project's heading selects it, as a card is selected; the arrow keys then move it.</summary>
    private void ProjectClick(string root, MouseEventArgs e)
    {
        if (!(e.ShiftKey || e.CtrlKey || e.MetaKey)) return;
        selected.Clear();   // projects, rows or cards, never mixed: the arrow keys move one kind
        selectedRows.Clear();
        selectedColumns.Clear();
        Toggle(selectedProjects, root);
    }

    private Action<MouseEventArgs>? backgroundClickHandler;
    /// <summary>The wrapper's click: one delegate for the page's life, and it does not render the page unless it changed something.</summary>
    private Action<MouseEventArgs> BackgroundClickHandler => backgroundClickHandler ??= EventUtil.AsNonRenderingEventHandler<MouseEventArgs>(BackgroundClick);

    /// <summary>A plain click on the board or list (not on a project heading) lets go of the selected projects, rows and items; one that came up from an item is that item's (ItemClick).</summary>
    private void BackgroundClick(MouseEventArgs e)
    {
        bool onItem = itemClicked;   // the click came up from a card or row: it examined or opened it, so it is not "somewhere else"
        itemClicked = false;
        if (e.ShiftKey || e.CtrlKey || e.MetaKey) return;
        bool held = selectedProjects.Count + selectedRows.Count + selectedColumns.Count > 0 || (!onItem && selected.Count > 0);
        if (!onItem) selected.Clear();   // empty space lets go of the selected items too
        selectedProjects.Clear();
        selectedRows.Clear();
        if (!onItem) Popups.Examine(null);   // redraws by ExamineChanged when something was examined
        selectedColumns.Clear();
        if (held) StateHasChanged();   // the handler does not render (see the markup): only a selection let go is a change to show
    }

    private readonly HashSet<string> selectedColumns = [];   // status column headers Shift-clicked in the shared header row (their keys), to merge

    /// <summary>Shift / Ctrl / ⌘-click on a status column's header selects it (a plain click opens its menu); "Merge" in the menu then folds the selected ones into one column.</summary>
    private void ColumnClick(string key, MouseEventArgs e)
    {
        if (!(e.ShiftKey || e.CtrlKey || e.MetaKey) || key == BoardModel.Unassigned) return;   // the unassigned column has no place in the order
        selected.Clear();   // columns, projects, rows or cards, never mixed
        selectedProjects.Clear();
        selectedRows.Clear();
        Toggle(selectedColumns, key);
    }

    private readonly Dictionary<string, Menu?> columnMenus = [];   // the board's column header menus by MenuKey, opened from the keyboard

    private static string MenuKey(Project? p, BoardColumn col) => $"{p?.Root}|{col.Key}";

    /// <summary>#wi261: a plain click on a board column header selects that header alone (so it can be dragged or moved with the arrow keys); a modifier click toggles it (ColumnClick). The menu takes a double-click.</summary>
    private void HeaderClick(string key, MouseEventArgs e)
    {
        if (e.ShiftKey || e.CtrlKey || e.MetaKey) { ColumnClick(key, e); return; }
        if (key == BoardModel.Unassigned) return;
        selected.Clear();
        selectedProjects.Clear();
        selectedRows.Clear();
        selectedColumns.Clear();   // one header; the second click of a double-click selects the same one again, it does not toggle it off
        selectedColumns.Add(key);
    }

    /// <summary>Enter or Space on a focused column header opens its menu, as the double-click does (its first entry focused: MenuList).</summary>
    private void HeaderKey(string menuKey, KeyboardEventArgs e)
    {
        if ((e.Key == "Enter" || e.Key == " ") && columnMenus.GetValueOrDefault(menuKey) is Menu m) m.Open();   // ponytail: Space is not prevented from scrolling the board (preventDefault would also eat the arrows)
    }

    /// <summary>The columns of the shared header row, in the order shown.</summary>
    private List<string> HeadColumns => projects.Count == 0 ? [] : [.. projects[0].Sections[0].Columns.Select(c => c.Key)];

    /// <summary>"Merge" on a selected header: the selected columns become one, called after the first of them unless another name is typed. Saved with the board, in the user's settings.</summary>
    private async Task MergeSelected()
    {
        List<string> picked = [.. HeadColumns.Where(selectedColumns.Contains)];   // in column order; taken before the dialog, as a click elsewhere lets go of the selection
        if (picked.Count < 2) return;
        if (await Popups.Prompt("Merge columns", picked[0], "Merge", picked[0]) is not string name || name.Trim().Length == 0) return;
        selectedColumns.Clear();
        MergeColumns(picked, name);
    }

    /// <summary>"Merge with Completed": the column and every column that looks like it (case, spaces, dashes) in one click, named after the fixed status.</summary>
    private void MergeLookAlikes((string Fixed, IReadOnlyList<string> Columns) look)
    {
        selectedColumns.Clear();
        MergeColumns(look.Columns, look.Fixed);
    }

    private void Unmerge(string name)
    {
        selectedColumns.Remove(name);
        if (BoardModel.MergeOf(O, name) is { } merge) LogMergeEvent(merge.Statuses, id => WorkItemsApi.LogStatusUnmerge(id, name));   // the logs are written by the projects' writers (#wi254 C3)
        Set(BoardModel.Unmerge(O, name));
    }

    // ── merges are status events in the projects' logs, so every computer that syncs them shows the same columns (#wi244) ──

    /// <summary>Folds the columns into one called <paramref name="name"/>: written as one event in the log of every open project that has one of its statuses, then shown.</summary>
    private void MergeColumns(IReadOnlyCollection<string> columns, string name)
    {
        BoardOptions merged = BoardModel.Merge(O, columns, name);
        if (BoardModel.MergeOf(merged, name.Trim()) is { } merge) { List<string> cols = [.. columns]; LogMergeEvent(merge.Statuses, id => WorkItemsApi.LogStatusMerge(id, merge.Name, cols, merge.Statuses)); }   // the logs are written by the projects' writers (#wi254 C3)
        Set(merged);
    }

    /// <summary>
    /// Writes an event (one id) in the log of each open project that has one of the statuses; when none has, in every open project's. Each project's board writer writes its own (#wi254 C3: the window's
    /// thread wrote the logs here when an older version's merges moved into them); the statuses are the board configuration's snapshot.
    /// </summary>
    private void LogMergeEvent(IReadOnlyList<string> statuses, Action<string> write)
    {
        List<string> roots = [.. Workspace.Projects];
        if (roots.Count == 0) return;
        List<string> owners = [.. roots.Where(r => Workspace.In(r, () => BoardConfigCache.Snapshot().Statuses.Any(statuses.Contains)))];
        string id = Workspace.In(roots[0], WorkItemsApi.NewStatusEventId);
        foreach (string root in owners.Count > 0 ? owners : roots) _ = Workspace.Writer(root).Do("LogStatusMerge", () => { write(id); return (true, ""); });
    }

    /// <summary>
    /// The merges the page uses are what replaying the projects' status events leaves. An older version kept them in the user's settings: those are written to the logs once (as merge events), then the settings' copy is only what the logs said last.
    /// </summary>
    private void MergesFromTheLogs(IReadOnlyList<string> roots)
    {
        if (roots.Count == 0) return;
        BoardOptions o = O;
        if (!o.MergesInLogs && o.Merges is { Count: > 0 } legacy)
        {
            List<StatusEvent> have = [.. roots.SelectMany(r => Workspace.In(r, () => BoardConfigCache.Snapshot().StatusEvents))];
            IReadOnlyList<(string Name, IReadOnlyList<string> Statuses)> known = WorkItemsApi.StatusMergesOf(have);
            foreach (StatusMerge m in legacy.Where(m => !known.Any(k => k.Name == m.Name)))
                LogMergeEvent(m.Statuses, id => WorkItemsApi.LogStatusMerge(id, m.Name, m.Statuses, m.Statuses));
        }
        List<StatusEvent> events = [.. roots.SelectMany(r => Workspace.In(r, () => BoardConfigCache.Snapshot().StatusEvents))];   // the status log as last read: read again on the pool when it moved (#wi247 1.43)
        IReadOnlyList<StatusMerge> derived = [.. WorkItemsApi.StatusMergesOf(events).Select(m => new StatusMerge(m.Name, m.Statuses))];
        o = o with { Merges = derived.Count == 0 ? null : derived, MergesInLogs = true };
        if (o != O && !(o.MergesInLogs == O.MergesInLogs && BoardModel.SameMerges(o.Merges, O.Merges))) Remember(o);
    }

    private readonly HashSet<string> selectedRows = [];   // swimlane headers Shift-clicked (BoardModel.RowKey), to move with the arrow keys
    /// <summary>Arrow keys on selected column headers or list groups: up / down past the unselected neighbour, among the columns of the one section that holds them all; the order is the board's column order.</summary>
    private void MoveColumns(int dir)
    {
        if (projects.SelectMany(p => p.Sections).Select(s => s.Columns.Select(c => c.Key).Where(k => k != BoardModel.Unassigned).ToList()).FirstOrDefault(k => selectedColumns.All(k.Contains)) is not { } keys) return;
        List<string> siblings = [.. keys.Select(k => BoardModel.ColumnKey(Opt, k))];
        Set(BoardModel.StepKeys(O, siblings, [.. keys.Where(selectedColumns.Contains).Select(k => BoardModel.ColumnKey(Opt, k))], dir));
    }

    private (IReadOnlyList<string> Siblings, IReadOnlyList<string> Moving)? draggingRow;   // a swimlane header being dragged, or every selected one

    private List<string> RowKeys(BoardSection sec) => [.. BoardModel.Swimlanes(sec).Select(r => BoardModel.RowKey(Opt.Swimlane, r.Key))];

    /// <summary>Shift / Ctrl / ⌘-click on a swimlane header selects it, as on a project heading; the arrow keys then move it.</summary>
    private void RowClick(string key, MouseEventArgs e)
    {
        if (!(e.ShiftKey || e.CtrlKey || e.MetaKey)) return;   // a plain click is the board's (BackgroundClick): it lets go
        selected.Clear();
        selectedProjects.Clear();
        selectedColumns.Clear();
        Toggle(selectedRows, key);
    }

    private void HideRow(string key)
    {
        selectedRows.Remove(key);
        Set(BoardModel.ToggleHidden(O, key));   // the side menu's Hidden list brings it back
    }

    /// <summary>A header drag carries every selected header when the dragged one is part of the selection, as a card drag does.</summary>
    private void StartRowDrag(IReadOnlyList<string> siblings, string key)
    {
        dragging = null;
        draggingColumn = null;
        draggingRow = (siblings, selectedRows.Contains(key) ? [.. siblings.Where(selectedRows.Contains)] : [key]);
    }

    /// <summary>The dragged headers dropped in front of a row (<paramref name="before"/>), or after the last one (null).</summary>
    private void DropRow(string? before)
    {
        if (draggingRow is not (IReadOnlyList<string> siblings, IReadOnlyList<string> moving)) return;
        draggingRow = null;
        if (before is null || siblings.Contains(before)) Set(BoardModel.Insert(O, siblings, moving, before));
    }

    /// <summary>Arrow keys on selected swimlane headers: up / down past the unselected neighbour.</summary>
    private void MoveRows(int dir)
    {
        List<List<string>> rowsOfProjects = [.. projects.SelectMany(p => p.Sections).Select(RowKeys)];
        if (rowsOfProjects.FirstOrDefault(r => selectedRows.All(r.Contains)) is { } siblings)
            Set(BoardModel.StepKeys(O, siblings, [.. siblings.Where(selectedRows.Contains)], dir));
    }

    private (Project From, IReadOnlyList<(WorkItem Item, string Column, string? Row)> Cards)? dragging;   // the dragged card, or every selected card of its project, with the column and row each is dragged from
    private (IReadOnlyList<string> Siblings, IReadOnlyList<string> Moving)? draggingColumn;   // a column header or group name being dragged, or every selected group header with it

    internal static readonly IReadOnlyList<(string, string)> Views = [("board", "Board"), ("list", "List"), ("calendar", "Calendar"), ("analytics", "Analytics")];
    internal static readonly IReadOnlyList<(string, string)> Units = [("tasks", "Work items"), ("subtasks", "Subtasks")];
    // One field list for the three Organise options: columns take any of them, rows and colour also "none".
    internal static readonly IReadOnlyList<(string, string)> GroupBys = [("status", "status"), ("feature", "feature"), ("label", "label"), ("priority", "priority"), ("contributor", "contributor"), ("due", "due date"), ("started", "start date")];
    internal static readonly IReadOnlyList<(string, string)> Swimlanes = [("none", "none"), .. GroupBys];
    internal static readonly IReadOnlyList<(string, string)> ListGroupBys = [("none", "none"), .. GroupBys];   // the list's groups and subgroups: none (flat) or any field
    internal static readonly IReadOnlyList<(string, string)> ColorBys = [.. GroupBys, ("none", "none")];
    internal static readonly IReadOnlyList<(string, string)> Periods =[("all", "any time"), ("overdue", "overdue"), ("today", "today"), ("week", "this week"), ("month", "this month"), ("none", "no due date")];
    internal static readonly IReadOnlyList<(string, string)> SortBys =
        [("priority", "priority"), ("feature", "feature"), ("label", "label"), ("who", "contributor"), ("modified", "date modified"), ("created", "date created"), ("status", "status"), ("title", "title"), ("id", "id"), ("manual", "my order")];

    private IReadOnlyList<(string, string)> People =>
        [("all", "everyone"), .. projects.SelectMany(p => p.Items).SelectMany(i => i.Contributors).Distinct().Order().Select(p => (p, p))];

    private bool Multi => projects.Count > 1;

    /// <summary>Several projects with the same columns (grouped by status or label): one header row above serves them all.</summary>
    private bool Aligned => Multi && Opt.Swimlane == BoardModel.NoSwimlane && projects.All(p => p.Sections.Count == 1)
        && projects.Select(p => string.Join("|", p.Sections[0].Columns.Select(c => c.Key))).Distinct().Count() == 1;

    private IReadOnlyList<string> HeadKeys => projects[0].Sections[0].Columns.Select(c => BoardModel.ColumnKey(Opt, c.Key)).ToList();

    /// <summary>A project folded to its heading, on the board and in the list; "show all hidden" does not unfold it, and its items count in no column header.</summary>
    private bool Collapsed(Project p) => Settings.ProjectCollapsed(p.Root);
    private bool IsActive(Project p) => Workspace.Root is string r && SettingsStore.Key(r) == SettingsStore.Key(p.Root);
    /// <summary>The project a shared control (the header row's "+ Add work item") acts on: the active one, else the first shown.</summary>
    private Project? Active => projects.FirstOrDefault(IsActive) ?? projects.FirstOrDefault();

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Settings.Changed += OnSettings;
        Popups.Panes.Changed += OnSettings;   // #wi267: another view chosen for this pane
        Popups.ExamineChanged += OnExamineChanged;
        Nav.LocationChanged += OnLocation;
        if (Provider.GetService(typeof(TaskManager.Agents.ChatSessions)) is TaskManager.Agents.ChatSessions chats) { sessions = chats; sessions.Changed += OnSessionsChanged; ListenToSessions(); }
        if (Workspace.ViewRoot is string root) O = Saved(root);
        projectState = ProjectState;
    }

    // The side menu edits the view options, and the hidden / collapsed projects, through the settings store. Other settings
    // (the grid's own layout, the theme) change nothing here, so they cause no reload.
    private string projectState = "";
    private string ProjectState => string.Join(";", Settings.Current.OpenRepos ?? []) + "|" + string.Join(";", Settings.Current.HiddenProjects ?? []) + "|" + string.Join(";", Settings.Current.CollapsedProjects ?? []);   // tab order, hidden, collapsed

    private void OnSettings() => InvokeAsync(() =>
    {
        BoardOptions o = Workspace.ViewRoot is string root ? Saved(root) : O;
        if (o == O && ProjectState == projectState) return;
        O = o;
        bool projectsChanged = ProjectState != projectState;
        projectState = ProjectState;
        Load();
        if (projectsChanged) listVersion++;   // a project folded or unfolded changes no read, but the list's group rows are told their state again (GroupRowRender) only when the grid draws
        StateHasChanged();
    });

    /// <summary>The board reads once, then on a workspace or settings change: its parameters (embedded, the open item) only mark rows.</summary>
    protected override object? LoadKey => "board";

    /// <summary>How many times the page read the repositories (every <see cref="Load"/>): a test checks that an arrow key or a drop reads none, or once.</summary>
    public int Reads { get; private set; }

    /// <summary>The stamps the cards and the grid draw by, added: a test checks that a load which changed nothing bumps neither.</summary>
    public long Versions => loadVersion + listVersion;

    /// <summary>What one project's read of the repository gave: the page projects from it again, with no read, when only the options change.</summary>
    private sealed record Read(string Root, IReadOnlyList<WorkItem> Items, IReadOnlyList<Feature> Features, IReadOnlyDictionary<string, string> Names,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Lanes, IReadOnlyList<string> Statuses, IReadOnlySet<int> Dirty, IReadOnlySet<int> Waiting, IReadOnlySet<int> Failing, IReadOnlyDictionary<int, int> Bugs,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Overrides);   // the project's colour overrides (#wi285): the config's own instance, the same while they are

    private List<Read> reads = [];
    private string readFor = "";   // the commit filter the reads were made for: it changes what is read
    private BoardOptions? projectedFor;                  // the options the projects were built with (null: nothing projected yet)
    private IReadOnlyList<string> warnings = [];
    private string gitSeen = "";   // the projects whose git was ready at the last read
    private bool loading;   // a project's headers are still being read: the skeleton (board) or a Loading line (the other views) stands in for what it will show

    /// <summary>The items a drop or a pill showed before the write was made, by project and number, as they were shown: the persisted item may differ from the shown one in the stamps the change wrote only.</summary>
    private readonly Dictionary<(string Root, int Id), WorkItem> shown = [];

    /// <summary>A drop's writes raise <see cref="Workspace.Changed"/> inside it: the drop reads once, itself, when they are done.</summary>
    private int landing;
    protected override void OnWorkspaceChanged() { if (landing == 0) base.OnWorkspaceChanged(); }

    protected override void Load()
    {
        Reads++;
        // A project whose headers are not in yet (the pool is reading them at the start) is not read here: the page would read the whole repository on the window's thread. The skeleton stands in until the load says it is in.
        List<string> shownRoots = [.. Workspace.Projects.Where(r => !Settings.ProjectHidden(r))];
        List<string> roots = [.. shownRoots.Where(r => !Workspace.IsLoading(r))];
        loading = roots.Count < shownRoots.Count;
        if (roots.Count == 0 && loading) { reads = []; projects = []; warnings = []; return; }
        Dictionary<string, (int Shown, int Total)> done = [];
        List<Read> fresh = [.. roots.Select(r => Workspace.In(r, () =>
        {
            IReadOnlyList<WorkItem> items = ItemsCache.All();
            if (ShowsCompleted)   // #wi254 2.16: the archived items are not held by the board: the ones changed last are read from the index database, a page at a time (2.19: on the pool)
            {
                (IReadOnlyList<WorkItem> shut, int total) = Completed(r, View == "analytics" ? int.MaxValue : completedShown);
                if (shut.Count > 0) items = [.. items, .. shut];
                done[r] = (shut.Count, total);
            }
            BoardConfigCache.BoardConfig config = BoardConfigCache.Snapshot();   // features, lanes, statuses: what was read last, read again on the pool when the files moved (#wi247 1.43)
            return new Read(r, items, config.Features, config.FeatureNames, config.Lanes, config.Statuses,
                O.Commit == "any" && Workspace.IsGitReady(r) ? BoardModel.Uncommitted(items) : new HashSet<int>(),   // the uncommitted marker reads the project's own git history and files (the commit filter); not before git is ready (the pool reads it at the start)
                WaitingOf(r),
                FailingTests(items), SubtaskTally.OpenBugs(), config.Colours);
        }))];
        completedCounts = done;
        MergesFromTheLogs(roots);
        warnings = Workspace.Root is string active && Workspace.IsLoading(active) ? [] : WorkItemsApi.GetWarnings(ItemsCache.All(includeHidden: true), BoardConfigCache.Snapshot().Problems);   // read here, not in the markup: a render reads no file; the items from the index (#wi247 1.42), config.yaml's problems from the snapshot (1.43)
        string gitNow = string.Join('|', roots.Where(Workspace.IsGitReady));
        bool gitMoved = gitNow != gitSeen;   // git became ready for a project since the last read: the commit filter and the uncommitted marks apply now, whatever else is the same
        gitSeen = gitNow;
        if (!gitMoved && projectedFor == O && SameReads(reads, fresh, null)) return;   // what the page shows is what the repositories hold: the echo of its own write
        if (!gitMoved && projectedFor == O && shown.Count > 0 && SameReads(reads, fresh, shown)) { reads = fresh; shown.Clear(); return; }   // the drop it showed, as written
        reads = fresh;
        readFor = O.Commit;
        shown.Clear();
        Reproject();
    }

    /// <summary>How many archived (Completed) items the board shows per project, the ones changed last: "Show more" adds as many again (#wi254 2.16).</summary>
    private const int CompletedPage = 100;
    private int completedShown = CompletedPage;
    private Dictionary<string, (int Shown, int Total)> completedCounts = [];
    private readonly Dictionary<string, (IReadOnlyList<WorkItem> Items, int Total)> completedLast = [];   // per project: the page of archived items drawn last, drawn again while the next one is read
    private readonly HashSet<string> completedReading = [];   // the projects whose Completed page is being read on the pool

    /// <summary>
    /// The Completed page of project <paramref name="root"/> with no read of the index database on the window's thread (#wi254 2.19): the one held when nothing moved, else the last one drawn while
    /// the new one is read on the pool (the page draws again when it is in, and says it is loading meanwhile).
    /// </summary>
    private (IReadOnlyList<WorkItem> Items, int Total) Completed(string root, int take)
    {
        if (ItemsCache.ArchivedHeld(root, take) is { } held)
        {
            completedReading.Remove(root);
            return completedLast[root] = held;
        }
        completedReading.Add(root);
        ReadOnPoolOnce(("completed", root, take), () => ItemsCache.Archived(root, take), _ => Refresh(), _ => completedReading.Remove(root));
        return completedLast.GetValueOrDefault(root, ([], 0));
    }

    /// <summary>Whether a project's Completed page is still being read (the page says "loading").</summary>
    private bool CompletedLoading => completedReading.Count > 0;

    /// <summary>Whether the archived items are drawn at all: not while the Completed column is hidden under the status grouping.</summary>
    private bool ShowsCompleted => !(Opt.GroupBy == "status" && BoardModel.IsHidden(O, BoardModel.ColumnKey(Opt, "Completed")));

    /// <summary>The Completed items shown and there are, summed over the projects, when some are not shown; null when all are.</summary>
    private (int Shown, int Total)? CompletedMore =>
        View == "analytics" || completedCounts.Values.All(c => c.Shown >= c.Total) ? null : (completedCounts.Values.Sum(c => c.Shown), completedCounts.Values.Sum(c => c.Total));

    /// <summary>How many cards a board column draws at first, and how many more each "Show more" adds (#wi254 2.16).</summary>
    private const int CardPage = 100;
    private readonly Dictionary<(string Root, string Column, string? Swim), int> cardsShown = [];

    private int CardsShown(Project p, BoardColumn col, string? swim) => cardsShown.GetValueOrDefault((p.Root, col.Key, swim), CardPage);

    private void ShowMoreCards(Project p, BoardColumn col, string? swim)
    {
        cardsShown[(p.Root, col.Key, swim)] = CardsShown(p, col, swim) + CardPage;
        StateHasChanged();
    }

    private void ShowMoreCompleted()
    {
        completedShown += CompletedPage;
        Load();
        StateHasChanged();
    }

    /// <summary>Whether two reads hold the same: items by instance (the cache keeps an unchanged item's), the rest by value. <paramref name="drops"/>: items a drop showed ahead of its write.</summary>
    private static bool SameReads(List<Read> a, List<Read> b, Dictionary<(string Root, int Id), WorkItem>? drops) =>
        a.Count == b.Count && a.Zip(b).All(t => t.First.Root == t.Second.Root
            && (ReferenceEquals(t.First.Items, t.Second.Items) || t.First.Items.Count == t.Second.Items.Count && t.First.Items.Zip(t.Second.Items).All(i =>
                ReferenceEquals(i.First, i.Second) || drops is not null && i.First.Id == i.Second.Id && drops.TryGetValue((t.First.Root, i.Second.Id), out WorkItem? want) && Agrees(want, i.Second)))
            && t.First.Features.SequenceEqual(t.Second.Features)
            && t.First.Names.Count == t.Second.Names.Count && !t.First.Names.Except(t.Second.Names).Any()
            && t.First.Lanes.Count == t.Second.Lanes.Count && t.First.Lanes.All(l => t.Second.Lanes.TryGetValue(l.Key, out IReadOnlyList<string>? o) && l.Value.SequenceEqual(o))
            && t.First.Statuses.SequenceEqual(t.Second.Statuses)
            && ReferenceEquals(t.First.Overrides, t.Second.Overrides)
            && t.First.Dirty.SetEquals(t.Second.Dirty) && t.First.Waiting.SetEquals(t.Second.Waiting) && t.First.Failing.SetEquals(t.Second.Failing) && SubtaskTally.Same(t.First.Bugs, t.Second.Bugs));

    /// <summary>Whether the persisted item holds the fields a projection changed as it was shown (the stamps the write made are not compared).</summary>
    private static bool Agrees(WorkItem shown, WorkItem written) =>
        shown.Status == written.Status && shown.Priority == written.Priority && (shown.Label ?? "") == (written.Label ?? "")
        && shown.Contributors.SequenceEqual(written.Contributors) && shown.Features.Select(f => f.Path).SequenceEqual(written.Features.Select(f => f.Path));

    /// <summary>A project's colour map: the one it had when it holds the same (a card draws again only when what it shows changed, #wi254 2.19).</summary>
    private IReadOnlyDictionary<string, string> SameColours(string root, IReadOnlyDictionary<string, string> made) =>
        projects.FirstOrDefault(p => p.Root == root)?.Colours is { } had && had.Count == made.Count && made.All(c => had.TryGetValue(c.Key, out string? v) && v == c.Value) ? had : made;

    /// <summary>Builds the columns, rows and cards from what was read, for the current options; no repository read. Stamps the cards and the grid, which draw again for it.</summary>
    private void Reproject()
    {
        // a category pick whose value is gone (a status renamed, a label no longer used) is dropped from the filter, so it neither hides everything nor shows as a pill.
        // Not while a project is still being read or a commit filter narrows what was read: its values would only look gone.
        if (O.Categories is { } picks && !loading && reads.Count > 0 && O.Commit == "any")
        {
            List<(IReadOnlyList<WorkItem>, IReadOnlyList<Feature>, IReadOnlyList<string>)> shown = [.. reads.Select(x => (x.Items, x.Features, x.Statuses))];
            Dictionary<string, IReadOnlyList<string>> live = picks.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)[.. c.Value.Intersect(BoardModel.CategoryValues(c.Key, shown, O.Merges))]);
            if (live.Any(c => c.Value.Count != picks[c.Key].Count)) Remember(O with { Categories = live });
        }
        // the status columns: each project's own list, or with several projects the union of their lists with the user's merges folded in
        IReadOnlyList<FieldValue> statusColumns = BoardModel.StatusColumns(reads.Select(x => x.Statuses), reads.Count > 1 ? O.Merges : null);
        // Build reads the project's own git history and files (the commit filter, which waits for git at the start), so it runs inside it
        projects = reads.Select(x => new Project(x.Root, Path.GetFileName(x.Root), x.Items, x.Features, x.Names,
            Workspace.In(x.Root, () => BoardModel.Build(x.Items, x.Features, x.Lanes, (Workspace.IsGitReady(x.Root) ? Opt : Opt with { Commit = "any" }), Today, statusColumns)), SameColours(x.Root, Workspace.In(x.Root, () => BoardModel.ColourMap(O.ColorBy, x.Items, x.Features))), x.Statuses, x.Dirty, x.Waiting, x.Failing, x.Bugs, x.Overrides)).ToList();
        // statuses are per project: a column its project lacks stays (empty, unavailable) only under a shared header row, else it is left out
        bool aligned = Aligned;
        projects = [.. projects.Select(p => p with { Sections = BoardModel.MarkAbsent(p.Sections, Opt, p.Statuses, aligned) })];
        projectedFor = O;
        loadVersion++;
        if (cardHandlers.Count > 4 * Math.Max(1024, projects.Sum(p => p.Items.Count))) { cardHandlers.Clear(); cardVersion++; }   // #wi254 2.19: the callbacks find their project, column and item when called, so they outlive a load; only a pile of gone ones is let go
        selectedColumns.RemoveWhere(k => !HeadColumns.Contains(k));
        selected.RemoveWhere(s => !projects.Any(p => p.Root == s.Root && p.Items.Any(i => i.Id == s.Id)));
        cachedFor = null;   // the examined item's neighbours are read again
        if (Popups.Examined is (string xr, int xi) && !projects.Any(p => p.Root == xr && p.Items.Any(i => i.Id == xi))) Popups.Examine(null);
        selectedProjects.RemoveWhere(r => !Multi || !projects.Any(p => p.Root == r));
        selectedRows.RemoveWhere(k => !projects.Any(p => p.Sections.Any(s => RowKeys(s).Contains(k))));   // a hidden row, or another row field
        // #wi254 2.19: the list's rows are made for the list only (the board, the calendar and the charts draw from the projects' columns): a change on a large board makes no row per item
        RowsMade = 0;
        if (View != "list") { rows = []; groups = []; }
        else
        {
            // a row that is what it was (same item, place and column content) keeps its instance, so the grid has nothing new to build for it; a column's content is compared once, not per row
            Dictionary<string, GridRow> was = [];
            foreach (GridRow r in rows) was.TryAdd(r.Key, r);
            Dictionary<(BoardColumn, BoardColumn), bool> sameColumn = [];
            bool Same(BoardColumn a, BoardColumn b)
            {
                if (ReferenceEquals(a, b)) return true;
                if (!sameColumn.TryGetValue((a, b), out bool same)) sameColumn[(a, b)] = same = a.Key == b.Key && a.Label == b.Label && a.Items.SequenceEqual(b.Items);
                return same;
            }
            rows = [.. projects.SelectMany((p, n) => BoardModel.Rows(p.Sections, p.Names, p.Root, p.Name, n * 1000, p.Bugs))
                .Select(r => was.TryGetValue(r.Key, out GridRow? old) && old with { Column = r.Column } == r && Same(old.Column, r.Column) ? old : Made(r))];
            groups = rows.GroupBy(r => r.Group).ToDictionary(g => g.Key, g => (g.First().Column, g.First().Category, g.First().Root));
        }
        if (gridSettings is null && O.ListSettings is string json)
            try { gridSettings = System.Text.Json.JsonSerializer.Deserialize<DataGridSettings>(json); ForgetVisibility(gridSettings); } catch (System.Text.Json.JsonException) { }
        if (grid is null) FillGroups();   // before the grid's first render: grouped from the start, not flat first and regrouped after it (a second pass over every row)
        if (grid is null && gridSettings is not null) gridSettings.Groups = [.. groupDescriptors];   // the grouping saved with the settings was made for the projects open then; the grid would apply it over this one (a column group where a project group is expected stops the page)
        listVersion++;   // the grid draws again for these rows, columns and options
    }

    /// <summary>What the list's grid shows is stamped: Load (rows, columns, options, projects) bumps it, a selection or an examine does not. It is the <see cref="RenderBoundary"/>'s version.</summary>
    private long listVersion;

    private readonly System.Collections.ObjectModel.ObservableCollection<GroupDescriptor> groupDescriptors = [];

    /// <summary>Groups by project (when several), column, then row value (when set); the group panel stays hidden. The grid is given this collection (Groups).</summary>
    private void FillGroups()
    {
        groupedMulti = Multi;
        groupedSwim = Opt.Swimlane;
        groupedCols = Opt.GroupBy != BoardModel.NoSwimlane;
        groupDescriptors.Clear();
        if (Multi) groupDescriptors.Add(new GroupDescriptor { Property = nameof(GridRow.Project), Title = "Project" });
        if (groupedCols) groupDescriptors.Add(new GroupDescriptor { Property = nameof(GridRow.Group), Title = "Column" });
        if (Opt.Swimlane != BoardModel.NoSwimlane) groupDescriptors.Add(new GroupDescriptor { Property = nameof(GridRow.Swim), Title = "Row" });
    }

    /// <summary>The items with a linked test that failed in the newest results file: read once per load (the cards do not read it), none when no item links a test.</summary>
    private static HashSet<int> FailingTests(IReadOnlyList<WorkItem> items)
    {
        if (!items.Any(i => i.Tests is { Count: > 0 })) return [];
        HashSet<(string, string)> failed = [.. TestResultsCache.Known().Results.Where(r => r.Outcome == "failed").Select(r => (r.Suite, r.Test))];   // as last read: the scan and the parse run on the pool (#wi247 1.41)
        return [.. items.Where(i => i.Tests is { Count: > 0 } links && links.Any(t => failed.Contains((t.Suite, t.Test)))).Select(i => i.Id)];
    }

    /// <summary>Stamps a load: the list's grid draws again for it (<see cref="listVersion"/> goes with it); the cards do not (#wi254 2.19: a card draws when what it shows changed).</summary>
    private long loadVersion;

    /// <summary>What the cards' callbacks are of: moves only when they are let go of (a card holding a gone one is drawn again).</summary>
    private long cardVersion;

    /// <summary>How many list rows the last projection made new (the others kept their instance; none outside the list view): a test checks that a one-item change makes few.</summary>
    internal int RowsMade { get; private set; }

    private GridRow Made(GridRow row) { RowsMade++; return row; }

    /// <summary>One card's callbacks, kept for the load (a card draws only when its key changes, so the callbacks it holds must stay the ones of its load).</summary>
    private sealed record CardHandlers(EventCallback<MouseEventArgs> Click, EventCallback<WorkItem> DragStart, EventCallback<WorkItem> Drop, EventCallback<WorkItem> Review);

    private readonly Dictionary<(string Root, int Id, string Column, string? Swim), CardHandlers> cardHandlers = [];

    private CardHandlers HandlersOf(Project p, BoardColumn col, WorkItem it, string? swim)
    {
        if (cardHandlers.TryGetValue((p.Root, it.Id, col.Key, swim), out CardHandlers? h)) return h;
        // #wi254 2.19: the callbacks find the project, the column and the item as the page holds them when called: they stay the card's across loads, so a load draws only the cards that changed
        string root = p.Root, column = col.Key;
        int id = it.Id;
        Project? Now() => projects.FirstOrDefault(x => x.Root == root);
        BoardColumn? ColumnNow(Project now) => now.Sections.SelectMany(s => swim is null ? s.Columns : (s.Rows ?? []).Where(r => r.Key == swim).SelectMany(r => r.Columns)).FirstOrDefault(c => c.Key == column);
        return cardHandlers[(p.Root, it.Id, col.Key, swim)] = new CardHandlers(
            EventCallback.Factory.Create<MouseEventArgs>(this, e => { if (Now() is { } now && now.Items.FirstOrDefault(i => i.Id == id) is { } item) CardClick(now, item, e); }),
            EventCallback.Factory.Create<WorkItem>(this, i => { if (Now() is { } now) StartCardDrag(now, i, column, swim); }),
            EventCallback.Factory.Create<WorkItem>(this, (Func<WorkItem, Task>)(t => Now() is { } now && ColumnNow(now) is { } c ? DropBefore(now, c, t, swim) : Task.CompletedTask)),
            EventCallback.Factory.Create<WorkItem>(this, (Func<WorkItem, Task>)(i => Now() is { } now ? ReviewItem(now, i) : Task.CompletedTask)));
    }

    /// <summary>A heading's click that only selects (Shift / Ctrl / ⌘): it draws the page when it did, and a plain click, which changes nothing, draws nothing.</summary>
    private Action<MouseEventArgs> Quiet(Action<MouseEventArgs> select) => EventUtil.AsNonRenderingEventHandler<MouseEventArgs>(e => { if (e.ShiftKey || e.CtrlKey || e.MetaKey) { select(e); StateHasChanged(); } });

    private Project ProjectOf(string root) => projects.First(p => p.Root == root);

    /// <summary>New options: nothing when they are the current ones; otherwise the columns and rows are built again from what the page holds (no repository read) and the settings are saved after a pause.</summary>
    private void Set(BoardOptions options)
    {
        if (options == O) return;
        Remember(options);
        if (options.Commit != readFor) Load(); else Reproject();   // what is read depends on the commit filter
    }

    private void Remember(BoardOptions options)
    {
        O = options;
        if (Workspace.ViewRoot is string root) Settings.SaveBoardSoon(root, O, Time, panes: Popups.Panes, pane: Mine);   // the repository keeps the last used; the pane keeps its own (#wi267)
    }

    /// <summary>
    /// "shut" for a column the user collapsed, else null (#wi278 2.4): one saved choice for the board's column, the list's group and the calendar's group. The board draws it
    /// as a narrow strip with its name and count, the list and the calendar as the group's heading and count; none shows its items, and each takes drops where it took them.
    /// </summary>
    private string? Shut(BoardColumn col) => Shut(col.Key);
    private string? Shut(string column) => BoardModel.IsCollapsed(O, BoardModel.ColumnKey(Opt, column)) ? "shut" : null;

    private readonly HashSet<string> reopenGroups = [];   // list groups "Expand group" just opened: the grid's group row is told to open once (Radzen keeps its own state)

    /// <summary>The column menu's Collapse / Expand, in every view; the list's and the calendar's chevrons on a column's group do the same.</summary>
    private void ToggleCollapsed(string column)
    {
        string key = BoardModel.ColumnKey(Opt, column);
        if (BoardModel.IsCollapsed(O, key)) reopenGroups.Add(key);
        Set(BoardModel.ToggleCollapsed(O, key));
    }

    /// <summary>The list's chevron on a column's group: the same saved choice as Collapse group.</summary>
    private void SetGroupCollapsed(Group g, bool collapsed)
    {
        if (IsSwimGroup(g)) { if (collapsed) shutGroups.Add(ShutKey(g)); else shutGroups.Remove(ShutKey(g)); return; }
        if (GroupOf(g) is var (col, _, _) && (Shut(col) is not null) != collapsed) ToggleCollapsed(col.Key);
    }

    // ── Calendar view: the Roadmap component draws the board's columns as groups, or the rows with the columns inside them ──
    private IReadOnlyList<RoadmapSource> RoadmapProjects => projects.Select(p => new RoadmapSource(p.Root, p.Name, p.Sections, p.Colours, p.Items, p.Dirty, Workspace.In(p.Root, () => BoardConfigCache.Snapshot().Sprints), p.Waiting)).ToList();   // #wi274: each project's own sprints; #wi255: its waiting items
    /// <summary>A click on a calendar bar or row: Shift or Ctrl/⌘ toggles it in the selection (#wi290), a plain one selects it alone or opens it (ItemClick).</summary>
    private void PickFrom((string Root, int Id, MouseEventArgs E) at)
    {
        Project p = ProjectOf(at.Root);
        NotePointer(at.E);
        if (at.E.ShiftKey || at.E.CtrlKey || at.E.MetaKey)
        {
            itemClicked = true;   // on its way up, the background must not let go of it
            ToggleSelect(p, p.Items.First(i => i.Id == at.Id));
            StateHasChanged();
        }
        else ItemClick(p, at.Id, at.E);
    }
    private bool SelectedOf(string root, int id) => selected.Contains((root, id));
    private void CalendarBackground()
    {
        if (!itemClicked) { Popups.Examine(null); if (selected.Count > 0) { selected.Clear(); StateHasChanged(); } }
        itemClicked = false;
    }
    private Action? calendarBackground;
    /// <summary>The calendar's background click: one delegate for the page's life, and it draws nothing itself (letting go of the examined item draws by ExamineChanged).</summary>
    private Action CalendarBackgroundHandler => calendarBackground ??= EventUtil.AsNonRenderingEventHandler(CalendarBackground);

    /// <summary>The calendar's resolution, first day in view and items fold (#wi259): kept with the view options, which draws nothing (the calendar keeps its own while open).</summary>
    private void CalendarView((string Scale, DateOnly At, bool? ItemsOpen) v)
    {
        BoardOptions o = O with { CalendarScale = v.Scale, CalendarAt = v.At, CalendarItemsOpen = v.ItemsOpen };
        if (o != O) Remember(o);
    }
    private Action<(string, DateOnly, bool?)>? calendarView;
    private Action<(string, DateOnly, bool?)> CalendarViewHandler => calendarView ??= EventUtil.AsNonRenderingEventHandler<(string, DateOnly, bool?)>(CalendarView);

    /// <summary>The calendar's items column dragged to a width, or back to the default (null, #wi256 1.1): kept with the view options; nothing is drawn (the calendar has drawn it).</summary>
    private void CalendarItemsWidth(int? px)
    {
        BoardOptions o = O with { CalendarItemsWidth = px };
        if (o != O) Remember(o);
    }
    private Action<int?>? calendarItemsWidth;
    private Action<int?> CalendarItemsWidthHandler => calendarItemsWidth ??= EventUtil.AsNonRenderingEventHandler<int?>(CalendarItemsWidth);

    /// <summary>A calendar bar dragged (#wi259): its new dates are shown at once and written as the Details' date editor writes them (WorkItemsApi.SetDates, one write).</summary>
    private Task CalendarDates((string Root, int Id, DateOnly? Started, DateOnly? Due) at)
    {
        Project p = ProjectOf(at.Root);
        WorkItem it = p.Items.First(i => i.Id == at.Id);
        return RunInBackground(() => WorkItemsApi.SetDates(it.Id, at.Started, at.Due),
            () => ShowItems(p, [it with { Started = at.Started, Due = at.Due, Modified = Ui.Now(Time) }]), Wi(it), root: p.Root);
    }

    // ── Analytics view: the Analytics component charts the active project's items (after the contributor, agent and period filters) ──
    private IReadOnlyList<WorkItem> AnalyticsItems => Active is { } p ? BoardModel.Filtered(p.Items, O, Today, p.Features) : [];
    /// <summary>
    /// The worklog of an item the charts replay, with no read on the window's thread (#wi254 2.19: they come from the index database or the files): the ones held, by item instance (an item that
    /// changed is a new instance); the others are read on the pool, all at once, and the charts are worked out again when they are in.
    /// </summary>
    private IReadOnlyList<WorkItemEvent> AnalyticsEvents(int id)
    {
        if (Active is not { } p) return [];
        if (eventsRoot != p.Root || !ReferenceEquals(eventsItems, p.Items))
        {
            if (eventsRoot != p.Root) eventsHeld.Clear();
            HashSet<WorkItem> now = new(p.Items, ReferenceEqualityComparer.Instance);
            foreach (WorkItem gone in eventsHeld.Keys.Where(k => !now.Contains(k)).ToList()) eventsHeld.Remove(gone);
            (eventsRoot, eventsItems, eventsById) = (p.Root, p.Items, p.Items.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First()));
            List<WorkItem> missing = [.. p.Items.Where(i => !eventsHeld.ContainsKey(i))];
            if (missing.Count > 0)
                ReadOnPoolOnce(("analytics", p.Root, p.Items), () => missing.Select(i => (Item: i, Events: ItemsCache.Events(i.Id))).ToList(),
                    read => { foreach ((WorkItem item, IReadOnlyList<WorkItemEvent> events) in read) eventsHeld[item] = events; analyticsVersion++; });
        }
        return eventsById.GetValueOrDefault(id) is { } held && eventsHeld.TryGetValue(held, out IReadOnlyList<WorkItemEvent>? events) ? events : [];
    }

    private string? eventsRoot;
    private IReadOnlyList<WorkItem>? eventsItems;
    private Dictionary<int, WorkItem> eventsById = [];
    private readonly Dictionary<WorkItem, IReadOnlyList<WorkItemEvent>> eventsHeld = new(ReferenceEqualityComparer.Instance);
    private int analyticsVersion;   // the charts are worked out again when the worklogs they replay came in
    private void SetCharts(IReadOnlyList<ChartSpec> charts) => Set(O with { Charts = charts });

    // ── List view: a Radzen DataGrid over the projects' columns ──
    private RadzenDataGrid<GridRow>? grid;
    private IReadOnlyList<GridRow> rows = [];
    private Dictionary<int, (BoardColumn Column, string? Category, string Root)> groups = [];
    private string? groupedSwim;                      // the swimlane field the grid's group descriptors include
    private DataGridSettings? gridSettings;   // column widths, order, visibility, sort and filters, remembered per repository
    private readonly HashSet<string> shutGroups = [];   // collapsed row-value groups, by project, column key and row value, kept across re-renders and data reloads (a column's group is the saved Collapsed choice)
    private bool? groupedMulti;               // whether the grid's group descriptors include the project level
    private bool groupedCols = true;          // ... and the column level (the list's groups; none = flat, or only projects and subgroups)
    private bool? subtasksApplied;            // the ShowSubtasks setting last pushed into the grid's expanded rows

    /// <summary>A column is shown unless hidden by the user, or it repeats what the rows are grouped by.</summary>
    /// <summary>The day by the app's clock.</summary>
    private DateOnly Today => Ui.Today(Time);

    private static string Day(DateTime? d) => d is { } v ? Ui.Day(DateOnly.FromDateTime(v)) : "";
    private static string Stamp(DateTime? d) => d is { } v ? Ui.Stamp(v) : "";   // "15:34. 16 Nov 26"

    // A column is left out while the list groups, subgroups or colours by its field (it returns when the arrangement changes); the user's own hidden columns stay hidden
    private bool Shown(string column) => !BoardModel.IsHidden(O, BoardModel.ListColumnKey(column)) && !BoardModel.ArrangedFields(O, "list").Any(f => BoardModel.FieldColumn(f) == column);

    // Asks what the grid is grouped by, not Multi: after the project list changes, the grid renders once with its old group
    // descriptors (OnAfterRenderAsync swaps them), and a group keyed by column read as a project group throws a cast in the render.
    private bool IsProjectGroup(Group g) => groupedMulti == true && g.Level == 0;

    /// <summary>With rows set the grid groups project (when several) → column → row value; this is the row-value level, inside a column.</summary>
    private bool IsSwimGroup(Group g) => groupedSwim is not (null or BoardModel.NoSwimlane) && g.Level == (groupedMulti == true ? 1 : 0) + (groupedCols ? 1 : 0);

    /// <summary>The last level of groups, the one that holds the item rows (and gets the "+ Add item" footer).</summary>
    private bool IsLeafGroup(Group g) => !IsProjectGroup(g) && (groupedSwim is null or BoardModel.NoSwimlane || IsSwimGroup(g));

    /// <summary>The list rows under a group (a row-value group's header shows its name and how many items it holds).</summary>
    private List<GridRow> SwimRowsOf(Group g) => [.. LeafRows((GroupResult)g.Data)];

    // a group above the last level holds subgroups, the last level holds the rows
    private static IEnumerable<GridRow> LeafRows(GroupResult r) =>
        r.Items is { } items ? items.OfType<GridRow>() : (r.Subgroups ?? []).SelectMany(LeafRows);

    private string ShutKey(Group g) =>
        IsSwimGroup(g) ? SwimRowsOf(g).FirstOrDefault() is { } r ? r.Root + "|" + r.Column.Key + "|swim|" + (string)g.Data.Key : ""
        : GroupOf(g) is var (col, _, root) ? root + "|" + col.Key : "";

    private (BoardColumn Column, string? Category, string Root) GroupOf(Group g) => groups[Convert.ToInt32((object)g.Data.Key)];

    /// <summary>The row value a drop on a list row lands in (null without rows).</summary>
    private static string? SwimOf(GridRow row) => row.Swim.Length > 0 ? row.Swim : null;

    /// <summary>How many times <see cref="RowRender"/> has run: the grid asks once per row on every pass, so tests read the cost of a click as a delta of this.</summary>
    public int RowRenders { get; private set; }

    /// <summary>Marks the row for the drag script, cell copy and styling (what the data says), and gives it the board's drop handlers.</summary>
    private void RowRender(RowRenderEventArgs<GridRow> args)
    {
        RowRenders++;
        GridRow row = args.Data!;   // Radzen declares it nullable; a row always has one
        args.Expandable = false;   // the row's own chevron expands it
        Project p = ProjectOf(row.Root);
        if (row.Item is not WorkItem it)
        {
            args.Attributes["data-empty"] = "";   // an empty column's placeholder: dropping on it lands in that column
            args.Attributes["ondrop"] = EventCallback.Factory.Create<DragEventArgs>(this, () => Drop(p, row.Column, SwimOf(row)));
            return;
        }
        args.Attributes["data-id"] = it.Id;
        args.Attributes["data-row"] = row.Key;
        args.Attributes["style"] = $"--band:var({BoardModel.ColourOf(it, O.ColorBy, Today, p.Colours)})";   // the row's colour (app.css), as a card's band
        if (O.ColorBy != "none") args.Attributes["data-tint"] = "";   // a wash of it over the whole row
        args.Attributes["onclick"] = EventUtil.AsNonRenderingEventHandler<MouseEventArgs>(e =>   // the board's select click, anywhere on the row; it renders only when it changed something
        {
            NotePointer(e);
            if (e.ShiftKey || e.CtrlKey || e.MetaKey) { ToggleSelect(p, it); StateHasChanged(); }
            else RowItemClick(p, it.Id, e);
        });
        args.Attributes["ondragstart"] = EventCallback.Factory.Create<DragEventArgs>(this, () => StartCardDrag(p, it, row.Column.Key, SwimOf(row)));
        args.Attributes["ondrop"] = EventCallback.Factory.Create<DragEventArgs>(this, () => DropBefore(p, row.Column, it, SwimOf(row)));
    }

    /// <summary>The rows RowMarks marks: the selected ones, the examined one and what it waits on and needs, the one open beside the list, and the selected project headings.</summary>
    private IReadOnlyList<RowMarks.RowMark> ListMarks()
    {
        List<RowMarks.RowMark> marks = [];
        foreach (GridRow row in rows)
        {
            if (row.Item is not WorkItem it) continue;
            Project p = ProjectOf(row.Root);
            RowMarks.Mark m = RowMarks.Mark.None;
            if (selected.Contains((p.Root, it.Id))) m |= RowMarks.Mark.Selected;
            m |= ExamineClass(p, it.Id) switch { "ex-on" => RowMarks.Mark.Examined, "ex-waits" => RowMarks.Mark.Waits, "ex-needs" => RowMarks.Mark.Needs, _ => RowMarks.Mark.None };
            if (m != RowMarks.Mark.None) marks.Add(new("data-row", row.Key, m));
        }
        foreach (string root in selectedProjects)
            if (projects.FirstOrDefault(p => p.Root == root) is { } gp) marks.Add(new("data-group", "proj:" + gp.Name, RowMarks.Mark.Selected));
        marks.AddRange(selectedColumns.Select(k => new RowMarks.RowMark("data-group", k, RowMarks.Mark.Selected)));   // selected group headers (the list's groups)
        marks.AddRange(selectedRows.Select(k => new RowMarks.RowMark("data-group", "swim:" + k[BoardModel.RowKey(Opt.Swimlane, "").Length..], RowMarks.Mark.Selected)));   // ... and subgroup headers
        return marks;
    }

    /// <summary>A group row stands for its column: a drop on it lands at the column's end. A project row (several projects) only heads.</summary>
    private void GroupRowRender(GroupRowRenderEventArgs args)
    {
        if (IsProjectGroup(args.Group!))
        {
            args.Attributes["data-group"] = "proj:" + args.Group!.Data.Key;
            args.Attributes["data-path-proj"] = (string)args.Group!.Data.Key;   // the sticky header's path (app.js _updatePath)
            if (projects.FirstOrDefault(p => p.Name == (string)args.Group!.Data.Key) is { } gp)
            {
                args.Attributes["onclick"] = EventCallback.Factory.Create<MouseEventArgs>(this, e => ProjectClick(gp.Root, e));   // Shift-click anywhere in the row selects the project
                if (reopenProjects.Contains(gp.Root)) args.Expanded = true;   // "Expand" from the name's menu: Radzen keeps its own state, so open it once
                else if (Collapsed(gp)) args.Expanded = false;
            }
            return;
        }
        if (IsSwimGroup(args.Group!))   // a row value inside a column: a drop on it lands in that column with that row value
        {
            if (SwimRowsOf(args.Group!).FirstOrDefault() is not { } first) return;
            string value = (string)args.Group!.Data.Key;
            args.Attributes["ondrop"] = EventCallback.Factory.Create<DragEventArgs>(this, () => value.Length > 0 ? DropOnSubgroup(ProjectOf(first.Root), first.Column, value) : Drop(ProjectOf(first.Root), first.Column, null));
            if (value.Length == 0)   // an empty column's placeholder row has no row value: no heading, only the column above it
            {
                args.Attributes["data-group"] = "";
                args.Attributes["style"] = "display:none";
            }
            else
            {
                args.Attributes["data-group"] = "swim:" + value;
                args.Attributes["data-path-swim"] = first.SwimLabel;
                args.Attributes["ondragstart"] = EventCallback.Factory.Create<DragEventArgs>(this, () => StartSubgroupDrag(value));   // the script lifts it only when selected
                args.Attributes["onclick"] = Quiet(e => RowClick(BoardModel.RowKey(Opt.Swimlane, value), e));   // Shift-click selects the subgroup, as a swimlane header; a plain click is the grid's (fold)
                if (shutGroups.Contains(ShutKey(args.Group!))) args.Expanded = false;
            }
            return;
        }
        (BoardColumn col, _, string root) = GroupOf(args.Group!);
        args.Attributes["data-group"] = col.Key;
        args.Attributes["data-path-col"] = col.Label;
        args.Attributes["ondragstart"] = EventCallback.Factory.Create<DragEventArgs>(this, () => StartGroupDrag(col.Key));   // the script lifts it only when selected
        args.Attributes["onclick"] = Quiet(e => ColumnClick(col.Key, e));   // Shift-click selects the group, as a column header; a plain click is the grid's (fold)
        if (Opt.GroupBy == "status") args.Attributes["data-path-fill"] = $"var({Ui.Band(col.Label)})";   // the status pill's colour, as the group header wears it
        args.Attributes["ondrop"] = EventCallback.Factory.Create<DragEventArgs>(this, () => Drop(ProjectOf(root), col, null));   // the column's end; the item keeps its row value
        // Radzen takes Expanded = true as "keep open" and ignores the chevron, so it is set only once after "Expand group"; the collapse/expand events keep the saved choice current
        if (reopenGroups.Contains(BoardModel.ColumnKey(Opt, col.Key))) args.Expanded = true;
        else if (Shut(col) is not null) args.Expanded = false;
    }

    private readonly HashSet<string> reopenProjects = [];   // projects the name's menu just expanded: the list's group row is told to open once

    /// <summary>The name menu's Collapse / Expand: the board's chevron setting, and the list's group row follows it.</summary>
    private void ToggleProjectCollapsed(Project p)
    {
        if (Settings.ProjectCollapsed(p.Root)) reopenProjects.Add(p.Root);
        Settings.ToggleProjectCollapsed(p.Root);
    }

    /// <summary>The list's project chevron keeps the same setting as the board's.</summary>
    private void SetProjectCollapsed(Group g, bool collapsed)
    {
        if (projects.FirstOrDefault(p => p.Name == (string)g.Data.Key) is { } p && Settings.ProjectCollapsed(p.Root) != collapsed) Settings.ToggleProjectCollapsed(p.Root);
    }

    private async Task ToggleRow(GridRow row)
    {
        if (grid is null) return;
        if (grid.IsRowExpanded(row)) await grid.CollapseRows([row]); else await grid.ExpandRow(row);
    }

    /// <summary>Which columns show is the page's own (Shown, from the grouping and the user's hides): a visibility the grid saved with its layout would keep a column hidden after the grouping that dropped it is gone, so the saved one is brought to what Shown says now.</summary>
    private void ForgetVisibility(DataGridSettings? settings)
    {
        foreach (DataGridColumnSettings c in settings?.Columns ?? [])
            c.Visible = c.Property is not string prop || Shown(prop switch { "Id" => "ID", "Modified" => "Updated", "Moved" => "In status since", _ => prop });
    }

    private void SaveGridSettings(DataGridSettings settings)
    {
        ForgetVisibility(settings);
        gridSettings = settings;
        O = O with { ListSettings = System.Text.Json.JsonSerializer.Serialize(settings) };
        if (Workspace.ViewRoot is string root) Settings.SaveBoard(root, O, Popups.Panes, Mine);   // no Load: nothing on the board changed
    }

    /// <summary>The grid instance that was handed its saved settings at its first after-render (see <see cref="LoadGridSettings"/>); a new grid (the list drawn again after another view) is handed them again.</summary>
    private RadzenDataGrid<GridRow>? settingsHandedTo;

    /// <summary>
    /// Radzen applies <c>Settings</c> in the grid's first after-render, but only if it saw the parameter change in its latest parameter set. In the window the render takes to reach the WebView
    /// and come back, the page draws the list again when the next load step lands (git ready, a few hundred milliseconds after the headers), the grid is given the same settings object once more,
    /// and it takes that as "unchanged": the saved header sort was never applied. This callback runs first in that after-render: the first time a grid asks, it is handed a copy, which it does take as changed.
    /// </summary>
    private void LoadGridSettings(DataGridLoadSettingsEventArgs args)
    {
        if (gridSettings is null || ReferenceEquals(settingsHandedTo, grid)) return;
        settingsHandedTo = grid;
        gridSettings = System.Text.Json.JsonSerializer.Deserialize<DataGridSettings>(System.Text.Json.JsonSerializer.Serialize(gridSettings));   // the page passes this same copy from here on, so the grid sees no further change
        args.Settings = gridSettings;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender) AppLog.MarkOnce("first-render");   // the start's timing marks: the first page drawn (the skeleton, usually)
        reopenProjects.Clear();   // the list has drawn them open once; from here Radzen's own state keeps them so
        reopenGroups.Clear();
        if (grid is null) return;
        bool grouping = Multi || Opt.GroupBy != BoardModel.NoSwimlane || Opt.Swimlane != BoardModel.NoSwimlane;   // nothing to group by: the flat list
        if ((grouping && grid.Groups.Count == 0) || groupedMulti != Multi || groupedSwim != Opt.Swimlane || groupedCols != (Opt.GroupBy != BoardModel.NoSwimlane))   // grouped by project (when several), column, then row value (when set); the group panel stays hidden
        {
            FillGroups();
            await grid.Reload();
            return;
        }
        if (subtasksApplied != O.ShowSubtasks)   // on: every row shows its subtasks; off: only rows opened by hand
        {
            subtasksApplied = O.ShowSubtasks;
            List<GridRow> withSubtasks = rows.Where(r => r.Item is { Subtasks.Count: > 0 }).ToList();
            // Radzen redraws the whole grid for either call, even with nothing to do: ask only when there is something to change, so a list that opens with no row to open or close draws once
            List<GridRow> change = [.. withSubtasks.Where(r => grid.IsRowExpanded(r) == !O.ShowSubtasks)];
            if (change.Count == 0) return;
            if (!O.ShowSubtasks) await grid.CollapseRows(change);
            else await grid.ExpandRows(change);
        }
    }

    private static void Toggle<T>(HashSet<T> set, T value)
    {
        if (!set.Remove(value)) set.Add(value);
    }

    /// <summary>Opens a work item's page; one from another project first makes that project the active one.</summary>
    private void OpenItem(Project p, int id)
    {
        if (!IsActive(p)) Workspace.Open(p.Root);
        string path = $"item/{id}";
        Pane? target = Pane is { } from ? Popups.Panes.ItemTarget(from) : null;
        if (target is null || target == Popups.Panes.Active) Nav.NavigateTo(path);   // alone, or the neighbour is the one the window follows
        else Popups.Panes.Navigate(target, path);   // split: the list stays, the item opens beside it
    }

    /// <summary>A click selects the card (and only it); on the one selected card it opens it; Shift or Ctrl/⌘-click adds it to the selection or removes it (#wi290). A drag fires no click.</summary>
    private void CardClick(Project p, WorkItem it, MouseEventArgs e)
    {
        NotePointer(e);
        if (e.ShiftKey || e.CtrlKey || e.MetaKey) ToggleSelect(p, it);
        else ItemClick(p, it.Id, e);
    }

    // ── Select and examine: a click on a card, row or calendar bar selects it alone (and with the side menu expanded looks at it); a click on the one selected item, or a double-click, opens it ──

    private bool itemClicked;   // a plain click on an item is on its way up to the board's BackgroundClick, which must not let go of it
    private (string Root, int Id)? openedByClick;   // the item the last click opened: the second click of a double-click on it must not open it again

    /// <summary>A plain click on a work item: the selection becomes that item (the menu, when expanded, examines it); a click on the item that is the whole selection opens it, and so does the second click of a double-click (one open, not two).</summary>
    private void ItemClick(Project p, int id, MouseEventArgs e)
    {
        itemClicked = true;
        (string Root, int Id) key = (p.Root, id);
        if (selected.Count == 1 && selected.Contains(key))
        {
            if (e.Detail < 2 || openedByClick != key) OpenItem(p, id);
            openedByClick = key;
            return;
        }
        openedByClick = null;
        selected.Clear();
        selected.Add(key);
        keyAnchor = keyLead = key;
        selectedProjects.Clear();
        selectedRows.Clear();
        selectedColumns.Clear();
        if (Popups.MenuExpanded) Popups.Examine(key);
        StateHasChanged();   // the handler of a list row or calendar bar does not render by itself
    }

    // ── #wi278 2.5, #wi290: Enter on the one selected item asks where to open it (here, a new pane, a new window) ──

    private (string Root, int Id, double X, double Y)? openMenu;   // the popup's item and its place
    private (double X, double Y) lastPointer = (120, 120);   // where the last click on an item was: where the popup hangs when the page cannot tell where the selected item is

    /// <summary>Remembers where an item was clicked.</summary>
    private void NotePointer(MouseEventArgs e) => lastPointer = (e.ClientX, e.ClientY) is (0, 0) && e.Detail == 0 ? lastPointer : (e.ClientX, e.ClientY);

    /// <summary>Opens the popup (Open here / in new pane / in new window) on the selected item, inside it where it is drawn. The one rule of the board, the list and the calendar.</summary>
    private async Task OpenMenuOf(string root, int id)
    {
        try { if (await Js.InvokeAsync<double[]?>("rtm.selectedAt") is [double x, double y]) lastPointer = (x, y); }
        catch (JSException) { }
        catch (InvalidOperationException) { }
        openMenu = (root, id, lastPointer.X, lastPointer.Y);
    }

    /// <summary>True when the key that is being handled came from a field, a menu or another control and not from the view itself (app.js decides: rtm.keyAside).</summary>
    private async Task<bool> KeyAside()
    {
        try { return await Js.InvokeAsync<bool>("rtm.keyAside"); }
        catch (JSException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private void CloseOpenMenu()
    {
        if (openMenu is null) return;
        openMenu = null;
        InvokeAsync(StateHasChanged);
    }

    /// <summary>"Open in new pane": the item's page in a new pane right of the tracked one; an item of another project makes it the active one first, as a click that opens it does.</summary>
    private void OpenInPane(string root, int id)
    {
        Project p = ProjectOf(root);
        if (!IsActive(p)) Workspace.Open(p.Root);
        if (Pane is { } here) Popups.Panes.Activate(here);   // the new pane goes right of the pane the click was in
        Popups.Panes.OpenItemFromBrowser($"item/{id}", Saved(root), root);   // #wi289 1.2: Esc on the item turns that pane into the list
    }

    /// <summary>"Open in new window": the item's page alone in a separate window of this app (the one "Separate window" on the item page opens).</summary>
    private void OpenInWindow(string root, int id)
    {
        if (Provider.GetService(typeof(WindowLauncher)) is not WindowLauncher launch) { Popups.Toast("This window can't open another one.", ToastKind.Warning); return; }
        (bool ok, string message) = launch(root, id);
        if (!ok) Popups.Toast(message, ToastKind.Warning);
    }

    /// <summary>A plain click on a list pill (or its picker) is the pill's: it must not select the row, or let go of the selected one, on its way up.</summary>
    private void PillPressed() => itemClicked = true;

    /// <summary>A plain click anywhere on a list row: the pills took theirs (PillPressed), the rest of the row is the item's.</summary>
    private void RowItemClick(Project p, int id, MouseEventArgs e)
    {
        if (itemClicked) return;
        ItemClick(p, id, e);
    }

    private (string Root, int Id)? cachedFor;
    private HashSet<int> waitingOnIt = [], itWaitsOn = [];

    /// <summary>The look of an item while one is examined: ex-on (yellow shadow), ex-waits (red: it waits on the examined item), ex-needs (blue: the examined item waits on it).</summary>
    private string? ExamineClass(Project p, int id)
    {
        if (Popups.Examined is not (string root, int examined) || root != p.Root) return null;
        if (cachedFor != Popups.Examined)
        {
            cachedFor = Popups.Examined;
            WorkItem? item = p.Items.FirstOrDefault(i => i.Id == examined);
            itWaitsOn = [.. item?.DependsOn ?? []];
            waitingOnIt = [.. p.Items.Where(i => i.DependsOn?.Contains(examined) == true).Select(i => i.Id)];
        }
        return id == examined ? "ex-on" : waitingOnIt.Contains(id) ? "ex-waits" : itWaitsOn.Contains(id) ? "ex-needs" : null;
    }

    private string? ExamineOf(string root, int id) => ExamineClass(ProjectOf(root), id);
    private void OnExamineChanged() { cachedFor = null; InvokeAsync(StateHasChanged); }
    private void OnLocation(object? sender, Microsoft.AspNetCore.Components.Routing.LocationChangedEventArgs e) => Popups.Examine(null);   // navigating away lets go

    /// <summary>The agent chip on a card or row: the user has looked, so the item and its agent subtasks stop being flagged.</summary>
    private async Task ReviewItem(Project p, WorkItem it)
    {
        await Workspace.Writer(p.Root).Do("MarkReviewed", () =>   // the project's writer, on the pool: each write takes the folder's lock (#wi247 1.39)
        {
            if (it.AgentUnreviewed) WorkItemsApi.MarkReviewed(it.Id);
            foreach (Subtask s in it.Subtasks.Where(s => s.Agent is not null)) WorkItemsApi.MarkSubtaskReviewed(it.Id, s.Number);
            return (true, "");
        });
        Workspace.Notify();
        Popups.Saved();
    }

    private void ToggleSelect(Project p, WorkItem it)
    {
        selectedProjects.Clear();
        selectedRows.Clear();
        selectedColumns.Clear();
        Toggle(selected, (p.Root, it.Id));
        if (selected.Contains((p.Root, it.Id))) keyAnchor = keyLead = (p.Root, it.Id);   // an item added by hand anchors the next Shift+arrows, as in a file manager
    }

    private void SelectAll(Project p, BoardColumn col) => selected.UnionWith(col.Items.Select(i => (p.Root, i.Id)));

    /// <summary>The shared header's "select all": the column in every project.</summary>
    private void SelectAllProjects(string columnKey)
    {
        foreach (Project p in projects)
            if (p.Sections[0].Columns.FirstOrDefault(c => c.Key == columnKey) is BoardColumn col) SelectAll(p, col);
    }

    /// <summary>False when the user backs out of archiving or the change fails.</summary>
    private async Task<bool> SetStatus(Project p, WorkItem it, string status)
    {
        if (status == "Completed" && !it.Archived)
        {
            if (!await Popups.Confirm("Complete and archive?",
                $"#wi{it.Id} {it.Title} will be archived with the OpenSpec CLI and its delta specs merged into openspec/specs. This can't be undone from the board.",
                yes: "Archive")) return false;
            return await RunBusy($"Archiving #wi{it.Id} with the OpenSpec CLI…", () => WorkItemsApi.SetStatus(it.Id, status), Wi(it), root: p.Root);
        }
        // A pill (not a drop, which shows its own move in Land) shows the new status before the write; the write and the refresh run on the thread pool.
        return await Write(p.Root, () => WorkItemsApi.SetStatus(it.Id, status),
            status != it.Status ? () => ShowItems(p, [it with { Status = status, Modified = Ui.Now(Time) }]) : null, Wi(it));
    }

    private static string Wi(WorkItem it) => "#wi" + it.Id;

    /// <summary>The list's label pill: the new value is shown first, the write follows on the thread pool.</summary>
    private Task<bool> SetLabel(Project p, WorkItem it, string label) => RunInBackground(() => WorkItemsApi.SetLabel(it.Id, label),
        (it.Label ?? "") != label ? () => ShowItems(p, [it with { Label = label == "" ? null : label, Modified = Ui.Now(Time) }]) : null, Wi(it), root: p.Root);

    /// <summary>The list's priority pill, as <see cref="SetLabel"/>.</summary>
    private Task<bool> SetPriority(Project p, WorkItem it, string priority) => RunInBackground(() => WorkItemsApi.SetPriority(it.Id, priority),
        priority != it.Priority ? () => ShowItems(p, [it with { Priority = priority, Modified = Ui.Now(Time) }]) : null, Wi(it), root: p.Root);

    /// <summary>Puts the items into what the page read and draws, before the write that makes them so; <see cref="Load"/> finds them written, or shows what is there.</summary>
    private void ShowItems(Project p, IReadOnlyList<WorkItem> items)
    {
        foreach (WorkItem i in items) shown[(p.Root, i.Id)] = i;
        reads = [.. reads.Select(r => r.Root != p.Root ? r : r with { Items = [.. r.Items.Select(i => items.FirstOrDefault(x => x.Id == i.Id) ?? i)] })];
        Reproject();
    }

    /// <summary>One write of the page, in the project's board writer (<paramref name="root"/>): on the thread pool, one at a time. A write inside a drop notes the store version it produced, to tell what moved the store after it from itself.</summary>
    private async Task<bool> Write(string root, Func<(bool Success, string Message)> command, Action? show = null, string? target = null, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(command))] string? what = null, [System.Runtime.CompilerServices.CallerMemberName] string? member = null)
    {
        if (landing == 0) return await RunInBackground(command, show, target, what, member, root);
        (bool ok, string message) = await Workspace.Writer(root).Do(ActionOf(what, member) ?? "command", command, () => { landedAt = OpenSpecStore.OpenSpecStoreApi.TotalVersion; NoteOwnWrite(); });
        if (ok) { LogAction(ActionOf(what, member), target); Popups.Saved(); } else Popups.Toast(message, ToastKind.Warning);
        return ok;
    }

    // The drag script in wwwroot/js/app.js delivers every drop to what sits right after the gap it opened:
    // a card, a column, or the lane / column / row itself when the gap is at the end.

    private void StartColumnDrag(IReadOnlyList<string> siblings, string key)
    {
        dragging = null;
        draggingColumn = (siblings, [key]);
    }

    /// <summary>A list group header drag (the script lifts only a selected one): it carries every selected group of its siblings, in their order; a header that is not selected drags nothing.</summary>
    private void StartGroupDrag(string key)
    {
        dragging = null;
        draggingRow = null;
        draggingColumn = null;
        if (key == BoardModel.Unassigned || !selectedColumns.Contains(key)) return;
        if (projects.SelectMany(p => p.Sections).Select(s => s.Columns.Select(c => c.Key).Where(k => k != BoardModel.Unassigned).ToList()).FirstOrDefault(k => k.Contains(key)) is { } keys)
            draggingColumn = ([.. keys.Select(k => BoardModel.ColumnKey(Opt, k))], [.. keys.Where(selectedColumns.Contains).Select(k => BoardModel.ColumnKey(Opt, k))]);
    }

    /// <summary>A list subgroup header drag: the selected subgroups of its siblings move together, as the board's swimlane headers do; one that is not selected drags nothing.</summary>
    private void StartSubgroupDrag(string value)
    {
        string key = BoardModel.RowKey(Opt.Swimlane, value);
        dragging = null;
        draggingColumn = null;
        draggingRow = null;
        if (selectedRows.Contains(key) && projects.SelectMany(p => p.Sections).Select(RowKeys).FirstOrDefault(r => r.Contains(key)) is { } siblings) StartRowDrag(siblings, key);
    }

    /// <summary>The script drops a group header after the last of its siblings on the table itself.</summary>
    private void DropGroupAtEnd()
    {
        if (draggingColumn is (IReadOnlyList<string> siblings, _)) DropColumn(siblings, null);
        else DropRow(null);
    }

    private Task DropOnSubgroup(Project p, BoardColumn column, string value)
    {
        if (draggingRow is null) return Drop(p, column, value);
        DropRow(BoardModel.RowKey(Opt.Swimlane, value));
        return Task.CompletedTask;
    }

    /// <summary>A card drag carries the whole selection of its project when the dragged card is part of it (as in a file manager).</summary>
    private void StartCardDrag(Project p, WorkItem it, string from, string? fromRow)
    {
        draggingColumn = null;
        dragging = (p, selected.Contains((p.Root, it.Id)) && selected.Count(s => s.Root == p.Root) > 1
            ? p.Sections.SelectMany(s => BoardModel.Swimlanes(s).SelectMany(r => r.Columns.Select(c => (Row: s.Rows is null ? null : r.Key, Column: c)))   // board order, row by row
                    .SelectMany(rc => rc.Column.Items.Select(i => (Item: i, From: rc.Column.Key, rc.Row))))
                .Where(t => selected.Contains((p.Root, t.Item.Id)))
                .GroupBy(t => t.Item.Id)   // an item in several columns or rows (features, people) leaves the one dragged from
                .Select(g => g.FirstOrDefault(t => t.From == from && t.Row == fromRow, g.First()))
                .ToList()
            : [(it, from, fromRow)]);
    }

    /// <summary>A header dropped in front of a column in its own row (<paramref name="before"/>), or at the row's end (null).</summary>
    private void DropColumn(IReadOnlyList<string> row, string? before)
    {
        if (draggingColumn is not (IReadOnlyList<string> siblings, IReadOnlyList<string> moving)) return;
        draggingColumn = null;
        if (moving.All(row.Contains) && (before is null || !moving.Contains(before))) Set(BoardModel.Insert(O, siblings, moving, before));
    }

    // swim: the swimlane value of the cell a card is dropped in (null without swimlanes); the card takes it, as well as the column's value
    private Task Drop(Project p, BoardColumn col, string? swim) => DropBefore(p, col, null, swim);

    private async Task DropBefore(Project p, BoardColumn col, WorkItem? before, string? swim)
    {
        if (draggingColumn is (IReadOnlyList<string> siblings, _)) { DropColumn(siblings, BoardModel.ColumnKey(Opt, col.Key)); return; }
        if (dragging is not { } moving) return;
        dragging = null;
        if (moving.From.Root != p.Root)   // a change folder lives in one repository
        {
            Popups.Toast("A work item stays in its repository — drag it within its own project", ToastKind.Info);
            return;
        }
        await Land(p, moving.Cards, col, before?.Id, swim);
    }

    /// <summary>Moves cards into a column, then places the ones that made it at the gap (in front of <paramref name="before"/>, or last).</summary>
    private async Task<int> Land(Project p, IEnumerable<(WorkItem Item, string From, string? FromRow)> moving, BoardColumn col, int? before, string? swim = null, IReadOnlyList<int>? shownColumn = null)
    {
        List<(WorkItem Item, string From, string? FromRow)> cards = [.. moving];
        List<int> column = [.. shownColumn ?? [.. col.Items.Select(i => i.Id)]];   // the column as shown: a header sort of the list is not the board's order
        BoardOptions was = O;
        int landedCount = 0;   // how many cards made it, for a caller that undoes what it did ahead when none did
        landing++;
        landedAt = null;
        try
        {
            // The move is shown before it is written: the cards take the field values of the target cell in memory, the page draws, and then the writes run on the thread pool.
            // ponytail: a part of the drop the page can't show ahead (a status the user is asked to pick, Completed which archives, a due period) makes the whole drop write first.
            List<WorkItem>? ahead = Projected(p, cards, col, swim);
            if (ahead is { Count: > 0 })
            {
                Remember(BoardModel.PlaceCards(was, column, [.. cards.Select(c => c.Item.Id)], before));
                ShowItems(p, ahead);
                StateHasChanged();   // the writes below run on the thread pool: this frame goes out while they do
            }
            List<int> landed = [];
            foreach ((WorkItem it, string from, string? fromRow) in cards)
                if (await MoveInto(p, it, from, fromRow, col, swim)) landed.Add(it.Id);
            landedCount = landed.Count;
            // ponytail: "my order" keys cards by number, so two projects' same-numbered cards share a place; per-project keys if that shows
            if (ahead is not { Count: > 0 }) { if (landed.Count > 0) Remember(BoardModel.PlaceCards(O, column, landed, before)); }
            else if (landed.Count < cards.Count) { shown.Clear(); Remember(landed.Count > 0 ? BoardModel.PlaceCards(was, column, landed, before) : was); }   // a card did not make it: what was shown is put right by the read below
            Load();   // the one read of the drop: it finds what was shown written, or shows what is there
        }
        finally { landing--; }
        // The page held every change back while the drop ran; one that moved the store after the drop's last write (not its own) is read now.
        if (landedAt is long own && OpenSpecStore.OpenSpecStoreApi.TotalVersion != own) base.OnWorkspaceChanged();
        return landedCount;
    }

    private long? landedAt;   // the store version the last write of the running drop produced

    /// <summary>The cards as the drop leaves them, to show before it is written; null when a part of it can't be shown ahead.</summary>
    private List<WorkItem>? Projected(Project p, List<(WorkItem Item, string From, string? FromRow)> cards, BoardColumn col, string? swim)
    {
        DateTime now = Ui.Now(Time);
        List<WorkItem> moved = [];
        foreach ((WorkItem it, string from, string? fromRow) in cards)
        {
            WorkItem next = it;
            foreach ((string field, string was, string value) in Steps(it, from, fromRow, col, swim))
                if (Show(p, next, field, was, value) is { } changed) next = changed; else return null;
            if (!ReferenceEquals(next, it)) moved.Add(next with { Modified = now });
        }
        return moved;
    }

    /// <summary>The item with a field changed as <see cref="SetField"/> will write it, or null when that is not known before the write.</summary>
    private WorkItem? Show(Project p, WorkItem it, string field, string from, string value) => field switch
    {
        "status" => !it.Archived && BoardModel.StatusesFor(O, p.Statuses, value) is [string only] && only != "Completed" ? it with { Status = only } : null,
        "feature" => it with { Features = value == BoardModel.Unassigned ? [] : [new FeatureLink(value, false)] },
        "label" => it with { Label = value == BoardModel.Unassigned ? null : value },
        "contributor" => it with { Contributors = [.. it.Contributors.Where(x => x != from).Append(value).Where(x => x != BoardModel.Unassigned).Distinct()] },
        "priority" => it with { Priority = value },
        _ => null,
    };

    /// <summary>The ids of a cell in the order they are shown: the list's grid may sort or filter them (rows it hides go last), the board shows them as they are.</summary>
    private List<int> ShownIds(Project p, BoardCell cell)
    {
        List<int> ids = [.. cell.Items.Items.Select(i => i.Id)];
        if (View != "list" || grid?.View is not { } view) return ids;
        Dictionary<int, int> at = [];
        foreach (GridRow r in view) if (r.Item is not null && r.Root == p.Root) at.TryAdd(r.Item.Id, at.Count);
        return [.. ids.OrderBy(id => at.GetValueOrDefault(id, int.MaxValue))];
    }

    private bool GridSorted => gridSettings?.Columns?.Any(c => c.SortOrder is not null) == true;

    /// <summary>A column sort of the list's grid would hide the order the arrow keys just made, so arranging by hand drops it (the grid takes the settings back with no sort).</summary>
    private void DropGridSort()
    {
        if (!GridSorted) return;
        DataGridSettings fresh = System.Text.Json.JsonSerializer.Deserialize<DataGridSettings>(System.Text.Json.JsonSerializer.Serialize(gridSettings))!;
        foreach (DataGridColumnSettings c in fresh.Columns!) { c.SortOrder = null; c.SortIndex = null; }
        SaveGridSettings(fresh);
    }

    /// <summary>
    /// The keys of the board, the list and the calendar (#wi290), one rule for all three: the arrows move the selection to the neighbouring item (several selected collapse to the
    /// outermost in the direction), Shift+arrows extend it, Alt+Shift+arrows move the selected items (the board up / down / sideways, the list up / down, the calendar up / down and
    /// sideways along its timeline), Enter opens the menu of the one selected item. See <see cref="BoardModel.KeySelect"/> and <see cref="MoveSelected"/>.
    /// </summary>
    private async Task KeyDown(KeyboardEventArgs e)
    {
        int dir = e.Key switch { "ArrowUp" => -1, "ArrowDown" => 1, "ArrowLeft" => -2, "ArrowRight" => 2, _ => 0 };
        if ((dir == 0 && e.Key != "Enter") || e.CtrlKey || e.MetaKey || await KeyAside()) return;   // typing in a field, a picker's filter or a menu keeps its keys
        if (e.Key == "Enter")
        {
            if (!e.AltKey && selected.Count == 1 && selected.First() is (string root, int id)) await OpenMenuOf(root, id);
            return;
        }
        bool move = e.AltKey && e.ShiftKey;
        if (e.AltKey && !move) return;   // Alt+arrow is the browser's Back / Forward
        if (move) await MoveSelected(dir);
        else SelectByKey(dir, e.ShiftKey);
    }

    /// <summary>
    /// An arrow key moves the selection (<paramref name="extend"/>: adds the neighbour to it) by <see cref="BoardModel.KeySelect"/>, over the cells as the view shows them
    /// (not a folded column's). Up and down in the list and the calendar, up / down / left / right on the board; the calendar's left and right are its timeline's.
    /// </summary>
    private void SelectByKey(int dir, bool extend)
    {
        if (selected.Count == 0 || O.Unit == "subtasks" || (View != "board" && Math.Abs(dir) != 1)) return;
        Project? p = projects.FirstOrDefault(x => selected.All(s => s.Root == x.Root));
        if (p is null) return;
        bool board = View == "board", rowGroups = View == "calendar" && p.Sections.Any(s => s.Rows is not null);
        IReadOnlyList<int> Shown(BoardCell c) => Shut(c.Items) is null ? ShownIds(p, c) : [];
        IReadOnlyList<int> ids;
        int? anchor, lead;
        if (extend)   // anchored, as file managers do: the active end moves, going back toward the anchor shrinks the selection
            (ids, anchor, lead) = BoardModel.KeyExtend(p.Sections, board, rowGroups, Shown, [.. selected.Select(s => s.Id)],
                keyAnchor?.Root == p.Root ? keyAnchor?.Id : null, keyLead?.Root == p.Root ? keyLead?.Id : null, dir);
        else
        {
            ids = BoardModel.KeySelect(p.Sections, board, rowGroups, Shown, [.. selected.Select(s => s.Id)], dir, false);
            anchor = lead = ids.Count == 1 ? ids[0] : null;
        }
        if (ids.Count == 0) return;
        keyAnchor = anchor is int a ? (p.Root, a) : null;
        keyLead = lead is int to ? (p.Root, to) : null;
        selectedProjects.Clear();
        selectedRows.Clear();
        selectedColumns.Clear();
        selected.Clear();
        selected.UnionWith(ids.Select(id => (p.Root, id)));
        if (ids.Count == 1 && Popups.MenuExpanded) Popups.Examine((p.Root, ids[0]));
    }

    /// <summary>
    /// Alt+Shift+arrows move what is selected: project headings, rows or columns of the list or board, else the cards or rows in the cell they are in (a column's items in one row; the column
    /// itself without rows): up/down a step, and at the cell's edge into the neighbouring cell (<see cref="BoardModel.EdgeMove"/>); left/right into the neighbouring column's cell at the same
    /// height on the board, and along the timeline by one grid division of the calendar's resolution in the calendar. The list moves up and down only.
    /// </summary>
    private async Task MoveSelected(int dir)
    {
        if (selectedProjects.Count > 0 && Math.Abs(dir) == 1) { Workspace.MoveTabs(selectedProjects, dir); return; }   // projects first: their headings are what is selected
        if (selectedRows.Count > 0 && Math.Abs(dir) == 1) { MoveRows(dir); return; }   // then rows
        if (selectedColumns.Count > 0 && Math.Abs(dir) == (View == "list" ? 1 : 2)) { MoveColumns(Math.Sign(dir)); return; }   // then the columns: the list's groups with up / down, the board's with left / right
        if (dir == 0 || selected.Count == 0 || O.Unit == "subtasks") return;
        if (View == "list" && Math.Abs(dir) != 1) return;   // the list moves up and down only
        Project? p = projects.FirstOrDefault(x => selected.All(s => s.Root == x.Root));
        if (View == "calendar" && Math.Abs(dir) == 2) { if (p is not null) await ShiftDates(p, Math.Sign(dir)); return; }   // sideways on the calendar is along its timeline
        List<int> picked = [.. selected.Select(s => s.Id)];
        IReadOnlyList<BoardCell> cells = p?.Sections.SelectMany(BoardModel.Cells).ToList() ?? [];
        if (p is null || BoardModel.CellOf(cells, picked) is not { } at) { Popups.Toast("Select cards in one column to move them with the arrow keys", ToastKind.Info); return; }
        List<int> ids = ShownIds(p, at);
        bool Picked(int id) => selected.Contains((p.Root, id));
        IEnumerable<(WorkItem, string, string?)> Moving() => at.Items.Items.Where(i => Picked(i.Id)).Select(i => (i, at.Items.Key, at.Swim));
        if (Math.Abs(dir) == 1)
        {
            // The keys work on what is shown. The target is worked out first from the shown order; a press that moves nothing changes nothing (no sort dropped, nothing saved).
            // the calendar is read down like the list (its groups are the columns); with rows its groups are the rows and its sub-groups the columns, the walk runs the other way round (#wi256 1.2)
            ArrowMove? edge = BoardModel.EdgeMove(cells, at, picked, dir, View is "list" or "calendar", c => ShownIds(p, c), rowGroups: View == "calendar" && at.Swim is not null);   // at the cell's edge the cards move on, as a drop there
            if (edge is null && ReferenceEquals(BoardModel.Step(O, ids, ids.Where(Picked).ToList(), dir), O)) return;
            // A card the write is sure to refuse (an archived one can't change status) makes the press a no-op, decided before anything is touched.
            if (edge is not null && Moving().Any(m => m.Item1.Archived && Steps(m.Item1, m.Item2, m.Item3, edge.Target.Items, edge.Target.Swim).Any(s => s.Field == "status"))) return;
            BoardOptions priorOptions = O;
            DataGridSettings? priorGrid = gridSettings;
            // A real move: "my order" starts from the whole shown order (every group, not only the one pressed in), the header sort goes, and the one step is made on top of that, so the moved row is the only change.
            if (O.SortBy != "manual" || GridSorted) Remember(BoardModel.SeedOrder(O, cells.Select(c => ShownIds(p, c))));
            DropGridSort();
            if (edge is not null)
            {
                if (await Land(p, Moving(), edge.Target.Items, edge.Before, edge.Target.Swim, ShownIds(p, edge.Target)) == 0)   // nothing moved (a refusal only the write could tell): the options and the header sort come back
                {
                    Remember(priorOptions);
                    if (priorGrid is not null && !ReferenceEquals(gridSettings, priorGrid)) SaveGridSettings(priorGrid);
                    Reproject();
                }
            }
            else Set(BoardModel.Step(O, ids, ids.Where(Picked).ToList(), dir));
            return;
        }

        if (BoardModel.CellBeside(cells, at, Math.Sign(dir)) is not { } target) return;
        int row = ids.FindIndex(Picked);
        await Land(p, Moving(), target.Items, row < target.Items.Items.Count ? target.Items.Items[row].Id : null, target.Swim);
    }

    /// <summary>
    /// Alt+Shift+Left / Right on the calendar: each selected item's dates move one grid division of the calendar's resolution (<paramref name="dir"/> -1 back, 1 on): a day, a week,
    /// a fortnight, a month or a year, as many days as the start (or the due date alone) moves, so the item keeps its length. An item with no dates stays where it is.
    /// </summary>
    private async Task ShiftDates(Project p, int dir)
    {
        string scale = RoadmapModel.ScaleOf(O.CalendarScale);
        foreach (WorkItem it in p.Items.Where(i => selected.Contains((p.Root, i.Id))).ToList())
        {
            if ((it.Started ?? it.Due) is not DateOnly first) continue;
            if (RoadmapModel.Dragged(it, "move", RoadmapModel.Step(first, scale, dir).DayNumber - first.DayNumber) is not { } to) continue;
            await CalendarDates((p.Root, it.Id, to.Started, to.Due));
        }
    }

    /// <summary>
    /// Sets the field the column stands for and, when dropped in a row's cell, the field the row stands for, both through <see cref="SetField"/>;
    /// false when the card can't move to the column.
    /// </summary>
    private async Task<bool> MoveInto(Project p, WorkItem it, string from, string? fromRow, BoardColumn col, string? swim)
    {
        foreach ((string field, string was, string value) in Steps(it, from, fromRow, col, swim))
            if (!await SetField(p, it, field, was, value) && from != col.Key && field == Opt.GroupBy) return false;   // the row's value is set only when the column's was
        return true;
    }

    /// <summary>The field changes a drop makes to a card: the column's value, and when dropped into another row the row's value too.</summary>
    private IEnumerable<(string Field, string From, string Value)> Steps(WorkItem it, string from, string? fromRow, BoardColumn col, string? swim)
    {
        if (from != col.Key) yield return (Opt.GroupBy, from, col.Key);
        string toValue = swim == BoardModel.NoRow ? BoardModel.Unassigned : swim ?? "";
        if (swim is not null && swim != fromRow && !HasValue(it, Opt.Swimlane, toValue))
            yield return (Opt.Swimlane, fromRow is null or BoardModel.NoRow ? BoardModel.Unassigned : fromRow, toValue);
    }

    /// <summary>Whether a work item already has a value of a field (<see cref="BoardModel.Unassigned"/>: none).</summary>
    private static bool HasValue(WorkItem it, string field, string value) => field switch
    {
        "feature" => value == BoardModel.Unassigned ? it.Features.Count == 0 : it.Features.Any(f => f.Path == value),
        "label" => (it.Label ?? "") == value,
        "contributor" => value == BoardModel.Unassigned ? it.Contributors.Count == 0 : it.Contributors.Contains(value),
        "priority" => (it.Priority == "high") == (value == "high"),
        "status" => it.Status == value,
        _ => false,
    };

    /// <summary>
    /// Makes a work item take a value of a field, leaving <paramref name="from"/> (a contributor drop replaces the person it came from).
    /// Status, feature, label, contributor and priority can be set; the due and start periods can't (a period is not a date), so a drop
    /// into another period tells the user and changes nothing. False when the change did not happen.
    /// </summary>
    private async Task<bool> SetField(Project p, WorkItem it, string field, string from, string value)
    {
        switch (field)
        {
            case "feature": return await Write(p.Root, () => WorkItemsApi.MoveFeature(it.Id, value == BoardModel.Unassigned ? null : value), target: Wi(it));
            case "label": return await Write(p.Root, () => WorkItemsApi.SetLabel(it.Id, value == BoardModel.Unassigned ? null : value), target: Wi(it));
            case "contributor": return await Write(p.Root, () => WorkItemsApi.SetContributors(it.Id, it.Contributors.Where(x => x != from).Append(value).Where(x => x != BoardModel.Unassigned)), target: Wi(it));
            case "priority": return await Write(p.Root, () => WorkItemsApi.SetPriority(it.Id, value), target: Wi(it));
            case "due" or "started":
                Popups.Toast("A due or start period can't be set by dropping; change the date on the work item", ToastKind.Info);
                return false;
            default:
                string? status = await StatusIn(p, value);
                return status is not null && await SetStatus(p, it, status);
        }
    }

    /// <summary>
    /// The status a status column stands for in a project: its own name, or for a merged column the one of the merge's statuses the project has (asked when it has
    /// several). Null, with a message, when the project has none, or when the user backs out. Without a project (the open one) the column's name.
    /// </summary>
    private async Task<string?> StatusIn(Project? p, string columnKey)
    {
        if (p is null) return columnKey;
        IReadOnlyList<string> options = BoardModel.StatusesFor(O, p.Statuses, columnKey);
        if (options.Count == 1) return options[0];
        if (options.Count == 0)
        {
            if (BoardModel.MergeOf(O, columnKey) is not null) { Popups.Toast($"{p.Name} has no status of \"{columnKey}\"", ToastKind.Info); return null; }
            // statuses are per project: the column is another project's, so the move asks to add it to this one
            if (!await Popups.Confirm($"Add {columnKey} to {p.Name}?", $"{p.Name} has no \"{columnKey}\" status. It is added to its openspec/config.yaml, then the work item moves there.", yes: "Add")) return null;
            (bool ok, string message) = await Workspace.Writer(p.Root).Do("AddStatus", () => WorkItemsApi.AddStatus(columnKey, beforeCompleted: true));
            if (!ok) { Popups.Toast(message, ToastKind.Warning); return null; }
            LogAction("AddStatus", columnKey);
            return columnKey;
        }
        return await Popups.Choose($"Which status in {p.Name}?", $"{p.Name} has {options.Count} of the merged statuses.", [.. options.Select(s => (s, s))]);
    }

    /// <summary>In a project's column, or (the shared header row) in the project the user picks.</summary>
    private async Task NewItem(Project? p, string? columnKey)
    {
        if (p is null && Multi)
        {
            if (await Workspace.PickProject("New work item in…") is not string root) return;
            p = ProjectOf(root);
        }
        string status = "Backlog";
        if (Opt.GroupBy == "status" && columnKey is not null)
        {
            if (await StatusIn(p, columnKey) is not string chosen) return;
            status = chosen;
        }
        string[]? feature = Opt.GroupBy == "feature" && !string.IsNullOrEmpty(columnKey) ? [columnKey] : null;
        string[]? who = Opt.GroupBy == "contributor" && !string.IsNullOrEmpty(columnKey) ? [columnKey] : null;
        (bool ok, string message, int id) = await Workspace.CreateItem(status, feature, who, p?.Root);
        if (!ok) { Popups.Toast(message, ToastKind.Warning); return; }
        LogAction("CreateItem", $"#wi{id}");
        Popups.Toast($"Created #wi{id}", ToastKind.Success);
        Popups.JustCreated = id;   // its page: Tab from the title goes into the description
        if (p is not null) OpenItem(p, id); else Nav.NavigateTo($"item/{id}");
    }

    /// <summary>"New milestone on a day" from a sprint line of the calendar (#wi274): a new work item in that project, due that day and marked as a milestone, opened for its title as a new item is.</summary>
    private async Task NewMilestone((string Root, DateOnly Day) at)
    {
        Project p = ProjectOf(at.Root);
        (bool ok, string message, int id) = await Workspace.CreateItem(project: at.Root, milestoneOn: at.Day);
        if (!ok) { Popups.Toast(message, ToastKind.Warning); return; }
        LogAction("CreateMilestone", $"#wi{id} {at.Day:yyyy-MM-dd}");
        Popups.Toast($"Created milestone #wi{id}", ToastKind.Success);
        Popups.JustCreated = id;   // its page: Tab from the title goes into the description
        OpenItem(p, id);
    }

    /// <summary>"Make milestone on a day" after a bar's end was let go on a sprint line (#wi274 1.14): the item is marked a milestone, due that day (the drop wrote it already; written again only when it is not).</summary>
    private Task MakeMilestone((string Root, int Id, DateOnly Day) at)
    {
        Project p = ProjectOf(at.Root);
        WorkItem it = p.Items.First(i => i.Id == at.Id);
        return RunInBackground(() =>
        {
            (bool ok, string message) = it.Due == at.Day ? (true, "") : WorkItemsApi.SetDue(it.Id, at.Day);
            return ok ? WorkItemsApi.SetMilestone(it.Id, true) : (ok, message);
        }, () => ShowItems(p, [it with { Milestone = true, Due = at.Day, Modified = Ui.Now(Time) }]), Wi(it), root: p.Root);
    }

    private int Linked(Project p, string path) => Workspace.In(p.Root, () => ItemsCache.All(includeHidden: true).Count(i => !i.Archived && i.Features.Any(f => f.Path == path)));

    private static string Moving(int n) => n switch
    {
        0 => "Nothing is linked to it.",
        1 => "Its 1 work item moves to Unassigned.",
        _ => $"Its {n} work items move to Unassigned.",
    };

    private async Task DeleteFeature(Project p, Feature f)
    {
        string where = f.Custom ? "It is removed from openspec/config.yaml." : $"Its spec folder openspec/specs/{f.Path} is deleted (git can bring it back).";
        IReadOnlyList<int> owners = await Ui.RunOn(Ui.BackgroundOf(Provider), () => Workspace.In(p.Root, () => WorkItemsApi.FeatureSpecOwners(f.Path)));   // on the pool: it lists every open item's specs folder (#wi254 C3)
        string specs = owners.Count switch
        {
            0 => "",
            1 => $" #wi{owners[0]} still describes it in its specs; that spec file is deleted too.",
            _ => $" {string.Join(", ", owners.Take(owners.Count - 1).Select(i => $"#wi{i}"))} and #wi{owners[^1]} still describe it in their specs; those spec files are deleted too.",
        };
        if (!await Popups.Confirm($"Delete {f.Name}?", $"{Moving(Linked(p, f.Path))} {where}{specs}", yes: "Delete")) return;
        await RunInBackground(() => WorkItemsApi.DeleteFeature(f.Path), root: p.Root);
    }

    /// <summary>Whether a status column or group has a status of its own to rename or delete: for a project, that project's; null (the shared header row of several projects) any open project's.</summary>
    private bool OwnsStatus(Project? p, string status) =>
        p is null ? projects.Any(x => BoardModel.CanDeleteStatus(Opt, x.Statuses, status)) : BoardModel.CanDeleteStatus(Opt, p.Statuses, status);

    /// <summary><paramref name="p"/>, or, when null (the shared header row), the one project that has the status, or the one the user picks of several; null when there is none or the user backs out.</summary>
    private async Task<Project?> OwnerOf(Project? p, string status, string title)
    {
        if (p is not null) return p;
        List<Project> owners = [.. projects.Where(x => BoardModel.CanDeleteStatus(Opt, x.Statuses, status))];
        if (owners.Count == 0) return null;
        if (owners.Count == 1) return owners[0];
        return await Popups.Choose(title, "", [.. owners.Select(x => (x.Root, x.Name))]) is string root ? ProjectOf(root) : null;
    }

    /// <summary>Deletes a status where it is seen, with the confirm Settings uses. <paramref name="p"/> is the project the column or group belongs to; null (the shared header row of several projects) asks which of the projects that have it.</summary>
    private async Task DeleteStatus(Project? p, string status)
    {
        if (await OwnerOf(p, status, $"Remove {status} from…") is not Project target) return;
        int n = Workspace.In(target.Root, () => ItemsCache.Snapshot().Items.Count(w => w.Status == status));   // the published board: no pass on the window's thread (#wi254 C3)
        string first = target.Statuses.First(s => s != status && s != "Completed");
        if (!await Popups.ConfirmRemoveStatus(status, n, first)) return;
        await RunInBackground(() => WorkItemsApi.RemoveStatus(status), root: target.Root);
    }

    /// <summary>
    /// Renames a status where it is seen: its items, the project's list and, unless another open project still has the old name, the board's saved columns (hidden, merged, ordered) follow.
    /// When other open projects have the status too, "All projects" renames it in every one of them (#wi242); a project that cannot take the name (it has it already) is told, the others are renamed.
    /// </summary>
    private async Task RenameStatus(Project? p, string status)
    {
        List<Project> owners = [.. projects.Where(x => BoardModel.CanDeleteStatus(Opt, x.Statuses, status))];
        List<Project> targets;
        if (p is null && owners.Count == 0) return;
        if (p is null && owners.Count == 1) targets = owners;
        else if (p is null || owners.Any(x => x.Root != p.Root))
        {
            List<(string, string)> choices = [.. (p is null ? owners : [p]).Select(x => (x.Root, x.Name)), (AllProjects, "All projects")];
            if (await Popups.Choose($"Rename {status} in…", "", choices) is not string pick) return;
            targets = pick == AllProjects ? owners : [ProjectOf(pick)];
        }
        else targets = [p];
        if (await Popups.Prompt($"Rename {status}", status, "Rename", status) is not string typed || typed.Trim() == status) return;
        string name = typed.Trim();
        List<string> refused = [], done = [];
        foreach (Project t in targets)
        {
            (bool ok, string message) = await Workspace.Writer(t.Root).Do("RenameStatus", () => WorkItemsApi.RenameStatus(status, name));
            if (ok) { Workspace.Notify(); LogAction("RenameStatus", $"{status} -> {name}"); done.Add(t.Root); }
            else refused.Add(targets.Count > 1 ? $"{t.Name}: {message}" : message);
        }
        if (done.Count > 0) Popups.Saved();
        if (refused.Count > 0) Popups.Toast(string.Join(" ", refused), ToastKind.Warning);
        if (done.Count > 0 && !projects.Any(x => !done.Contains(x.Root) && x.Statuses.Contains(status))) Set(BoardModel.RenameStatus(O, status, name));
    }

    private async Task RenameFeature(Project p, Feature f)
    {
        if (await Popups.Prompt($"Rename {f.Name}", f.Name, "Rename", f.Name) is not string name || name.Trim() == f.Name) return;
        string? newPath = null;
        if (!await RunInBackground(() => { (bool renamed, string why, newPath) = WorkItemsApi.RenameFeature(f.Path, name); return (renamed, why); }, what: "WorkItemsApi.RenameFeature(", root: p.Root) || newPath is null) return;
        string oldKey = BoardModel.FeatureKey(f.Path), newKey = BoardModel.FeatureKey(newPath);   // the column keeps its place and its hidden state
        Set(O with { Order = O.Order?.Select(k => k == oldKey ? newKey : k).ToList(), Hidden = O.Hidden?.Select(k => k == oldKey ? newKey : k).ToList(), Collapsed = O.Collapsed?.Select(k => k == oldKey ? newKey : k).ToList() });
    }

    private Task<string?> Ask(string title, string placeholder, string action) => Popups.Prompt(title, placeholder, action);

    /// <summary>The value of the "type a new name" choice beside the suggestions: a "*" cannot be in a name that is a folder path, and the status "*" is nonsense too.</summary>
    private const string NewName = "*new name*";

    /// <summary>
    /// The name of a new property (status, feature) for <paramref name="p"/>: asked for straight away, or, when other open projects have <paramref name="suggestions"/>
    /// this one lacks, picked from them, with "New …" as the way to type one. Null when the user backs out.
    /// </summary>
    private async Task<string?> AskName(Project p, string kind, IReadOnlyList<string> suggestions, string example, string action)
    {
        if (suggestions.Count > 0)
        {
            if (await Popups.Choose($"Add a {kind} to {p.Name}", $"Other open projects have these; pick one, or type a new {kind}.", [.. suggestions.Select(s => (s, s)), (NewName, $"New {kind}…")]) is not string pick) return null;
            if (pick != NewName) return pick;
        }
        return await Ask($"New {kind}", example, action);
    }

    /// <summary>The statuses other open projects have that <paramref name="p"/> lacks, in the order they are met.</summary>
    private IReadOnlyList<string> StatusSuggestions(Project p) =>
        [.. projects.Where(x => x.Root != p.Root).SelectMany(x => x.Statuses).Where(s => !p.Statuses.Contains(s)).Distinct()];

    /// <summary>The features other open projects have that <paramref name="p"/> lacks (by name, spelling aside), once each.</summary>
    private IReadOnlyList<string> FeatureSuggestions(Project p) =>
        [.. projects.Where(x => x.Root != p.Root).SelectMany(x => x.Features).Select(f => f.Name)
            .Where(n => !p.Features.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase)];

    private async Task AddFeature(Project p)
    {
        if (await AskName(p, "feature", FeatureSuggestions(p), "e.g. Exports", "Create") is not string name) return;
        await RunInBackground(() => { (bool made, string why, Feature? _) = FeaturesApi.CreateFeature(FeaturesApi.Ungrouped, name); return (made, why); }, what: "FeaturesApi.CreateFeature(", root: p.Root);
    }

    /// <summary>The value of the "All projects" choice: a "*" cannot be in a folder path, so it is never a project's root.</summary>
    private const string AllProjects = "*all projects*";

    /// <summary>"+ status": a new status column before Completed in one project's list; the shared header row (<paramref name="p"/> null) first asks which project, or all of them.</summary>
    private async Task AddStatus(Project? p)
    {
        const string all = AllProjects;
        List<Project> targets = p is null ? [] : [p];
        if (p is null)
        {
            List<(string, string)> choices = [.. projects.Select(x => (x.Root, x.Name)), (all, "All projects")];
            if (await Popups.Choose("Add a status to…", "The columns of the projects are shown together; pick the project whose list gets the new status.", choices) is not string pick) return;
            targets = pick == all ? [.. projects] : [.. projects.Where(x => x.Root == pick)];
        }
        string? name = targets.Count == 1
            ? await AskName(targets[0], "status", StatusSuggestions(targets[0]), "e.g. Review ready", "Add")
            : await Ask("New status", "e.g. Review ready", "Add");
        if (name is null) return;
        List<string> refused = [];
        int added = 0;
        foreach (Project t in targets)
        {
            (bool ok, string message) = await Workspace.Writer(t.Root).Do("AddStatus", () => WorkItemsApi.AddStatus(name, beforeCompleted: true));
            if (ok) { Workspace.Notify(); LogAction("AddStatus", name); added++; }
            else refused.Add(targets.Count > 1 ? $"{t.Name}: {message}" : message);
        }
        if (added > 0) Popups.Saved();
        if (refused.Count > 0) Popups.Toast(string.Join(" ", refused), ToastKind.Warning);
    }

    private async Task Merge()
    {
        if (selected.Select(s => s.Root).Distinct().Count() != 1) { Popups.Toast("Select work items of one project to merge them", ToastKind.Info); return; }
        string root = selected.First().Root;
        List<int> ids = selected.Select(s => s.Id).Order().ToList();
        List<(string, string)> choices = Workspace.In(root, () => ids.Select(i => (i.ToString(), $"#wi{i} {ItemsCache.Get(i)?.Title}")).ToList());
        string? into = await Popups.Choose("Merge into…", "The item you pick keeps its title and description; the others' descriptions become notes on it.", choices);
        if (into is null) return;
        int id = 0, keep = int.Parse(into);
        // the project's writer, on the pool, not the window's thread: the merge writes notes, each numbered under the shared id lock (#wi247 hang: the window greyed out)
        (bool ok, string message) = await Workspace.Writer(root).Do("Merge", () =>
        {
            (bool merged, string why, int intoId) = WorkItemsApi.Merge(ids, keep);
            id = intoId;
            return (merged, why);
        });
        if (!ok) { Popups.Toast(message, ToastKind.Warning); return; }
        selected.Clear();
        Workspace.Notify();
        LogAction("Merge", $"{string.Join(' ', ids.Where(i => i != id).Select(i => $"#wi{i}"))} into #wi{id}");
        Popups.Toast($"Merged into #wi{id}", ToastKind.Success);
        if (message.Length > 0) Popups.Toast(message, ToastKind.Warning);   // the item was made, but an old folder is left beside it (#wi247 1.50)
    }

    private async Task HideSelected()
    {
        // hiding is the owner's, on every computer: the item's own flag and a hidden event (WorkItemsApi.Hide), not this computer's settings
        List<string> ids = [];
        List<IGrouping<string, (string Root, int Id)>> projectsOf = [.. selected.GroupBy(s => s.Root)];
        selected.Clear();
        await Task.WhenAll(projectsOf.Select(project => Workspace.Writer(project.Key).Do("Hide", () =>   // each project's writer, on the pool: each write takes the folder's lock (#wi247 1.39)
        {
            IReadOnlyList<int> done = [.. project.Select(s => s.Id).Where(id => WorkItemsApi.Hide(id).Success)];
            lock (ids) ids.AddRange(done.Select(id => "#wi" + id));
            return (true, "");
        })));
        if (ids.Count > 0) { LogAction("Hide", string.Join(' ', ids)); Workspace.Notify(); }
    }

    public override void Dispose()
    {
        base.Dispose();
        Settings.Changed -= OnSettings;
        Popups.Panes.Changed -= OnSettings;
        Popups.ExamineChanged -= OnExamineChanged;
        Nav.LocationChanged -= OnLocation;
        if (sessions is not null) sessions.Changed -= OnSessionsChanged;
        foreach (TaskManager.Agents.ChatSession s in listening) s.Changed -= OnSessionChanged;
    }

    // ── #wi255 1.34: the items whose chat waits on the owner: read from the window's chats, marked on the cards, the list's rows and the calendar's rows alike ──

    private TaskManager.Agents.ChatSessions? sessions;
    private readonly HashSet<TaskManager.Agents.ChatSession> listening = [];
    private string waitingSeen = "";   // the waiting items as the page last drew them: a chat's news that changes none draws nothing

    /// <summary>The items of project <paramref name="root"/> whose chat waits on the owner now (a permission, a plan's approval): empty when the window keeps no chats.</summary>
    private IReadOnlySet<int> WaitingOf(string root) => sessions?.WaitingItems(root) ?? new HashSet<int>();

    private string WaitingSignature => string.Join('|', reads.Select(r => r.Root).Distinct().Select(r => (Root: r, Ids: WaitingOf(r))).Where(w => w.Ids.Count > 0).Select(w => w.Root + ":" + string.Join(',', w.Ids.Order())));

    private void OnSessionsChanged() { try { _ = InvokeAsync(() => { ListenToSessions(); WaitingMoved(); }); } catch (ObjectDisposedException) { } }

    private void OnSessionChanged() { try { _ = InvokeAsync(WaitingMoved); } catch (ObjectDisposedException) { } }

    private void ListenToSessions()
    {
        if (sessions is null) return;
        foreach (TaskManager.Agents.ChatSession s in sessions.All()) if (listening.Add(s)) s.Changed += OnSessionChanged;
    }

    /// <summary>A chat changed: when an item started or stopped waiting on the owner, the page reads again and draws the dots (the read is the page's own: nothing else changed).</summary>
    private void WaitingMoved()
    {
        string now = WaitingSignature;
        if (now == waitingSeen) return;
        waitingSeen = now;
        Refresh();
    }
}
