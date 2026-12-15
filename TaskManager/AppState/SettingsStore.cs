using System.Text.Json;
using System.Text.Json.Nodes;
using OpenSpecStore;
using TaskManager.Components.Pages;

namespace TaskManager.AppState;

public sealed record AppSettings(
    string Theme = "light",               // a Helpers.Themes id (light, the default; dark; novita; ayu-mirage) or system; unknown applies as light
    string? LastRepo = null,
    string? Name = null,                  // null = use git user.name
    Dictionary<string, BoardOptions>? Boards = null,
    string? Editor = null,      // command used by "Edit in …"; null = ask next time
    List<string>? OpenRepos = null,    // repos open as tabs, in display order
    bool MenuLabels = true,            // #wi284: every menu entry ends with its key, [ay]; typing it picks the entry when the cursor is not in a field (on for a new user)
    List<string>? HiddenProjects = null,      // tabs taken off the board and list (by Key); the side menu brings them back
    List<string>? HiddenItems = null,         // work items taken off the board and list by the user (Key of the repository + "#" + the item's number): a view choice, never written into the repository
    List<string>? CollapsedProjects = null,   // tabs folded to their heading on the board (by Key)
    Dictionary<string, string>? PlansDirs = null,   // only what this computer had saved before the folder became a project setting (openspec/config.yaml plansDir); read until the project has one, cleared when it is saved there; missing = DevResources/plans
    Dictionary<string, string>? AttachmentsDirs = null,   // only what this computer had saved before the folder became a project setting (openspec/config.yaml); read until the project has one, cleared when it is saved there
    List<string>? OpenMenuSections = null,
    string? LogsDir = null,   // where the run logs, crash notes and freeze dumps go: an absolute folder; null = the app's own (Paths.Logs). Read before the settings are opened (PeekLogsDir)
    Dictionary<string, Dictionary<string, BoardOptions>>? Arrangements = null,   // per project (Key): the arrangements saved under a name, each a snapshot of the project's BoardOptions; null = none (also every file written before they existed)
    int? MenuWidth = null,         // the expanded side menu's width in px, as dragged; null = the default; read clamped to PanelWidths' limits
    int? RightPanelWidth = null,   // the right panel's width in px, the same
    List<string>? ChatKinds = null,    // #wi247 C6: the chat overlay's event-type filter (PromptFinder kinds); null = every kind
    List<string>? RightMenuSections = null,   // #wi255 1.3: the side menu's sections (MenuSectionHead's Sec) the user dragged to the right menu; null = every section on the left
    List<SavedPane>? PaneLayout = null,       // #wi255 1.2: the window's panes left to right (kind and width); null = one browser view
    Dictionary<string, string>? Shortcuts = null,    // #wi257 1.3: the keyboard shortcuts the user changed (Shortcuts.Defaults' id -> chord); null = every default
    bool ShowHints = true,              // #wi266: the hints footer (a hovered or focused control's data-hint); on for a new user
    bool WindowButtonsShown = false,   // #wi266: the footer said once where the window buttons went (the top-right corner, shown on hover)
    int? MenuZoom = null,        // #wi264: the side menu's zoom in percent (Ctrl +/- over it); null = 100%; read clamped to ZoomLevels' limits
    int? RightMenuZoom = null);  // #wi264: the right menu's, the same

/// <summary>A pane of the saved layout (#wi255 1.2): "browser" or "chat", its width in px as dragged (null: an equal share), (#wi267) its own board options and the repository (Key) they are for, and (#wi264) its zoom in percent (null: 100%).</summary>
public sealed record SavedPane(string Kind, double? Width = null, BoardOptions? Options = null, string? Repo = null, int? Zoom = null);

/// <summary>The widths the user can drag the side menu and the right panel to (#wi239), in px.</summary>
public static class PanelWidths
{
    public const int MenuMin = 180, MenuMax = 480, MenuDefault = 240, RightMin = 200, RightMax = 600, RightDefault = 280;
    public static int? Menu(int? width) => width is int w ? Math.Clamp(w, MenuMin, MenuMax) : null;
    public static int? Right(int? width) => width is int w ? Math.Clamp(w, RightMin, RightMax) : null;
}

