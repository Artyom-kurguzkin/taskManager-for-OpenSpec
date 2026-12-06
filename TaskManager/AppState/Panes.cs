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
    /// <summary>#wi267: the board view the pane shows (board, list, calendar, analytics); the pane's own, so another pane on the same repository keeps its view. Null until chosen or until its board first draws (it takes the repository's saved view then).</summary>
    public string? View { get; internal set; }
    /// <summary>The repository's saved board options with this pane's view laid over them.</summary>
    public TaskManager.Components.Pages.BoardOptions Seen(TaskManager.Components.Pages.BoardOptions saved) => View is { } v ? saved with { View = v } : saved;
    /// <summary>The width the user dragged it to, in px (its share of the panes' row); null: an equal share.</summary>
    public double? Width { get; internal set; }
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

    /// <summary>Adds a pane to the right of the active one, showing the same page, and makes it active.</summary>
    public Pane Split()
    {
        string? view = Active.View;
        Pane added = Open(Active.Path);
        added.View = view;   // the same page: the same view
        return added;
    }

    /// <summary>The address a new browser view opens on: the board (#wi259 n1007: never the tracked pane's work item).</summary>
    public const string BrowserHome = "";

    /// <summary>The command palette's Browser view: a new pane on the board beside the tracked one (<see cref="Open"/>).</summary>
    public Pane OpenBrowser()
    {
        Pane added = Open(BrowserHome);
        added.View = BoardView;   // #wi267: whatever view the tracked pane shows
        return added;
    }

    /// <summary>The view a new browser view opens on.</summary>
    public const string BoardView = "board";

    /// <summary>#wi267: the pane shows another board view (the side menu's Board / List / Calendar); the other panes keep theirs.</summary>
    public void SetView(Pane pane, string view)
    {
        if (pane.View == view || !all.Contains(pane)) return;
        pane.View = view;
        Changed?.Invoke();
    }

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
    public void Restore(IReadOnlyList<(string Kind, double? Width, string? View)> layout)
    {
        if (layout.Count == 0) return;
        string start = Active.IsChat ? "" : Active.Path;
        List<Pane> panes = [];
        Pane? first = null;
        foreach ((string kind, double? width, string? view) in layout)
        {
            bool chat = kind == ChatKind;
            Pane pane = new(nextId++, chat ? ChatPath : first is null ? start : BrowserHome) { Width = width, View = chat ? null : view };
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
        pane.Path = path;
        Changed?.Invoke();
    }

    private const int MaxTrail = 100;

    /// <summary>
    /// Back in <paramref name="pane"/> (#wi259 n1007): the address it showed before; with none, a browser view off the board goes to the board. False when there is nowhere to go
    /// (a chat, or the board with no way back).
    /// </summary>
    public bool Back(Pane pane)
    {
        if (!all.Contains(pane) || pane.IsChat) return false;
        string to;
        if (pane.Trail.Count > 0) { to = pane.Trail[^1]; pane.Trail.RemoveAt(pane.Trail.Count - 1); }
        else if (pane.Path != BrowserHome) to = BrowserHome;
        else return false;
        if (to == pane.Path) return Back(pane);   // the same address twice in a row: further back
        pane.Path = to;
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
