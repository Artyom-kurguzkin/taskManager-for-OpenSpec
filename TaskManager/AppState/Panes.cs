using TaskManager.Components.Pages;

namespace TaskManager.AppState;

/// <summary>
/// One pane of a window: an address (base-relative: "", "item/5", "note/3", "settings", "doc/...") shown by its own page. #wi255 1.2: a pane is a browser view (any page) or a chat
/// (the address <see cref="Panes.ChatPath"/>, its own chat: <c>ChatSessions</c>).
/// </summary>
public sealed class Pane
{
    internal Pane(int id, string path) { Id = id; Path = path; }
    public int Id { get; }
    public string Path { get; internal set; }
    /// <summary>The pane is a chat, not a browser view.</summary>
    public bool IsChat => Path == Panes.ChatPath;
    /// <summary>"chat" or "browser", as the layout is saved.</summary>
    public string Kind => IsChat ? Panes.ChatKind : Panes.BrowserKind;
    /// <summary>
    /// #wi267: the pane's own board options (view, columns, rows, colour, sort, filters, hidden, card properties, calendar spot ...), so another pane on the same repository keeps its own. Null until the pane first
    /// reads them: it then starts from the repository's saved options (<see cref="SettingsStore.Board(string, Pane)"/>).
    /// </summary>
    public BoardOptions? Options { get; internal set; }
    /// <summary>The repository (<see cref="SettingsStore.Key"/>) <see cref="Options"/> are for; a pane that shows another repository starts again from that one's saved options. Null: the next repository read takes them.</summary>
    public string? OptionsRepo { get; internal set; }
    /// <summary>
    /// #wi280 H: the pane shows only this thread of the work item its address names (a chat's id): the item's feed filtered to the thread's anchor entry and its rows. Never saved; cleared when the pane goes to another address.
    /// </summary>
    public string? Thread { get; internal set; }
    /// <summary>The width the user dragged it to, in px (its share of the panes' row); null: an equal share.</summary>
    public double? Width { get; internal set; }
    /// <summary>#wi264: the pane's own zoom in percent (Ctrl +/- over it; <see cref="ZoomLevels"/>), 50 to 200; null: 100%.</summary>
    public int? Zoom { get; internal set; }
    /// <summary>#wi259 n1007: the addresses the pane showed before, the last one last; its own way back (the window's one history cannot hold several panes').</summary>
    internal List<string> Trail { get; } = [];
}

/// <summary>
/// The panes of one window, side by side (never stacked), any number of them; never fewer than one. One is active: the window's address and its side menu follow it (the side menu
/// "tracks" it, marked by the yellow dot).
/// </summary>
public sealed class Panes
{
    /// <summary>The address of a chat pane (ChatPage).</summary>
    public const string ChatPath = "chat";
    public const string ChatKind = "chat", BrowserKind = "browser";
    /// <summary>#wi255 1.16: the chat's settings, a page (ChatSettingsPage) opened from a chat's Settings label; a pane is a page.</summary>
    public const string ChatSettingsPath = "chat-settings";
    private readonly List<Pane> all;
    private int nextId = 1;

    public Panes()
    {
        all = [new Pane(nextId++, "")];
        Active = all[0];
    }

    public IReadOnlyList<Pane> All => all;
    public Pane Active { get; private set; }

    /// <summary>Something changed: the panes, which one is active, or an address.</summary>
    public event Action? Changed;

    /// <summary>Adds a pane to the right of the active one, showing the same page, and makes it active; it copies the active pane's board options (#wi267) and zoom (#wi264).</summary>
    public Pane Split()
    {
        (BoardOptions? options, string? repo, int? zoom) = (Active.Options, Active.OptionsRepo, Active.Zoom);
        Pane added = Open(Active.Path);
        (added.Options, added.OptionsRepo, added.Zoom) = (options, repo, zoom);   // the same page: the same options, at the same size
        return added;
    }

    /// <summary>#wi264: the pane's zoom (percent, kept inside 50–200%; 100 or null: none); the layout saves it.</summary>
    public void SetZoom(Pane pane, int? zoom)
    {
        zoom = ZoomLevels.Clamp(zoom);
        if (pane.Zoom == zoom || !all.Contains(pane)) return;
        pane.Zoom = zoom;
        Changed?.Invoke();
    }

    /// <summary>The address a new browser view opens on: the board (#wi259 n1007: never the tracked pane's work item).</summary>
    public const string BrowserHome = "";

