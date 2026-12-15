using TaskManager.Helpers;

namespace TaskManager.AppState;

public enum ToastKind { Info, Success, Warning }

/// <summary>What the open worklog shows: which kinds of entry (notes, decisions, created and status events, links, subtask events, edits) and whose. Set from the side menu.</summary>
public sealed record WorklogFilters(bool Notes = true, bool Decisions = true, bool Events = true, bool Links = true, bool Subtasks = true, bool Edits = true, string Who = "all", bool Bugs = true, bool Questions = true, bool Pending = true, bool Asks = true, bool Replies = true, bool Commands = true, bool Threads = true)
{
    /// <summary>The kinds the pills of the side menu switch, in their order.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["Notes", "Decisions", "Bugs", "Questions", "Pending", "Events", "Links", "Subtasks", "Edits", "Asks", "Replies", "Commands", "Threads"];   // #wi280 D: the last four are the chats' rows (an item's feed-chat and its threads)

    public bool Has(string kind) => kind switch
    {
        "Notes" => Notes, "Decisions" => Decisions, "Bugs" => Bugs, "Questions" => Questions, "Pending" => Pending, "Events" => Events, "Links" => Links, "Subtasks" => Subtasks, "Edits" => Edits,
        "Asks" => Asks, "Replies" => Replies, "Commands" => Commands, "Threads" => Threads,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public WorklogFilters With(string kind, bool on) => kind switch
    {
        "Notes" => this with { Notes = on }, "Decisions" => this with { Decisions = on }, "Bugs" => this with { Bugs = on }, "Questions" => this with { Questions = on }, "Pending" => this with { Pending = on }, "Events" => this with { Events = on },
        "Links" => this with { Links = on }, "Subtasks" => this with { Subtasks = on }, "Edits" => this with { Edits = on },
        "Asks" => this with { Asks = on }, "Replies" => this with { Replies = on }, "Commands" => this with { Commands = on }, "Threads" => this with { Threads = on },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public bool AllKinds => Kinds.All(Has);

    /// <summary>Every kind on again; who stays.</summary>
    public WorklogFilters ShowAllKinds() => this with { Notes = true, Decisions = true, Bugs = true, Questions = true, Pending = true, Events = true, Links = true, Subtasks = true, Edits = true, Asks = true, Replies = true, Commands = true, Threads = true };

    /// <summary>
    /// A click on one kind's pill. With every kind on it shows only that one (the quick filter); otherwise it adds the kind or takes it out.
    /// Taking out the last one brings every kind back, so the feed is never empty.
    /// </summary>
    public WorklogFilters Click(string kind)
    {
        WorklogFilters next = AllKinds ? Kinds.Aggregate(this, (f, k) => f.With(k, k == kind)) : With(kind, !Has(kind));
        return Kinds.Any(next.Has) ? next : next.ShowAllKinds();
    }
}

/// <summary>What the side menu can do for the open worklog: the entries of its day menu, for today.</summary>
public sealed record WorklogActions(Action AddNote, Action AddDecision, Action LinkDocument, Action LinkTest, Action LinkCommit, Action AddSubtask, Func<bool>? CanLinkTest = null, Func<bool>? CanLinkCommit = null, Action<DateTime>? JumpTo = null, Action? AddBug = null, Action? JumpToDescription = null, Action? AddQuestion = null, Action? AddPending = null, Action? AddAsk = null, Action? RunCommand = null, Action? NewThread = null);

/// <summary>
/// A day of the worklog feed as the side menu lists it: Date is DateTime.MinValue for the "Linked earlier" group; Count is the entries shown.
/// <paramref name="Special"/> marks the one entry that is not a day: <see cref="DescriptionEntry"/> (the item's description, the feed's last post; Count 0).
/// </summary>
public sealed record WorklogDay(DateTime Date, string Label, int Count, string? Special = null)
{
    public const string DescriptionEntry = "description";
}

/// <summary>A toast; with <paramref name="ActionLabel"/> it carries one button ("Undo") that runs <paramref name="OnAction"/> and closes it.</summary>
public sealed record Toast(int Id, string Text, ToastKind Kind, string? ActionLabel = null, Action? OnAction = null, bool Sticky = false);

/// <summary>A confirm or a one-line prompt; <see cref="Result"/> completes with the typed text / "yes", or null when cancelled.</summary>
public sealed record DialogRequest(string Title, string Text, string Yes, string No, bool IsPrompt, string Placeholder, TaskCompletionSource<string?> Result,
    IReadOnlyList<(string Value, string Label)>? Choices = null, string Value = "");   // Choices: a pick-one dialog, one button per choice, no OK; Value: a prompt's starting text

/// <summary>
/// App-wide dialogs and toasts, rendered by the Overlays component in the layout. Pages call
/// <see cref="Confirm"/>, <see cref="Prompt"/> and <see cref="Toast"/> and await the answer.
/// </summary>
public sealed class UiService
{
    private readonly List<Toast> toasts = [];
    private int nextToast;

    public event Action? Changed;

    /// <summary>The clock the busy panel's short wait and the toasts' lifetimes run on (a test moves it by hand).</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>What runs a slow step off the window's thread; null: <see cref="Helpers.Ui.DefaultBackground"/>.</summary>
    public Func<Action, Task>? Background { get; init; }

    /// <summary>Where each view was scrolled to (top, left) when the user left it, by repository and view: it comes back to the same spot (#wi202). Per window, never saved.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<(string Repo, string View), (double Top, double Left)> ScrollSpots { get; } = new();

    /// <summary>The tab the Settings page is on: "general" or an open project's folder (#wi160). Per window, never saved; a project no longer open is General again.</summary>
    public string SettingsTab { get; set; } = "general";

    /// <summary>The work item New work item just made (#wi215 1.14): its page focuses the title, and Tab from there opens the description's editor, once. Null once taken.</summary>
    public int? JustCreated { get; set; }

    // ── The worklog on screen: the side menu shows its filters and actions, and the feed reads the filters from here ──

    /// <summary>Fired when a worklog opens or closes, or its filters or people change; the side menu and the feed redraw.</summary>
    public event Action? WorklogChanged;

    /// <summary>One open worklog and what the side menu shows for it. It belongs to the pane its page sits in (null: the window is not split, or the page has no pane).</summary>
    private sealed class WorklogState(WorklogActions actions, Pane? pane)
    {
        public WorklogActions Actions { get; } = actions;
        public Pane? Pane { get; } = pane;
        public WorklogFilters Filter { get; set; } = new();
        /// <summary>The "who" filter is still the app's user it started on (#wi215 1.12), not a choice of the user: it follows the name once git answers.</summary>
        public bool WhoIsMe { get; set; }
        public IReadOnlyList<string> People { get; set; } = [];
        public IReadOnlyList<WorklogDay> Days { get; set; } = [];
        public IReadOnlySet<DateTime> SelectedDays { get; set; } = new HashSet<DateTime>();
    }

    private readonly List<WorklogState> worklogs = [];
    private WorklogState? parting;   // the paneless worklog that closed when the window split: the first pane's worklog takes its filters

    /// <summary>The worklog the side menu speaks for: the one in the active pane (one with no pane counts for whichever is active), or none.</summary>
    private WorklogState? Current => worklogs.FirstOrDefault(w => w.Pane == Panes.Active) ?? worklogs.FirstOrDefault(w => w.Pane is null);

    private WorklogState? StateOf(WorklogActions? actions) => actions is null ? Current : worklogs.FirstOrDefault(w => ReferenceEquals(w.Actions, actions));

    /// <summary>The actions of the worklog in the active pane, or null when it has none (the side menu then has no Worklog block).</summary>
    public WorklogActions? WorklogOpen => Current?.Actions;

    /// <summary>The panes of this window (Alt+\ splits, Ctrl+W closes); one when not split.</summary>
    public Panes Panes { get; } = new();

    /// <summary>An entry of a work item's worklog to show: the active pane goes to the item, and its worklog scrolls to the entry and flashes it (#wi247 C4, the chat's "Open within work item's feed").</summary>
    public sealed record FeedEntry(int Item, string? EventId, int? Note);

    /// <summary>The entry asked for and not shown yet: the item's worklog takes it (<see cref="TakeFeedEntry"/>) when it opens, or at <see cref="FeedEntryAsked"/> when it is open already.</summary>
    public FeedEntry? FeedEntryWanted { get; private set; }
    public event Action? FeedEntryAsked;

    /// <summary>Opens the item in the active pane at one entry: a JSON event by its id, or a note (a note-added event shows as its note).</summary>
    public void OpenInFeed(int item, string? eventId, int? note)
    {
        FeedEntryWanted = new FeedEntry(item, eventId, note);
        Panes.Navigate(Panes.Active, $"item/{item}");
        FeedEntryAsked?.Invoke();
    }

    /// <summary>The worklog of <paramref name="item"/> takes the entry asked for, once; null when none is asked for that item.</summary>
    public FeedEntry? TakeFeedEntry(int item)
    {
        if (FeedEntryWanted is not { } wanted || wanted.Item != item) return null;
        FeedEntryWanted = null;
        return wanted;
    }

    /// <summary>The window is too narrow for side-by-side panes: only the active one is shown.</summary>
    public bool NarrowWindow { get; private set; }

    public event Action? LayoutChanged;

    /// <summary>#wi255 1.3: the side menu section being dragged (its MenuSectionHead's Sec), or null. While one is, the right menu shows even when empty, to be dropped on.</summary>
    public string? DraggedSection { get; private set; }

    public void DragSection(string? section)
    {
        if (section == DraggedSection) return;
        DraggedSection = section;
        LayoutChanged?.Invoke();
    }

    /// <summary>
    /// #wi255 1.16: the right menu shown (true) or hidden (false) by Ctrl+Shift+&gt;, whatever it holds; null: shown while it holds a section. Shown and empty, it is a drop target.
    /// </summary>
    public bool? RightMenuShown { get; private set; }

    /// <summary>Ctrl+Shift+&gt;: the right menu draws itself (SideNav Right) and answers with <see cref="SetRightMenuShown"/>, the opposite of what it shows now.</summary>
    public event Action? RightMenuToggled;

    public void ToggleRightMenu() => RightMenuToggled?.Invoke();

    public void SetRightMenuShown(bool? shown)
    {
        if (shown == RightMenuShown) return;
        RightMenuShown = shown;
        LayoutChanged?.Invoke();
    }

    public void SetNarrowWindow(bool narrow)
    {
        if (narrow == NarrowWindow) return;
        NarrowWindow = narrow;
        LayoutChanged?.Invoke();
    }

    // ── Examine: with the menu expanded a click on a work item looks at it (its metadata fills the menu) instead of opening it ──

    /// <summary>The side menu is expanded; set by the menu. Only then does a click on a card or row examine it.</summary>
    public bool MenuExpanded { get; private set; }

    /// <summary>The one work item being examined (its project and number), or null.</summary>
    public (string Root, int Id)? Examined { get; private set; }

    /// <summary>Fired when the examined item changes; the board redraws its marks. The menu follows <see cref="LayoutChanged"/>, fired with it.</summary>
    public event Action? ExamineChanged;

    public void SetMenuExpanded(bool expanded)
    {
        if (expanded == MenuExpanded) return;
        MenuExpanded = expanded;
        if (!expanded) Examine(null);   // no menu, nowhere to show the metadata
    }

    /// <summary>Ctrl+Shift+&lt;: the menu's collapse button, from the keyboard. Same state; the menu is told to draw.</summary>
    public void ToggleMenuExpanded()
    {
        SetMenuExpanded(!MenuExpanded);
        LayoutChanged?.Invoke();
    }

    public void Examine((string Root, int Id)? item)
    {
        if (item == Examined) return;
        Examined = item;
        ExamineChanged?.Invoke();
        LayoutChanged?.Invoke();
    }

    /// <summary>The filters of the worklog the side menu shows.</summary>
    public WorklogFilters WorklogFilter => Current?.Filter ?? new();

    /// <summary>The filters of the worklog opened with <paramref name="actions"/>: each pane's feed reads its own.</summary>
    public WorklogFilters WorklogFilterOf(WorklogActions actions) => StateOf(actions)?.Filter ?? new();

    /// <summary>The people and agents seen in the feed, for the "who" filter.</summary>
    public IReadOnlyList<string> WorklogPeople => Current?.People ?? [];

    /// <summary>The days the feed shows, newest first, for the side menu's Days list.</summary>
    public IReadOnlyList<WorklogDay> WorklogDays => Current?.Days ?? [];

    /// <summary>The days picked with Shift-click in the side menu's Days list (DateTime.MinValue is "Linked earlier"); the feed shows only those. Empty = every day. Per open worklog, never saved.</summary>
    public IReadOnlySet<DateTime> WorklogSelectedDays => Current?.SelectedDays ?? new HashSet<DateTime>();

    /// <summary>The days picked for the worklog opened with <paramref name="actions"/>.</summary>
    public IReadOnlySet<DateTime> WorklogSelectedDaysOf(WorklogActions actions) => StateOf(actions)?.SelectedDays ?? new HashSet<DateTime>();

    public void ToggleWorklogDay(DateTime day)
    {
        if (Current is not { } w) return;
        HashSet<DateTime> next = [.. w.SelectedDays];
        if (!next.Remove(day)) next.Add(day);
        w.SelectedDays = next;
        WorklogChanged?.Invoke();
    }

    public void ClearWorklogDays()
    {
        if (Current is not { SelectedDays.Count: > 0 } w) return;
        w.SelectedDays = new HashSet<DateTime>();
        WorklogChanged?.Invoke();
    }

    /// <summary>The worklog opened with <paramref name="from"/> publishes its days (the active pane's when null); a worklog that has gone is ignored.</summary>
    public void SetWorklogDays(IReadOnlyList<WorklogDay> days, WorklogActions? from = null)
    {
        if (StateOf(from) is not { } w || days.SequenceEqual(w.Days)) return;
        w.Days = days;
        WorklogChanged?.Invoke();
    }

    /// <summary>
    /// A worklog came on screen, in <paramref name="pane"/>. Filters start over unless a worklog of that pane was already open (the pane moving from one
    /// item to the next); the other panes' worklogs stay as they are. Starting over, "who" is <paramref name="me"/> (the app's user, #wi215 1.12) when given.
    /// </summary>
    public void OpenWorklog(WorklogActions actions, Pane? pane = null, string? me = null)
    {
        WorklogState? before = worklogs.FirstOrDefault(w => w.Pane == pane);
        // the window splitting (an item's thread opened in a new pane) draws the page that had no pane in the first pane: it is the same feed, so its filters come with it
        // (also when its old page went first: CloseWorklog kept them in parting)
        if (before is null && pane is not null && Panes.All.Count > 1 && Panes.All[0] == pane) before = worklogs.FirstOrDefault(w => w.Pane is null) ?? parting;
        // and back to one pane: the page left is drawn again with no pane, so the feed of the pane that is left (or that just went) brings its filters
        if (before is null && pane is null && Panes.All.Count == 1) before = worklogs.FirstOrDefault(w => w.Pane == Panes.All[0]) ?? parting;
        parting = null;
        WorklogState state = new(actions, pane);   // days belong to one item's feed
        if (before is not null)
        {
            (state.Filter, state.People, state.WhoIsMe) = (before.Filter, before.People, before.WhoIsMe);
            worklogs.Remove(before);
        }
        else if (me is not null) (state.Filter, state.People, state.WhoIsMe) = (new WorklogFilters(Who: me), [me], true);
        worklogs.Add(state);
        WorklogChanged?.Invoke();
    }

    /// <summary>The worklog that opened with <paramref name="actions"/> went away; ignored when another one has taken over its place since.</summary>
    public void CloseWorklog(WorklogActions actions)
    {
        if (StateOf(actions) is not { } w) return;
        worklogs.Remove(w);
        parting = w.Pane is null && Panes.All.Count > 1 ? w             // the window was split: the page that had no pane is drawn again in its pane
                : w.Pane is not null && Panes.All.Count == 1 && Panes.All[0] == w.Pane ? w   // back to one pane: the pane's page is drawn again with no pane
                : null;
        WorklogChanged?.Invoke();
    }

    /// <summary>Fired by <see cref="ShowWorklogFilter"/>: the side menu puts the focus on its Worklog filter block (#wi280 G).</summary>
    public event Action? WorklogFilterAsked;

    /// <summary>
    /// A click on the feed's strip, off a dot (#wi280 G): the side menu opens (it expands when collapsed) at the Worklog filter block, whose first pill takes the focus. Nothing when no worklog is open.
    /// </summary>
    public void ShowWorklogFilter()
    {
        if (Current is null) return;
        if (!MenuExpanded) ToggleMenuExpanded();
        WorklogFilterAsked?.Invoke();
    }

    /// <summary>A click on a kind's pill in the Worklog block: see <see cref="WorklogFilters.Click"/>.</summary>
    public void ClickWorklogKind(string kind) => FilterWorklog(WorklogFilter.Click(kind));

    /// <summary>Sets the filters of the worklog opened with <paramref name="of"/>, whichever pane is the active one (the active pane's worklog when null: the side menu's own pills).</summary>
    public void FilterWorklog(WorklogFilters filters, WorklogActions? of = null)
    {
        if (StateOf(of) is not { } w || filters == w.Filter) return;
        if (filters.Who != w.Filter.Who) w.WhoIsMe = false;   // the user's choice is kept from here on
        w.Filter = filters;
        WorklogChanged?.Invoke();
    }

    /// <summary>The people in the feed opened with <paramref name="from"/>. While "who" is still the app's user (<paramref name="me"/>, as known now) that user is one of them, entries or not.</summary>
    public void SetWorklogPeople(IReadOnlyList<string> people, WorklogActions? from = null, string? me = null)
    {
        if (StateOf(from) is not { } w) return;
        bool moved = false;
        if (w.WhoIsMe && me is not null && w.Filter.Who != me) { w.Filter = w.Filter with { Who = me }; moved = true; }   // git's name answered after the OS user stood in
        if (w.WhoIsMe && !people.Contains(w.Filter.Who)) people = [.. people.Append(w.Filter.Who).Order(StringComparer.OrdinalIgnoreCase)];
        if (!moved && people.SequenceEqual(w.People)) return;
        w.People = people;
        if (w.Filter.Who != "all" && !people.Contains(w.Filter.Who)) w.Filter = w.Filter with { Who = "all" };   // that person is not in this item's feed
        WorklogChanged?.Invoke();
    }

    // ── The open work item's fields: the side menu's Details section draws them (#wi252) ──

    /// <summary>Fired when a work item page publishes its fields again (it drew), leaves, or its feed scrolls away from or back to its top.</summary>
    public event Action? ItemMetaChanged;

    /// <summary>One work item page's fields: the markup the page draws them with (its editors, bound to the page), stamped each time the page draws.</summary>
    private sealed class ItemMetaState(object owner, Pane? pane)
    {
        public object Owner { get; } = owner;
        public Pane? Pane { get; } = pane;
        public Microsoft.AspNetCore.Components.RenderFragment Fields { get; set; } = _ => { };
        public long Stamp { get; set; }
        public bool ScrolledAway { get; set; }
    }

    private readonly List<ItemMetaState> metas = [];
    private long metaStamps;

    private ItemMetaState? CurrentMeta => metas.FirstOrDefault(m => m.Pane == Panes.Active) ?? metas.FirstOrDefault(m => m.Pane is null);

    /// <summary>The fields of the work item in the active pane (one with no pane counts for whichever is active), or null when no item page is there.</summary>
    public Microsoft.AspNetCore.Components.RenderFragment? ItemMeta => CurrentMeta?.Fields;

    /// <summary>Changes whenever <see cref="ItemMeta"/> would draw differently: the side menu draws again when it does.</summary>
    public long ItemMetaStamp => CurrentMeta?.Stamp ?? 0;

    /// <summary>The active item's feed is scrolled away from its top: the Details section folds until it is back near the top, or a click opens it.</summary>
    public bool ItemMetaScrolledAway => CurrentMeta?.ScrolledAway ?? false;

    /// <summary>A work item page (the <paramref name="owner"/>) in <paramref name="pane"/> drew: the menu draws its fields again.</summary>
    public void SetItemMeta(object owner, Pane? pane, Microsoft.AspNetCore.Components.RenderFragment fields)
    {
        ItemMetaState? state = metas.FirstOrDefault(m => ReferenceEquals(m.Owner, owner));
        if (state is null || state.Pane != pane)
        {
            metas.RemoveAll(m => ReferenceEquals(m.Owner, owner) || m.Pane == pane);
            metas.Add(state = new ItemMetaState(owner, pane));
        }
        state.Fields = fields;
        state.Stamp = Interlocked.Increment(ref metaStamps);
        ItemMetaChanged?.Invoke();
    }

    /// <summary>The page's feed went away from its top (<paramref name="away"/>) or came back near it (the page's scroll observer).</summary>
    public void SetItemMetaScrolled(object owner, bool away)
    {
        if (metas.FirstOrDefault(m => ReferenceEquals(m.Owner, owner)) is not { } state || state.ScrolledAway == away) return;
        state.ScrolledAway = away;
        ItemMetaChanged?.Invoke();
    }

    /// <summary>A click on the Details header while the scroll folded it: open again, until the feed next leaves its top.</summary>
    public void UnfoldItemMeta()
    {
        if (CurrentMeta is not { ScrolledAway: true } state) return;
        state.ScrolledAway = false;
        ItemMetaChanged?.Invoke();
    }

    /// <summary>The page leaves, or shows no item: its fields go from the menu.</summary>
    public void ClearItemMeta(object owner)
    {
        if (metas.RemoveAll(m => ReferenceEquals(m.Owner, owner)) > 0) ItemMetaChanged?.Invoke();
    }

    // ── The outline: the headings of the markdown a page shows, listed in the side menu (#wi243) ──

    /// <summary>Fired when the headings the side menu lists change (a page shows other text); a change of the active pane comes through the panes' own event.</summary>
    public event Action? OutlineChanged;

    /// <summary>Fewer headings than this are not worth a menu section.</summary>
    public const int MinOutlineHeadings = 2;

    private sealed record OutlineState(object Owner, Pane? Pane, IReadOnlyList<OutlineEntry> Entries);

    private readonly List<OutlineState> outlines = [];

    /// <summary>The headings of the page in the active pane (one with no pane counts for whichever is active); empty with fewer than <see cref="MinOutlineHeadings"/>.</summary>
    public IReadOnlyList<OutlineEntry> Outline
    {
        get
        {
            OutlineState? s = outlines.FirstOrDefault(o => o.Pane == Panes.Active) ?? outlines.FirstOrDefault(o => o.Pane is null);
            return s is { } && s.Entries.Count >= MinOutlineHeadings ? s.Entries : [];
        }
    }

    /// <summary>A page (the <paramref name="owner"/>) in <paramref name="pane"/> shows markdown with these headings; replaces what the pane's page listed before.</summary>
    public void SetOutline(object owner, Pane? pane, IReadOnlyList<OutlineEntry> entries)
    {
        OutlineState? before = outlines.FirstOrDefault(o => o.Pane == pane);
        if (before is not null && ReferenceEquals(before.Owner, owner) && before.Entries.SequenceEqual(entries)) return;
        if (before is null && entries.Count == 0) return;
        if (before is not null) outlines.Remove(before);
        if (entries.Count > 0) outlines.Add(new OutlineState(owner, pane, entries));
        OutlineChanged?.Invoke();
    }

    /// <summary>The page leaves; what it listed goes, unless another page has taken over its pane since.</summary>
    public void ClearOutline(object owner)
    {
        if (outlines.RemoveAll(o => ReferenceEquals(o.Owner, owner)) > 0) OutlineChanged?.Invoke();
    }

    public DialogRequest? Dialog { get; private set; }

    /// <summary>The message of the slow step running now (Overlays shows it with a spinner), or null.</summary>
    public string? BusyText { get; private set; }

    /// <summary>
    /// Runs a slow synchronous step (the OpenSpec CLI) behind a busy panel, on the pool: the window's thread never waits for the process or a lock (#wi247 1.39).
    /// The short delay lets the panel reach the screen first.
    /// </summary>
    public async Task<T> Busy<T>(string text, Func<T> work)
    {
        BusyText = text;
        Changed?.Invoke();
        await Task.Delay(TimeSpan.FromMilliseconds(50), Clock);   // ponytail: one render round trip
        try { return await Helpers.Ui.RunOn(Background ?? Helpers.Ui.DefaultBackground, work); }
        finally { BusyText = null; Changed?.Invoke(); }
    }

    /// <summary><see cref="Busy{T}"/> for work that is already asynchronous (a board writer's command): awaited, not run on the pool.</summary>
    public async Task<T> BusyAsync<T>(string text, Func<Task<T>> work)
    {
        BusyText = text;
        Changed?.Invoke();
        await Task.Delay(TimeSpan.FromMilliseconds(50), Clock);   // ponytail: one render round trip
        try { return await work(); }
        finally { BusyText = null; Changed?.Invoke(); }
    }

    public IReadOnlyList<Toast> Toasts { get { lock (toasts) return toasts.ToList(); } }

    public async Task<bool> Confirm(string title, string text, string yes = "OK", string no = "Cancel") =>
        await Show(new DialogRequest(title, text, yes, no, false, "", new())) is not null;

    /// <summary>The confirm for removing a status (Settings, the board's column menu, the list's group menu): names how many open work items move to <paramref name="first"/>. True at once when none have it.</summary>
    public async Task<bool> ConfirmRemoveStatus(string status, int n, string first) =>
        n == 0 || await Confirm($"Remove {status}?", $"{n} work item{(n == 1 ? "" : "s")} {(n == 1 ? "has" : "have")} this status and move{(n == 1 ? "s" : "")} to {first}, the project's first status. Archived work items keep the name.", yes: "Remove");

    public Task<string?> Prompt(string title, string placeholder, string action, string value = "") =>
        Show(new DialogRequest(title, "", action, "Cancel", true, placeholder, new(), Value: value));

    /// <summary>Asks the user to pick one of the choices; the picked value, or null when cancelled.</summary>
    public Task<string?> Choose(string title, string text, IReadOnlyList<(string Value, string Label)> choices) =>
        Show(new DialogRequest(title, text, "", "Cancel", false, "", new(), choices));

    /// <summary>Closes the open dialog: a value means OK (the prompt text, or "yes" for a confirm), null means cancel.</summary>
    public void Close(string? result)
    {
        DialogRequest? d = Dialog;
        Dialog = null;
        Changed?.Invoke();
        d?.Result.TrySetResult(result);
    }

    private DateTime lastToast;

    /// <summary>How long a toast stays up; <see cref="Timeout.InfiniteTimeSpan"/> keeps it (a test that asserts on toasts sets this, so a busy machine cannot expire one mid-test).</summary>
    public TimeSpan ToastLifetime { get; init; } = TimeSpan.FromMilliseconds(3500);

    /// <summary>
    /// "Saved", after any write to the repository. Skipped when a more specific toast just went up (Created, Merged, …),
    /// and never shown twice at once.
    /// </summary>
    public void Saved()
    {
        lock (toasts) if ((DateTime.UtcNow - lastToast).TotalMilliseconds < 600 || toasts.Any(t => t.Text == "Saved")) return;
        Toast("Saved", ToastKind.Success);
    }

    public void Toast(string text, ToastKind kind = ToastKind.Info) => Show(text, kind, null, null, ToastLifetime);

    /// <summary>A toast with one action (#wi247 C7: "Undo" after a chat reply became a note): its button runs <paramref name="action"/> and closes the toast. It stays twice as long.</summary>
    public void Toast(string text, ToastKind kind, string actionLabel, Action action) => Show(text, kind, actionLabel, action, ToastLifetime == Timeout.InfiniteTimeSpan ? ToastLifetime : ToastLifetime * 2);

    /// <summary>#wi272 1.9: a toast with one action that never times out: it stays until its action is clicked or <see cref="Dismiss"/> (the × button) closes it.</summary>
    public void ToastSticky(string text, ToastKind kind, string actionLabel, Action action) => Show(text, kind, actionLabel, action, Timeout.InfiniteTimeSpan, sticky: true);

    /// <summary>The × of a sticky toast: it goes, its action does not run.</summary>
    public void Dismiss(Toast t)
    {
        bool had;
        lock (toasts) had = toasts.Remove(t);
        if (had) Changed?.Invoke();
    }

    /// <summary>#wi264: a toast that takes the place of the ones before it starting with <paramref name="prefix"/> ("Pane 1: 110%" goes when "Pane 1: 125%" comes), so repeated keys show one.</summary>
    public void ToastReplacing(string prefix, string text)
    {
        lock (toasts) toasts.RemoveAll(t => t.Text.StartsWith(prefix, StringComparison.Ordinal));
        Toast(text);
    }

    /// <summary>The toast's action was clicked: it runs once and the toast goes.</summary>
    public void RunToast(Toast t)
    {
        bool had;
        lock (toasts) had = toasts.Remove(t);
        Changed?.Invoke();
        if (had) t.OnAction?.Invoke();
    }

    private void Show(string text, ToastKind kind, string? actionLabel, Action? action, TimeSpan lifetime, bool sticky = false)
    {
        Toast t;
        lock (toasts)
        {
            if (text != "Saved") toasts.RemoveAll(x => x.Text == "Saved");   // the specific message replaces the plain one
            lastToast = DateTime.UtcNow;
            toasts.Add(t = new Toast(++nextToast, text, kind, actionLabel, action, sticky));
        }
        Changed?.Invoke();
        if (lifetime == Timeout.InfiniteTimeSpan) return;
        _ = Task.Delay(lifetime, Clock).ContinueWith(_ =>
        {
            lock (toasts) toasts.Remove(t);
            Changed?.Invoke();
        }, TaskScheduler.Default);
    }

    private Task<string?> Show(DialogRequest d)
    {
        Dialog?.Result.TrySetResult(null);   // only one dialog at a time
        Dialog = d;
        Changed?.Invoke();
        return d.Result.Task;
    }
}