/// <summary>
/// Per-user, per-computer settings in one JSON file (AppData/RepoTaskManager/settings.json by default): the theme, the name, and everything the user arranged for each project
/// (<see cref="BoardOptions"/>: view, grouping, sort, hidden columns, rows and projects, the list's column order and widths). Host-only, never repository data, never synced.
/// The user can move the file to a folder of their choice (<see cref="MoveTo"/>); a pointer file at the fixed default place remembers where, so a new build finds it.
/// </summary>
public sealed class SettingsStore
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RepoTaskManager", "settings.json");

    /// <summary>The pointer file: next to the default settings file, always, so any build finds the chosen folder from it.</summary>
    public static string DefaultPointerPath => Path.Combine(Path.GetDirectoryName(DefaultPath)!, PointerName);

    private const string PointerName = "settings-location.txt", FileName = "settings.json";

    private string path;
    private readonly string? pointer;       // where the chosen folder is written; null = no pointer (a test or a demo with its own file)
    private readonly string defaultPath;    // the file used when nothing was chosen

    /// <summary>A store on this file, with no pointer: moving it works, but nothing remembers where it went.</summary>
    public SettingsStore(string path) : this(path, null, path, null) { }

    private SettingsStore(string path, string? pointer, string defaultPath, string? notice)
    {
        this.path = path;
        this.pointer = pointer;
        this.defaultPath = defaultPath;
        Notice = notice;
        (current, bool read) = Load(path);
        unread = !read;
        ApplyPending();
    }

    /// <summary>Beside the settings file: what <see cref="Flush"/> kept when the file stayed held by another program through the exit. The next start uses it and writes it into the file.</summary>
    private string PendingPath => path + PendingSuffix;
    private const string PendingSuffix = ".pending";

    /// <summary>How long <see cref="Flush"/> waits at exit for another program to let go of the settings file before it keeps the change in <c>settings.json.pending</c> instead.</summary>
    internal TimeSpan FlushWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A pending file (see <see cref="PendingPath"/>) is newer than the settings file: its content is used and written into the file, then it goes. When the file cannot be written now
    /// the content is still used, and the pending file stays until a write succeeds (<see cref="Write"/> removes it).
    /// </summary>
    private void ApplyPending()
    {
        // Beside the file in use, and once beside the default place: a file kept there by an older build or a second program after the settings were moved (the pointer leads away from it). The older one first, so the newer wins.
        List<string> found = [PendingPath];
        if (!SamePath(defaultPath, path)) found.Add(defaultPath + PendingSuffix);
        foreach (string pending in found.Where(File.Exists).OrderBy(File.GetLastWriteTimeUtc))
        {
            Func<AppSettings, AppSettings>? change;
            try { change = ReadPending(pending); }
            catch (JsonException) { change = null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }   // held: the next start tries again
            if (change is null) { try { File.Delete(pending); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } continue; }   // not readable: nothing to apply
            Swap(change);   // while the file is unread this is one of the changes put on top of it at the first write
            applied.Add(pending);
        }
        if (applied.Count == 0 || unread) return;   // unread: the files stay until a write gets through (Write removes them)
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(current, Json));
            foreach (string pending in applied) File.Delete(pending);
            applied.Clear();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // held again: used from the pending file until a write gets through
    }

    /// <summary>The pending files this store has applied and not yet seen written into the settings file.</summary>
    private readonly List<string> applied = [];

    /// <summary>
    /// What a pending file changes: a whole snapshot (what <see cref="Flush"/> keeps from a store that had read its file) replaces the settings; one marked <see cref="PartialKey"/>
    /// (kept by a store that never could read its file) holds only what was changed, which goes on top of the file's own settings. Null when the file holds nothing.
    /// </summary>
    private static Func<AppSettings, AppSettings>? ReadPending(string pending)
    {
        if (JsonNode.Parse(File.ReadAllText(pending)) is not JsonObject saved) return null;
        if (saved.Remove(PartialKey)) return s => Overlay(s, saved);
        return saved.Deserialize<AppSettings>(Json) is AppSettings whole ? _ => whole : null;
    }

    /// <summary>Marks a pending file that holds only the changes made while the settings file could not be read (see <see cref="KeepPending"/>).</summary>
    private const string PartialKey = "_partial";

    /// <summary><paramref name="settings"/> with <paramref name="changes"/> on top: objects (a dictionary, a board's options) are merged key by key, anything else is replaced.</summary>
    private static AppSettings Overlay(AppSettings settings, JsonObject changes)
    {
        JsonObject target = JsonSerializer.SerializeToNode(settings, Json)!.AsObject();
        Merge(target, changes);
        return target.Deserialize<AppSettings>(Json) ?? settings;

        static void Merge(JsonObject into, JsonObject from)
        {
            foreach ((string key, JsonNode? value) in from)
                if (value is JsonObject inner && into[key] is JsonObject existing) Merge(existing, inner);
                else into[key] = value?.DeepClone();
        }
    }

    /// <summary>What <paramref name="after"/> holds that <paramref name="before"/> does not (objects compared key by key); a key that went is not said.</summary>
    private static JsonObject Changes(JsonObject before, JsonObject after)
    {
        JsonObject changed = [];
        foreach ((string key, JsonNode? value) in after)
        {
            before.TryGetPropertyValue(key, out JsonNode? was);
            if (JsonNode.DeepEquals(was, value)) continue;
            changed[key] = was is JsonObject w && value is JsonObject v ? Changes(w, v) : value?.DeepClone();
        }
        return changed;
    }

    /// <summary>
    /// The store the app starts with: the file in the folder the pointer names, else the default file. A pointer that cannot be used (unreadable, not a path, the folder or the
    /// settings file gone) falls back to the default file and <see cref="Notice"/> says so; no pointer at all is the normal case of a user who never moved the file.
    /// </summary>
    public static SettingsStore Open(string defaultPath, string pointerPath)
    {
        string? chosen = null, notice = null;
        if (File.Exists(pointerPath))
        {
            try
            {
                string folder = File.ReadAllText(pointerPath).Trim();
                string file = Path.Combine(folder, FileName);
                if (folder.Length == 0) notice = "The file that remembers where your settings are kept is empty";
                else if (!File.Exists(file)) notice = $"There is no settings file in {folder}, where they were moved";
                else chosen = file;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                notice = "The file that remembers where your settings are kept cannot be read";
            }
        }
        return new SettingsStore(chosen ?? defaultPath, pointerPath, defaultPath, notice is null ? null : notice + $"; the settings in {Path.GetDirectoryName(defaultPath)} are in use instead.");
    }

    /// <summary>The settings file in use.</summary>
    public string FilePath => path;

    /// <summary>Said on the Settings page when the chosen location could not be used and the default file is in use instead; null otherwise.</summary>
    public string? Notice { get; private set; }

    /// <summary>
    /// The settings as they are now: an immutable snapshot, swapped whole under <see cref="gate"/> by every change (#wi247 1.44: the window, the pool and the board's pause all change them,
    /// and a change read from one snapshot and written over another lost the other's).
    /// </summary>
    public AppSettings Current { get => current; private set => current = value; }
    private volatile AppSettings current;

    /// <summary>Held around each read-modify-write of <see cref="Current"/>: changes from any thread apply one after the other and none is lost. Never held while the file is written or <see cref="Changed"/> is raised.</summary>
    private readonly object gate = new();

    /// <summary>Applies <paramref name="change"/> to the newest snapshot atomically; returns the snapshots before and after.</summary>
    private (AppSettings Before, AppSettings After) Swap(Func<AppSettings, AppSettings> change)
    {
        lock (gate)
        {
            AppSettings before = current;
            current = change(before);
            if (unread) sinceUnread.Add(change);   // put on top of the file's own settings once it can be read
            return (before, current);
        }
    }

    /// <summary>
    /// #wi247 1.48: the settings file could not be read at the start (another program held it): <see cref="Current"/> began from the defaults, so writing it would put the defaults
    /// over the owner's settings. Until a read gets through, every write reads the file first (<see cref="ReadUnread"/>) and nothing is written over a file never read.
    /// </summary>
    private volatile bool unread;

    /// <summary>The changes made while <see cref="unread"/>, in order (guarded by <see cref="gate"/>): replayed over the file's content when it can be read.</summary>
    private readonly List<Func<AppSettings, AppSettings>> sinceUnread = [];

    /// <summary>
    /// Under <see cref="fileGate"/>: reads the file a store could not read at the start and makes its content the base, the changes made since on top. Throws the IO error when it is
    /// still held (the caller retries or keeps the changes aside); true when the settings changed by it.
    /// </summary>
    private bool ReadUnread()
    {
        if (!unread) return false;
        AppSettings onDisk = ReadOnce(path);
        lock (gate)
        {
            AppSettings rebuilt = onDisk;
            foreach (Func<AppSettings, AppSettings> change in sinceUnread) rebuilt = change(rebuilt);
            current = rebuilt;
            sinceUnread.Clear();
            unread = false;
        }
        Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(TaskManager.Helpers.AppLog.For<SettingsStore>(), "The settings file {Path} could be read at last; the changes made meanwhile were put on top of it", path);
        return true;
    }

    public event Action? Changed;

    /// <summary>How many times the settings file was written: a test checks that an arrow key saves once, after its pause, and an unchanged one never.</summary>
    public int Writes { get; private set; }

    private readonly object fileGate = new();
    private ITimer? saveLater;

    /// <summary>The clock the file's write waits on (<see cref="Update"/>, <see cref="UpdateSoon"/>): a test moves it by hand.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>How long a write that failed (another process holds the file) waits before it tries again.</summary>
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Changes the settings: <see cref="Current"/> changes and <see cref="Changed"/> is raised at once; the file is written on the pool by the one debounced writer (#wi247 1.45: every Settings-page
    /// control, closing and moving tabs and the board's arrangement wrote it on the window's thread). The app's exit calls <see cref="Flush"/>, so a write still pending then is not lost.
    /// </summary>
    public void Update(Func<AppSettings, AppSettings> change) => Apply(change, log: true);

    // What the log says of a change of the settings (#wi178: one ui line per user action): the settings the user chose. Which tabs are open, the last repository, the boards' arrangements (written by SaveBoard) and the menu's folds are no news.
    private static readonly System.Reflection.PropertyInfo[] Logged = [.. typeof(AppSettings).GetProperties().Where(p => p.Name is not ("LastRepo" or "OpenRepos" or "Boards" or "OpenMenuSections" or "CollapsedProjects" or "RightMenuSections" or "PaneLayout"))];

    private void Apply(Func<AppSettings, AppSettings> change, bool log)
    {
        (AppSettings before, AppSettings after) = Swap(change);
        WriteSoon(Time, TimeSpan.Zero);
        if (log)
            foreach (System.Reflection.PropertyInfo p in Logged)
            {
                object? was = p.GetValue(before), now = p.GetValue(after);
                if (JsonSerializer.Serialize(was) == JsonSerializer.Serialize(now)) continue;
                TaskManager.Helpers.UiLog.Action("Settings", "Update", p.Name is "Theme" or "MenuLabels" ? $"{p.Name}={now}" : p.Name);
            }
        Changed?.Invoke();
    }

    /// <summary>The one writer of the file: under <see cref="fileGate"/>, it writes the newest snapshot (taken inside the lock, so a write that waited its turn never puts an older one back).</summary>
    private void Write()
    {
        bool reread;
        lock (fileGate)
        {
            saveLater?.Dispose();   // this write holds everything a pending one would
            saveLater = null;
            reread = ReadUnread();   // a file never read is read first (still held: throws, and the caller tries again or keeps the changes aside)
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(current, Json));
            Writes++;
            foreach (string pending in applied.Append(PendingPath).Distinct().ToList())
                try { File.Delete(pending); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // what it kept is in the file now
            applied.Clear();
        }
        if (reread) Changed?.Invoke();   // the owner's own settings came in under the changes
    }

    /// <summary>The debounced write: the file follows on the pool after <paramref name="pause"/>; a newer call moves the pause on, and one write carries every change made meanwhile.</summary>
    private void WriteSoon(TimeProvider time, TimeSpan pause)
    {
        lock (fileGate)
        {
            saveLater?.Dispose();
            saveLater = time.CreateTimer(_ =>
            {
                try { Write(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { WriteSoon(time, Retry); }   // on the timer's thread an error would end the app: the file is held, so it tries again shortly (a newer change or the exit's Flush comes first)
            }, null, pause, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Moves the settings file to <paramref name="folder"/> (as settings.json) and uses it from now on; the pointer is written before the old file goes, so a restart finds it (moving back to the
    /// default folder removes the pointer). A folder that is not there, that already holds a settings.json, or that cannot be written leaves everything where it was.
    /// </summary>
    public (bool Success, string Message) MoveTo(string? folder)
    {
        string target;
        try { target = Path.Combine(Path.GetFullPath((folder ?? "").Trim()), FileName); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return (false, "That is not a folder."); }
        string targetFolder = Path.GetDirectoryName(target)!;
        if ((folder ?? "").Trim().Length == 0 || !Directory.Exists(targetFolder)) return (false, $"{(folder ?? "").Trim()} is not a folder that exists.");
        if (SamePath(target, path)) return (true, "The settings are already in that folder.");
        if (File.Exists(target)) return (false, $"There is already a {FileName} in {targetFolder}; choose another folder or take that file away.");
        try { lock (fileGate) ReadUnread(); }   // the old file goes after the move: one never read must be read first, or the owner's settings would be lost with it
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (false, $"The settings file is in use by another program and could not be read, so it was not moved: {e.Message}");
        }
        try
        {
            File.WriteAllText(target, JsonSerializer.Serialize(current, Json));
            if (pointer is not null)
            {
                try
                {
                    if (SamePath(target, defaultPath)) File.Delete(pointer);
                    else { Directory.CreateDirectory(Path.GetDirectoryName(pointer)!); File.WriteAllText(pointer, targetFolder); }
                }
                catch (Exception) { File.Delete(target); throw; }   // no pointer, no move: a restart would not find it
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (false, $"The settings could not be moved to {targetFolder}: {e.Message}");
        }
        string old = path;
        lock (fileGate) path = target;   // a write waiting its turn goes to the new file
        Notice = null;
        try { if (File.Exists(old + PendingSuffix)) File.Move(old + PendingSuffix, PendingPath, overwrite: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // a pending file goes with the settings: the next start (or the next write) finds it beside the file in use
        try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // a copy left behind is harmless: nothing reads it
        Changed?.Invoke();
        return (true, $"Moved to {targetFolder}.");
    }

    /// <summary>The side menu's saved width, inside the limits; null = the default.</summary>
    /// <summary>#wi257 1.3: the action's shortcut as the app writes it in a hint (Ctrl+N, Ctrl+Shift+&lt;): the user's, else the default.</summary>
    public string Chord(string action) => AppState.Shortcuts.Show(AppState.Shortcuts.Of(Current, action));

    public int? MenuWidth => PanelWidths.Menu(Current.MenuWidth);

    /// <summary>The right panel's saved width, inside the limits; null = the default.</summary>
    public int? RightPanelWidth => PanelWidths.Right(Current.RightPanelWidth);

    /// <summary>Saves the two widths the user dragged to (null = back to the default); nothing is written when they are what is saved.</summary>
    public void SavePanelWidths(int? menu, int? right)
    {
        menu = PanelWidths.Menu(menu); right = PanelWidths.Right(right);
        if (menu == MenuWidth && right == RightPanelWidth) return;
        Update(s => s with { MenuWidth = menu, RightPanelWidth = right });
    }

    /// <summary>#wi264: the side menu's zoom in percent, inside 50–200%; null = 100%.</summary>
    public int? MenuZoom => ZoomLevels.Clamp(Current.MenuZoom);

    /// <summary>#wi264: the right menu's zoom, the same.</summary>
    public int? RightMenuZoom => ZoomLevels.Clamp(Current.RightMenuZoom);

    /// <summary>#wi264: saves the two menus' zoom levels (null = 100%); nothing is written when they are what is saved.</summary>
    public void SaveMenuZooms(int? menu, int? right)
    {
        menu = ZoomLevels.Clamp(menu); right = ZoomLevels.Clamp(right);
        if (menu == MenuZoom && right == RightMenuZoom) return;
        Update(s => s with { MenuZoom = menu, RightMenuZoom = right });
    }

    /// <summary>Saves the folder the logs go to (null or empty = the app's own). It moves no file and does not switch the log: see <see cref="Helpers.AppLog.SwitchFolder"/>.</summary>
    public void SetLogsDir(string? folder) => Update(s => s with { LogsDir = string.IsNullOrWhiteSpace(folder) ? null : folder.Trim() });

    /// <summary>
    /// The logs folder saved in the settings file the app will open (the one the pointer names, else <paramref name="defaultPath"/>), read before the store is opened because the log starts first.
    /// Any trouble (no file, no pointer, not JSON) reads as none.
    /// </summary>
    public static string? PeekLogsDir(string defaultPath, string pointerPath)
    {
        try
        {
            string file = defaultPath;
            if (File.Exists(pointerPath) && File.ReadAllText(pointerPath).Trim() is { Length: > 0 } folder && File.Exists(Path.Combine(folder, FileName))) file = Path.Combine(folder, FileName);
            return PeekLogsDir(file);
        }
        catch (Exception) { return null; }
    }

    /// <summary>The logs folder saved in this settings file, or null when it has none or the file cannot be read.</summary>
    public static string? PeekLogsDir(string settingsFile)
    {
        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(settingsFile));
            return d.RootElement.TryGetProperty(nameof(AppSettings.LogsDir), out JsonElement v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
        }
        catch (Exception) { return null; }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    public BoardOptions Board(string repo)
    {
        BoardOptions? saved = Current.Boards?.GetValueOrDefault(Key(repo));
        BoardOptions o = saved ?? new BoardOptions();
        if (o.GroupBy == "bucket") o = o with { GroupBy = "feature" };   // "bucket" was a short-lived name for "feature"; keep those saved boards working
        // The list has its own groups and subgroups, flat until chosen. A list saved before it had them keeps the columns and rows it was grouped by.
        bool wasList = saved is { View: "list" };
        return o with { ListGroupBy = o.ListGroupBy ?? (wasList ? o.GroupBy : BoardModel.NoSwimlane), ListSwimlane = o.ListSwimlane ?? (wasList ? o.Swimlane : BoardModel.NoSwimlane) };
    }

    /// <summary>
    /// #wi267: the options <paramref name="pane"/> shows for <paramref name="repo"/>: its own. A pane with none yet, or with the ones of another repository, starts from the repository's saved options
    /// (the last used there): existing users keep what they had, and a pane that moves to another repository re-seeds, not keeping one set of options per (pane, repository).
    /// </summary>
    public BoardOptions Board(string repo, Pane pane)
    {
        string key = Key(repo);
        if (pane.Options is null || pane.OptionsRepo is not null && pane.OptionsRepo != key) (pane.Options, pane.OptionsRepo) = (Board(repo), key);
        pane.OptionsRepo ??= key;   // options a new browser view carried before it showed any repository
        return pane.Options;
    }

    // The saved arrangements follow the owner (#wi246): each is an arrangement-saved event in the project's log (openspec/changes/events.log), and the list is what that log folds to.
    // The Arrangements setting only holds what this computer saved before; MigrateToEvents writes those as events once and clears it.

    /// <summary>The names of the arrangements saved for the project, alphabetical.</summary>
    public IReadOnlyList<string> ArrangementNames(string repo) => [.. WorkItems.WorkItemsApi.Arrangements(repo).Keys.Order(StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Saves the project's arrangement as it is now under <paramref name="name"/> (spaces trimmed; a name already there, in any case, is the one updated). An empty name saves nothing.</summary>
    public void SaveArrangement(string repo, string name, BoardOptions? options = null)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        string existing = ArrangementNames(repo).FirstOrDefault(k => string.Equals(k, name, StringComparison.CurrentCultureIgnoreCase)) ?? name;
        if (WorkItems.WorkItemsApi.ArrangementSaved(repo, existing, JsonSerializer.Serialize(options ?? Board(repo), Json)) is not null) Changed?.Invoke();
    }

    /// <summary>Makes the saved arrangement the project's arrangement on screen (replacing it whole); false when the project has none by that name.</summary>
    public bool OpenArrangement(string repo, string name, Panes? panes = null, Pane? pane = null)
    {
        if (!WorkItems.WorkItemsApi.Arrangements(repo).TryGetValue(name, out string? json)) return false;
        BoardOptions? saved;
        try { saved = JsonSerializer.Deserialize<BoardOptions>(json, Json); }
        catch (JsonException) { return false; }   // an arrangement a newer version wrote that this one cannot read
        if (saved is null) return false;
        SaveBoard(repo, saved, panes, pane);
        return true;
    }

    public void DeleteArrangement(string repo, string name)
    {
        if (!WorkItems.WorkItemsApi.Arrangements(repo).ContainsKey(name)) return;
        if (WorkItems.WorkItemsApi.ArrangementDeleted(repo, name) is not null) Changed?.Invoke();
    }

    /// <summary>
    /// What this computer kept in its settings before it followed the owner becomes events, once: the arrangements saved for <paramref name="repo"/> are written as <c>arrangement-saved</c>, and its hidden work items as <c>hidden</c>
    /// (<see cref="WorkItems.WorkItemsApi.Hide"/>, so call this where <paramref name="repo"/> is the project the work items API reads). Written, they are cleared from the settings, so the next start has nothing to write.
    /// An entry of another project stays until that project is opened.
    /// </summary>
    public void MigrateToEvents(string repo)
    {
        string key = Key(repo);
        string prefix = key + "#";
        List<int> hidden = [.. (Current.HiddenItems ?? []).Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(k.AsSpan(prefix.Length), out _)).Select(k => int.Parse(k[prefix.Length..]))];
        Dictionary<string, BoardOptions>? arrangements = Current.Arrangements?.GetValueOrDefault(key);
        if (hidden.Count == 0 && arrangements is not { Count: > 0 }) return;
        foreach (int id in hidden) WorkItems.WorkItemsApi.Hide(id);   // an item that is gone (or already hidden) has nothing to write; the entry goes either way
        if (arrangements is { Count: > 0 }) WorkItems.WorkItemsApi.MigrateArrangements(repo, arrangements.ToDictionary(a => a.Key, a => JsonSerializer.Serialize(a.Value, Json)));
        Apply(s =>
        {
            Dictionary<string, Dictionary<string, BoardOptions>>? all = null;
            if (s.Arrangements is not null) { all = new(s.Arrangements); all.Remove(key); if (all.Count == 0) all = null; }
            return s with { HiddenItems = Normalise([.. (s.HiddenItems ?? []).Where(k => !k.StartsWith(prefix, StringComparison.Ordinal))]), Arrangements = all };
        }, log: false);
    }

    /// <summary>Saves the repository's options (the last used, the seed of a pane that has none) and, with a pane (#wi267), makes them that pane's own and saves the layout with them.</summary>
    public void SaveBoard(string repo, BoardOptions options, Panes? panes = null, Pane? pane = null)
    {
        if (panes is not null && pane is not null) panes.SetOptions(pane, repo, options);
        Update(s => s with { Boards = new Dictionary<string, BoardOptions>(s.Boards ?? []) { [Key(repo)] = options }, PaneLayout = panes is null ? s.PaneLayout : LayoutToSave(panes.Layout()) });
    }

    /// <summary>
    /// <see cref="SaveBoard"/> for the page's own arranging (an arrow key, a drop): <see cref="Current"/> changes at once, the file follows on the thread pool once the user paused
    /// for <paramref name="pause"/> (every call moves the pause on), and <see cref="Changed"/> is raised only when something besides the card and column order changed.
    /// The app calls <see cref="Flush"/> when it closes, so a pause still running then loses nothing.
    /// </summary>
    public void SaveBoardSoon(string repo, BoardOptions options, TimeProvider time, int pause = 250, Panes? panes = null, Pane? pane = null)
    {
        string key = Key(repo);
        BoardOptions? prior = pane?.Options;
        bool news = pane is not null && (prior is null || prior with { Order = options.Order } != options);   // #wi267: the pane's own options changed beyond the order
        if (panes is not null && pane is not null) panes.SetOptions(pane, repo, options);
        (AppSettings before, _) = Swap(s => s with { Boards = new Dictionary<string, BoardOptions>(s.Boards ?? []) { [key] = options }, PaneLayout = panes is null ? s.PaneLayout : LayoutToSave(panes.Layout()) });
        BoardOptions? was = before.Boards?.GetValueOrDefault(key);
        WriteSoon(time, TimeSpan.FromMilliseconds(pause));
        if (news || was is null || was with { Order = options.Order } != options) Changed?.Invoke();
    }

    /// <summary>
    /// <see cref="Update"/> for what the app itself records (#wi247 1.43: the project opened at start): the same single writer on the pool, with no ui log line. <see cref="Flush"/> writes one still pending.
    /// </summary>
    public void UpdateSoon(Func<AppSettings, AppSettings> change) => Apply(change, log: false);

    /// <summary>Writes a save still waiting (<see cref="Update"/>, <see cref="SaveBoardSoon"/>, or one retrying a held file) now, and cancels its timer; does nothing when none is pending. Called when the app closes.</summary>
    public void Flush()
    {
        lock (fileGate)
        {
            if (saveLater is null) return;
            // The window is closing: waiting here with short sleeps costs nothing. Another program (a backup, an editor) may hold the file; give it up to FlushWait.
            DateTime until = DateTime.UtcNow + FlushWait;
            for (; ; Thread.Sleep(100))
            {
                try { Write(); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (DateTime.UtcNow < until) continue;
                    KeepPending(e);
                    return;
                }
            }
        }
    }

    /// <summary>The file stayed held through the exit's wait: the newest settings go to <see cref="PendingPath"/>, which the next start applies. Nothing is thrown (the app is closing); a failure here is logged.</summary>
    private void KeepPending(Exception why)
    {
        try
        {
            saveLater?.Dispose();   // nothing retries after this: the process ends
            saveLater = null;
            // A store that never read its file keeps only its changes (on top of the defaults it began from): the next start puts them on the file's own settings, never the defaults over them.
            string kept;
            if (unread)
            {
                JsonObject changes = Changes(JsonSerializer.SerializeToNode(new AppSettings(), Json)!.AsObject(), JsonSerializer.SerializeToNode(current, Json)!.AsObject());
                changes.Insert(0, PartialKey, true);
                kept = changes.ToJsonString(Json);
            }
            else kept = JsonSerializer.Serialize(current, Json);
            File.WriteAllText(PendingPath, kept);
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(TaskManager.Helpers.AppLog.For<SettingsStore>(), why, "The settings file stayed in use by another program; the last change is kept in {Pending} and applied at the next start", PendingPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogError(TaskManager.Helpers.AppLog.For<SettingsStore>(), e, "The settings file stayed in use and {Pending} could not be written either; the last change is lost", PendingPath);
        }
    }

    public bool ProjectHidden(string repo) => Current.HiddenProjects?.Contains(Key(repo)) ?? false;
    // A work item is hidden by its own flag and a hidden/shown event (WorkItemsApi.Hide/Unhide), on every computer; the HiddenItems setting only holds what was hidden here before (MigrateToEvents).
    /// <summary>
    /// "Show all hidden": in one write (one <see cref="Changed"/>), the repositories' hidden work items and projects come back, the view's hidden columns, rows and grid columns come back,
    /// and the view's filters (contributor, period, changed, commit) return to their defaults, so nothing is left to keep a work item off the board.
    /// </summary>
    public void ShowAllHidden(IEnumerable<string> repos, string? viewRoot)
    {
        HashSet<string> keys = [.. repos.Select(Key)];
        Update(s =>
        {
            Dictionary<string, BoardOptions> boards = new(s.Boards ?? []);
            if (viewRoot is not null && boards.TryGetValue(Key(viewRoot), out BoardOptions? b))
            {
                BoardOptions d = new();
                boards[Key(viewRoot)] = b with { Hidden = null, Who = d.Who, Period = d.Period, Commit = d.Commit, ChangedFrom = null, ChangedTo = null, ChangedFromTime = null, ChangedToTime = null };
            }
            return s with
            {
                Boards = s.Boards is null ? null : boards,
                HiddenProjects = Normalise([.. (s.HiddenProjects ?? []).Where(k => !keys.Contains(k))]),
                HiddenItems = Normalise([.. (s.HiddenItems ?? []).Where(k => !keys.Any(r => k.StartsWith(r + "#", StringComparison.Ordinal)))]),
            };
        });
    }
    private static List<string>? Normalise(List<string> list) => list.Count == 0 ? null : [.. list.Distinct()];
    public bool ProjectCollapsed(string repo) => Current.CollapsedProjects?.Contains(Key(repo)) ?? false;
    public void ToggleProjectHidden(string repo) => Update(s => s with { HiddenProjects = Toggle(s.HiddenProjects, Key(repo)) });
    public bool MenuSectionOpen(string section) => Current.OpenMenuSections?.Contains(section) ?? false;
    public void ToggleMenuSection(string section) => Update(s => s with { OpenMenuSections = Toggle(s.OpenMenuSections, section) });
    /// <summary>#wi255 1.2: the window's panes as they are now; one browser view that never read its board options is the default and saves nothing.</summary>
    public void SavePaneLayout(IReadOnlyList<SavedPane> panes)
    {
        List<SavedPane>? layout = LayoutToSave(panes);
        if ((Current.PaneLayout ?? []).SequenceEqual(layout ?? [])) return;
        Update(s => s with { PaneLayout = layout });
    }
    private static List<SavedPane>? LayoutToSave(IReadOnlyList<SavedPane> panes) => panes.Count == 1 && panes[0].Kind != Panes.ChatKind && panes[0].Options is null && panes[0].Zoom is null ? null : [.. panes];
    /// <summary>#wi255 1.3: the section sits in the right menu (dragged there); otherwise in the left one.</summary>
    public bool MenuSectionOnRight(string section) => Current.RightMenuSections?.Contains(section) ?? false;
    /// <summary>Puts the section in the right menu or back in the left one (a drop on that menu); nothing changes when it is there already.</summary>
    public void SetMenuSectionSide(string section, bool right)
    {
        if (MenuSectionOnRight(section) == right) return;
        Update(s => s with { RightMenuSections = Normalise(Toggle(s.RightMenuSections, section)) });
    }
    public void ToggleProjectCollapsed(string repo) => Update(s => s with { CollapsedProjects = Toggle(s.CollapsedProjects, Key(repo)) });
    /// <summary>The repository-relative folder that holds plans, as it is written into the agent guide (forward slashes, no trailing slash).</summary>
    public const string DefaultPlansDir = "DevResources/plans";
    private string LegacyPlansDir(string repo) => Current.PlansDirs?.GetValueOrDefault(Key(repo)) ?? DefaultPlansDir;

    /// <summary>
    /// The folder plans are in. Reading order: the project's own (<c>x-rtm.plansDir</c> in openspec/config.yaml, so every computer that shares the project uses it), else
    /// <c>&lt;old files folder&gt;/plans</c> when the config still has the old one-folder key, else the one this computer had saved (the oldest layout), else
    /// <see cref="DefaultPlansDir"/>. Every reader of "the plans folder" asks here.
    /// </summary>
    public string PlansDir(string repo) => PlansDir(repo, Notes.NotesApi.ProjectPlansDir(repo), FilesDir(repo));

    /// <summary><see cref="PlansDir(string)"/> from the board configuration's snapshot, which holds what config.yaml said when it was last read: no file is opened (the window's thread asks).</summary>
    public string PlansDir(string repo, BoardConfigCache.BoardConfig config) => PlansDir(repo, config.ProjectPlansDir, config.ProjectFilesDir);

    private string PlansDir(string repo, string? project, string? files) => project ?? (files is string f ? f + "/" + PlansName : LegacyPlansDir(repo));

    /// <summary>What config.yaml of <paramref name="repo"/> says of the folders, read as they are now (on the pool, for <see cref="BoardConfigCache"/>): the plans folder, the old one-folder key and the attachments folder; each null when missing or not allowed.</summary>
    internal static (string? Plans, string? Files, string? Attachments) ReadProjectFolders(string repo) => (Notes.NotesApi.ProjectPlansDir(repo), FilesDir(repo), ProjectAttachmentsDir(repo));

    /// <summary>
    /// Saves the project's plans folder in openspec/config.yaml (<c>plansDir: &lt;folder&gt;</c> inside the x-rtm block; empty means <see cref="DefaultPlansDir"/>, which removes the line
    /// unless the old one-folder key is there, whose plans folder it would bring back) and clears the one this computer had kept. A folder that is not allowed, or a config.yaml
    /// that cannot be written, is refused and nothing changes. It does not move any file: see <see cref="Notes.NotesApi.MovePlans"/>.
    /// </summary>
    public (bool Success, string Message) SetPlansDir(string repo, string? dir)
    {
        (bool ok, string clean, string why) = string.IsNullOrWhiteSpace(dir) ? (true, DefaultPlansDir, "") : Notes.NotesApi.CheckAttachmentsDir(dir);
        if (!ok) return (false, why);
        string before = PlansDir(repo);
        (bool saved, string message) = WriteProjectKey(repo, PlansKey, clean == DefaultPlansDir && FilesDir(repo) is null ? null : clean);
        if (!saved) return (false, message);
        Update(s => s with { PlansDirs = WithDir(s.PlansDirs, repo, null, DefaultPlansDir) });   // also tells the app, which follows the new folder
        global::WorkItems.WorkItemsApi.PlansDirSet(repo, before, PlansDir(repo));   // the project's event: every computer that shares the project follows the folder
        return (true, "");
    }

    /// <summary>
    /// The repository-relative folder note attachments are copied to, under wi&lt;item&gt;/n&lt;note&gt;/ (forward slashes, no trailing slash). It is a project setting
    /// (<c>x-rtm.attachmentsDir</c> in the repository's openspec/config.yaml, so every computer that shares the project uses the same folder). Reading order: the project's
    /// value, else the one this computer had saved for the repository before it was a project setting, else the default. A value that is not allowed is skipped.
    /// </summary>
    public const string DefaultAttachmentsDir = OpenSpecStoreApi.DefaultAttachmentsDir;
    private const string AttachmentsKey = "attachmentsDir", PlansKey = "plansDir";

    /// <summary>The names of <c>images</c> and <c>plans</c> inside the old one-folder key (<c>x-rtm.filesDir</c>), which is still read for a repository that has it but never written.</summary>
    public const string ImagesName = "images", PlansName = "plans";

    /// <summary>The project's old one-folder key, or null when its config.yaml has none.</summary>
    private static string? FilesDir(string repo) => Notes.NotesApi.ProjectFilesDir(repo);

    /// <summary>
    /// The folder the attachments (images) are in: the project's own (<c>x-rtm.attachmentsDir</c>), else <c>&lt;old files folder&gt;/images</c> when the config still has the old
    /// one-folder key, else this computer's (the oldest layout), else the default. It is the folder that is git-ignored and synced with the board storage. Every reader of
    /// "the attachments folder" asks here.
    /// </summary>
    public string AttachmentsDir(string repo) => AttachmentsDir(repo, ProjectAttachmentsDir(repo), FilesDir(repo));

    /// <summary><see cref="AttachmentsDir(string)"/> from the board configuration's snapshot: no file is opened (the window's thread asks).</summary>
    public string AttachmentsDir(string repo, BoardConfigCache.BoardConfig config) => AttachmentsDir(repo, config.ProjectAttachmentsDir, config.ProjectFilesDir);

    private string AttachmentsDir(string repo, string? project, string? filesDir)
    {
        if (project is not null) return project;
        if (filesDir is string files) return files + "/" + ImagesName;
        string? mine = Current.AttachmentsDirs?.GetValueOrDefault(Key(repo));
        return mine is not null && Notes.NotesApi.CheckAttachmentsDir(mine) is { Ok: true } c ? c.Dir : DefaultAttachmentsDir;
    }

    private static string? ProjectAttachmentsDir(string repo)
    {
        string value = OpenSpecStoreApi.ReadConfigSection<string>(AttachmentsKey, repo).Value ?? "";   // unreadable or locked reads as none: the next level answers
        return value.Trim().Length > 0 && Notes.NotesApi.CheckAttachmentsDir(value) is { Ok: true } c ? c.Dir : null;
    }

    /// <summary>
    /// Saves the project's attachments folder in openspec/config.yaml (<c>attachmentsDir: &lt;folder&gt;</c> inside the x-rtm block; the default removes the line, unless the old
    /// one-folder key is there, whose images folder it would bring back) and clears the one this computer had kept for the repository. A folder that is not allowed, or a config.yaml that cannot be written, is refused and nothing changes.
    /// It does not move any file: see <see cref="Notes.NotesApi.MoveAttachments"/>.
    /// </summary>
    public (bool Success, string Message) SetAttachmentsDir(string repo, string? dir)
    {
        (bool ok, string clean, string why) = Notes.NotesApi.CheckAttachmentsDir(dir);
        if (!ok) return (false, why);
        string before = AttachmentsDir(repo);
        (bool saved, string message) = WriteProjectKey(repo, AttachmentsKey, clean == DefaultAttachmentsDir && FilesDir(repo) is null ? null : clean);
        if (!saved) return (false, message);
        Update(s => s with { AttachmentsDirs = WithDir(s.AttachmentsDirs, repo, null, DefaultAttachmentsDir) });   // also tells the app, which follows the new folder
        global::WorkItems.WorkItemsApi.AttachmentsDirSet(repo, before, AttachmentsDir(repo));   // the project's event: every computer that shares the project follows the folder
        return (true, "");
    }

    private static (bool Success, string Message) WriteProjectKey(string repo, string key, string? dir) => OpenSpecStoreApi.WriteConfigValue(key, dir, repo);   // only that key

    private static Dictionary<string, string>? WithDir(Dictionary<string, string>? dirs, string repo, string? dir, string fallback)
    {
        string clean = (dir ?? "").Trim().Replace('\\', '/').Trim('/');
        Dictionary<string, string> copy = new(dirs ?? []);
        if (clean.Length == 0 || clean == fallback) copy.Remove(Key(repo)); else copy[Key(repo)] = clean;
        return copy.Count == 0 ? null : copy;
    }

    private static List<string> Toggle(List<string>? list, string key) => list?.Contains(key) == true ? list.Where(k => k != key).ToList() : [.. list ?? [], key];

    internal static string Key(string repo) => Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>How long the start waits for another program (a backup, an editor, an antivirus scan) to let go of the settings file before it starts with the defaults.</summary>
    internal static TimeSpan LoadWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The saved settings. A file held by another program is read again every 100 ms for <see cref="LoadWait"/>; still held, the store starts with the defaults (the pending file, if there is one, is applied
    /// after this) and says so in the log, and never fails; Read is false then, and no write goes over the file before it was read (#wi247 1.48, see <see cref="unread"/>). A file that is not JSON starts fresh.
    /// </summary>
    private static (AppSettings Settings, bool Read) Load(string path)
    {
        DateTime until = DateTime.UtcNow + LoadWait;
        for (; ; Thread.Sleep(100))
        {
            try { return (ReadOnce(path), true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow < until) continue;
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(TaskManager.Helpers.AppLog.For<SettingsStore>(), e, "The settings file {Path} stayed in use by another program; starting with the default settings, and the file is read again before anything is written to it", path);
                return (new(), false);
            }
        }
    }

    /// <summary>One read of the file: no file is the defaults, a file that is not JSON starts fresh rather than refuse to open; a held file throws.</summary>
    private static AppSettings ReadOnce(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }
}