    /// <summary>
    /// The command palette's Browser view: a new pane on the board beside the tracked one (<see cref="Open"/>), with the tracked pane's options but the board view (#wi267).
    /// <paramref name="saved"/> and <paramref name="repo"/> are the repository's saved options, for when the tracked pane has none yet.
    /// </summary>
    public Pane OpenBrowser(BoardOptions? saved, string? repo)
    {
        (BoardOptions? options, string? tracked) = (Active.Options, Active.OptionsRepo);
        Pane added = Open(BrowserHome);
        (BoardOptions? seed, string? seedRepo) = options is null ? (saved, repo is null ? null : SettingsStore.Key(repo)) : (options, tracked);
        (added.Options, added.OptionsRepo) = (seed is null ? null : seed with { View = BoardView }, seedRepo);
        return added;
    }

    /// <summary>The view a new browser view opens on.</summary>
    public const string BoardView = "board";

    /// <summary>The view a pane that was opened on a work item from the browser ("Open in new pane") goes back to (#wi289 1.2).</summary>
    public const string ListView = "list";

    /// <summary>
    /// "Open in new pane" on an item of the browser (#wi289 1.2): a NEW pane beside the tracked one (<see cref="Open"/>) on <paramref name="path"/>, whose own browser layout is the list view
    /// of the options the browser had (<paramref name="options"/>, the repository's <paramref name="repo"/>), so Esc on the item leaves it showing the list.
    /// </summary>
    public Pane OpenItemFromBrowser(string path, BoardOptions? options, string? repo)
    {
        Pane added = Open(path);
        if (options is not null) (added.Options, added.OptionsRepo) = (options with { View = ListView }, repo is null ? null : SettingsStore.Key(repo));
        return added;
    }

    /// <summary>#wi267: the pane's options as they are now (a write by the page or the side menu); the other panes keep theirs. Silent: whoever writes saves the layout with it (<see cref="Layout"/>).</summary>
    public void SetOptions(Pane pane, string repo, BoardOptions options) => (pane.Options, pane.OptionsRepo) = (options, SettingsStore.Key(repo));

    /// <summary>The panes as they are saved: kind, width, board options and zoom of each, left to right.</summary>
    public List<SavedPane> Layout() => [.. all.Select(p => new SavedPane(p.Kind, p.Width is > 0 ? p.Width : null, p.Options, p.OptionsRepo, p.Zoom))];

    /// <summary>A NEW pane right of the active (tracked) one, on <paramref name="path"/>, made active. The other panes keep their widths; the new one takes half of the tracked pane's (a window of equal shares stays equal).</summary>
    public Pane Open(string path)
    {
        Pane added = new(nextId++, path);
        if (all.Any(p => p.Width is > 0))
        {
            double mean = all.Where(p => p.Width is > 0).Average(p => p.Width!.Value);
            foreach (Pane p in all) if (p.Width is not > 0) p.Width = mean;   // a pane without a width of its own counts as an average one
            double half = Math.Round(Active.Width!.Value / 2, 1);
            Active.Width = half;
            added.Width = half;
        }
        all.Insert(all.IndexOf(Active) + 1, added);
        Active = added;
        Changed?.Invoke();
        return added;
    }

    /// <summary>#wi280 H: a NEW pane right of the active one on work item <paramref name="item"/>'s feed, showing only <paramref name="thread"/> (a thread chat's id): its anchor entry and its rows.</summary>
    public Pane OpenThread(int item, string thread)
    {
        Pane added = Open($"item/{item}");
        added.Thread = thread;
        return added;
    }

    /// <summary>The pane on <paramref name="path"/> becomes the active one; with none, a new pane opens on it beside the active one (<see cref="Open"/>).</summary>
    public Pane OpenOrGo(string path)
    {
        if (all.FirstOrDefault(p => p.Path == path) is not { } open) return Open(path);
        Activate(open);
        return open;
    }

