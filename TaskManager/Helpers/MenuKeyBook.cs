using TaskManager.AppState;
using TaskManager.Components.Shared;

namespace TaskManager.Helpers;

/// <summary>
/// #wi284: the keys of the side menu's entries. They are worked out by <see cref="MenuKeys"/> once, over the text of every entry the side menu can show (<see cref="Texts"/>; one list for each kind of page), not over the
/// entries drawn at the moment: folding a section or opening the right menu never changes another entry's key, and an entry has the same key on every run. Two entries of one text share
/// their key (the menu on the left and the one on the right both have a Settings). The "Menu letter labels" setting switches the labels off for all of them.
/// </summary>
public sealed class MenuKeyBook : IDisposable
{
    public const string Board = "board", Item = "item", Examine = "examine", Chat = "chat", SettingsPage = "settings";

    /// <summary>
    /// The text of every entry of the side menus of the board, list, calendar and the pages without a menu of their own (documents, notes) that draws a <see cref="MenuKey"/>, whether shown or not. A new
    /// labelled entry adds its text to the lists it shows in (a test checks every drawn one is). No text twice, whatever its case: two equal texts tell nothing apart, so neither would get a key.
    /// </summary>
    public static readonly IReadOnlyList<string> Texts =
    [
        "Switch repository", "Layout", "New work item", "Details", "who", "Description", "Add entry", "Settings",
        "Days", "Chats", "Chat filters", "Outline", "Organise", "Filters", "Hidden",
        "sort by", "groups", "subgroups", "columns", "rows", "colour", "cards",
        "contributor", "period", "commit", "changed", "filter by category", "show subtasks", "compact cards", "show all hidden",
    ];

    // #wi284 1.11: the controls of the pages that have a menu of their own. Entries shown together must not share a key, and every added entry shortens nobody else's: so each of these menus has its own fixed
    // list (the entries it can show, folded or not), worked out on its own, and the shell entries it shares with the board (Settings, Layout...) keep the keys of the board's list unless one of the added
    // entries starts like them. The lists never change at run time, so a key is the same on every run.
    private static readonly string[] Shell = ["Switch repository", "Layout", "New work item", "Settings"];
    // the Details fields are "feature", "people" (the contributors' row: the filter's "contributor" would leave "contributors" a twelve-letter key), "status", "priority", "label" and "dates"
    private static readonly string[] Fields = ["feature", "people", "status", "priority", "label", "milestone", "dates"];

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Lists = new Dictionary<string, IReadOnlyList<string>>
    {
        [Board] = Texts,
        // a work item's page: Details with its fields, the worklog's kinds, who, Add entry, Description, Days, the outline of its description
        [Item] = ["Details", .. Fields, "Notes", "Decisions", "Bugs", "Questions", "Pending", "Events", "Links", "Subtasks", "Edits", "Asks", "Replies", "Commands", "Threads",
                  "who", "Add entry", "Description", "Days", "Show all days", "Outline", "Settings"],
        // the board with a work item examined: its Details fields in place of Organise, Filters and Hidden
        [Examine] = [.. Shell, .. Fields, "All subtasks on the board"],
        // a chat pane: its event types, the search box ("find") and New chat ("Start chat"): not "search" and "New chat", which would give Settings "set" and New work item "w"
        [Chat] = [.. Shell, "Chat filters", "Chats", "created a task", "logged a note", "logged a decision", "other board events", "edited a file or used a tool", "replies", "find", "Start chat"],
        // the settings pages: the groups of the General tab and of a project's tab, and the chat settings' sections
        [SettingsPage] = ["Switch repository", "Layout", "You & appearance", "Editor & repositories", "Files & logs", "Agents & updates", "Folders", "Storage & sync", "Statuses", "Sprints",
                          "Connection", "Board tools", "Auto-answer", "Worktrees", "Harness (Claude Code)", "Sandbox", "Chats"],
    };

    /// <summary>Each menu's keys: text to key (letters where they can tell the entries apart; null for none), worked out over the menu's list as a whole.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> KeysOf = Lists.ToDictionary(l => l.Key, l =>
        (IReadOnlyDictionary<string, string?>)l.Value.Zip(MenuKeys.Compute([.. l.Value.Select(t => new MenuKeys.Entry(t, null, true))])).ToDictionary(p => p.First, p => p.Second, StringComparer.OrdinalIgnoreCase));

    /// <summary>The lists of every menu, by name (<see cref="Board"/>, <see cref="Item"/>...).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> All => Lists;

    /// <summary>The board's keys (the menu of the board, the list, the calendar and the pages without one of their own).</summary>
    public static IReadOnlyDictionary<string, string?> Keys => KeysOf[Board];

    private readonly SettingsStore settings;
    private readonly List<MenuKey> entries = [];
    private bool shown;

    public MenuKeyBook(SettingsStore settings)
    {
        this.settings = settings;
        shown = Enabled;
        settings.Changed += OnSettings;
    }

    /// <summary>The "Menu letter labels" setting: the labels are drawn, and the script takes their keys.</summary>
    public bool Enabled => settings.Current.MenuLabels;

    private string context = Board;

    /// <summary>Which menu the keys are for (<see cref="Board"/>, <see cref="Item"/>, <see cref="Examine"/>, <see cref="Chat"/>, <see cref="SettingsPage"/>): the side menu says so as the page it tracks changes, and every key is read again.</summary>
    public string Context
    {
        get => context;
        set
        {
            if (context == value) return;
            context = value;
            foreach (MenuKey entry in entries.ToList()) entry.Refresh();
        }
    }

    internal void Register(MenuKey entry) => entries.Add(entry);

    internal void Unregister(MenuKey entry) => entries.Remove(entry);

    /// <summary>The key of an entry in the menu shown now (null for none: a text not in its list, or one nothing tells apart).</summary>
    internal string? KeyOf(string text) => KeysOf[context].GetValueOrDefault(text);

    private void OnSettings()
    {
        if (Enabled == shown) return;
        shown = Enabled;
        foreach (MenuKey entry in entries.ToList()) entry.Refresh();
    }

    public void Dispose() => settings.Changed -= OnSettings;
}