    /// <summary>Ctrl+Alt+Left/Right: the active pane trades places with its neighbour on that side (<paramref name="direction"/> -1 or 1); at the edge nothing moves.</summary>
    public bool Swap(int direction)
    {
        int at = all.IndexOf(Active), to = at + Math.Sign(direction);
        if (direction == 0 || to < 0 || to >= all.Count) return false;
        (all[at], all[to]) = (all[to], all[at]);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Ctrl+Shift+Left/Right: the neighbour on that side becomes the active (tracked) pane; at the edge nothing changes.</summary>
    public bool Track(int direction)
    {
        int to = all.IndexOf(Active) + Math.Sign(direction);
        if (direction == 0 || to < 0 || to >= all.Count) return false;
        Activate(all[to]);
        return true;
    }

    /// <summary>The widths of the panes (by their place, from 1), as the user dragged them; a pane not named keeps its own.</summary>
    public void SetWidths(IReadOnlyList<(int Number, double Width)> widths)
    {
        bool moved = false;
        foreach ((int n, double w) in widths)
            if (n >= 1 && n <= all.Count && all[n - 1].Width != w) { all[n - 1].Width = w; moved = true; }
        if (moved) Changed?.Invoke();
    }

    /// <summary>
    /// The saved layout, at start: one pane per entry (a chat, or a browser view on the board), in order and with its width. The first browser view takes the active pane's address
    /// and is the active one (the window's address is its); with none, the first pane is.
    /// </summary>
    public void Restore(IReadOnlyList<SavedPane> layout)
    {
        if (layout.Count == 0) return;
        string start = Active.IsChat ? "" : Active.Path;
        List<Pane> panes = [];
        Pane? first = null;
        foreach ((string kind, double? width, BoardOptions? options, string? optionsRepo, int? zoom) in layout)
        {
            bool chat = kind == ChatKind;
            Pane pane = new(nextId++, chat ? ChatPath : first is null ? start : BrowserHome) { Width = width, Options = chat ? null : options, OptionsRepo = chat ? null : optionsRepo, Zoom = ZoomLevels.Clamp(zoom) };
            if (!chat && first is null) { first = pane; pane.Trail.AddRange(Active.Trail); }   // it takes the active pane's address, and its way back
            panes.Add(pane);
        }
        all.Clear();
        all.AddRange(panes);
        Active = first ?? all[0];
        Changed?.Invoke();
    }

    /// <summary>Closes a pane; the last one stays. The neighbour (the one that moves into its place, else the one before) becomes active when it was the active one.</summary>
    public bool Close(Pane pane)
    {
        int at = all.IndexOf(pane);
        if (at < 0 || all.Count == 1) return false;
        all.RemoveAt(at);
        if (pane.Width is > 0)   // its width goes to its left neighbour (the first one: to the right one)
        {
            Pane heir = all[Math.Max(at - 1, 0)];
            if (heir.Width is > 0) heir.Width += pane.Width;
        }
        if (Active == pane) Active = all[Math.Min(at, all.Count - 1)];
        Changed?.Invoke();
        return true;
    }

    public void Activate(Pane pane)
    {
        if (Active == pane || !all.Contains(pane)) return;
        Active = pane;
        Changed?.Invoke();
    }

    public void Navigate(Pane pane, string path)
    {
        if (pane.Path == path || !all.Contains(pane)) return;
        pane.Trail.Add(pane.Path);
        if (pane.Trail.Count > MaxTrail) pane.Trail.RemoveAt(0);
        (pane.Path, pane.Thread) = (path, null);
        Changed?.Invoke();
    }

    private const int MaxTrail = 100;

    /// <summary>
    /// Back in <paramref name="pane"/> (#wi259 n1007): the address it showed before; with none, a browser view off the board goes to the board. False when there is nowhere to go
    /// (a chat, or the board with no way back). #wi289 1.2: on a work item's page it is always the browser (the board address, drawn in the layout the pane last showed: its own options),
    /// never another item or a chat the pane showed before; the pane's trail is forgotten with it.
    /// </summary>
    public bool Back(Pane pane)
    {
        if (!all.Contains(pane) || pane.IsChat) return false;
        if (pane.Path.StartsWith("item/", StringComparison.Ordinal))
        {
            pane.Trail.Clear();
            (pane.Path, pane.Thread) = (BrowserHome, null);
            Changed?.Invoke();
            return true;
        }
        string to;
        if (pane.Trail.Count > 0) { to = pane.Trail[^1]; pane.Trail.RemoveAt(pane.Trail.Count - 1); }
        else if (pane.Path != BrowserHome) to = BrowserHome;
        else return false;
        if (to == pane.Path) return Back(pane);   // the same address twice in a row: further back
        (pane.Path, pane.Thread) = (to, null);
        Changed?.Invoke();
        return true;
    }

    /// <summary>The pane an item opened from a board or list in <paramref name="from"/> goes to: its right neighbour, else its left one, never a chat; with neither, that pane itself.</summary>
    public Pane ItemTarget(Pane from)
    {
        int at = all.IndexOf(from);
        if (all.Count == 1 || at < 0) return from;
        Pane? right = at + 1 < all.Count ? all[at + 1] : null, left = at > 0 ? all[at - 1] : null;
        return right is { IsChat: false } ? right : left is { IsChat: false } ? left : from;   // never into a chat pane (#wi255 1.2)
    }

    /// <summary>The pane's place, counting from 1.</summary>
    public int Number(Pane pane) => all.IndexOf(pane) + 1;
}
