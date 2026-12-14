using OpenSpecStore;
using TaskManager.Helpers;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.AppState;

/// <summary>
/// The work items of each open repository. The list is assembled once per OpenSpecStore content version (own write, outside edit or repo switch), repository session,
/// commit and contributor source, and each change folder is parsed only when its files changed (name, size and modified time of each, from one directory pass that reads no file)
/// or the app wrote in it: the others keep their objects. A folder read again that says the same keeps its old item, so nothing that shows it redraws.
/// The module (WorkItems) parses a folder and applies its rules; what is kept, and until when, is decided here.
/// </summary>
public static partial class ItemsCache
{
    /// <summary>One change folder as last read: what its files looked like, what was parsed from them, and the item it showed as the last time (kept while nothing it came from moved).</summary>
    internal sealed class Folder(string dir, bool archived, string fingerprint, FolderRead read, bool racy)
    {
        internal readonly string Dir = dir;
        internal readonly bool Archived = archived;
        internal readonly string Fingerprint = fingerprint;

        /// <summary>What was parsed from the folder; of an archived folder, its head only (#wi254 2.16: <see cref="WorkItemsApi.Head"/>).</summary>
        internal readonly FolderRead Read = read;

        /// <summary>
        /// An archived folder read from its files in this run whose whole item the index database does not hold yet: what its commit writes; let go once written (#wi254 2.16). Null for an open
        /// folder, and for an archived one the database holds.
        /// </summary>
        internal FolderRead? Full;

        /// <summary>A file of the folder had a modified time within <see cref="Stamps.Slack"/> of the moment the folder was read: an edit after that read can share its size and time, so the folder is read once more, later (racy-git).</summary>
        internal readonly bool Racy = racy;

        private int maxNote = -1;

        /// <summary>The highest <c>notes/n&lt;N&gt;.md</c> number in the folder, from the stamp paths of its fingerprint (no file read); 0 when none. Worked out once per folder object.</summary>
        internal int MaxNote
        {
            get
            {
                if (maxNote >= 0) return maxNote;
                int max = 0;
                foreach (string line in Fingerprint.Split('\n'))
                {
                    if (!line.StartsWith("notes/n", StringComparison.OrdinalIgnoreCase)) continue;
                    int bar = line.IndexOf('|');
                    string name = bar < 0 ? line : line[..bar];
                    if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(7, name.Length - 10), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n)) max = Math.Max(max, n);
                }
                return maxNote = max;
            }
        }

        private string? notesLook;

        /// <summary>The look of the folder's notes (<c>n*.md|size|ticks</c> lines of notes/), from its fingerprint: what the persisted index compares its notes rows with (#wi254 C8b). Worked out once.</summary>
        internal string NotesLook => notesLook ??= IndexDb.NotesLook(Fingerprint);

        private WorkItem? shown;
        private FolderRead? shownOf;
        private (int Id, string Token, int Epoch, string Statuses) shownFor;

        internal WorkItem Show(int id, string token, int epoch, string statusKey, Func<WorkItem> present)
        {
            if (shown is null || !ReferenceEquals(shownOf, Read) || shownFor != (id, token, epoch, statusKey))
            {
                shown = present();
                shownOf = Read;
                shownFor = (id, token, epoch, statusKey);
            }
            return shown;
        }

        /// <summary>The same folder with a new fingerprint: what was parsed says the same, so the item and its memo stay.</summary>
        internal Folder WithFingerprint(string fingerprint, bool racy)
        {
            Folder f = new(Dir, Archived, fingerprint, Read, racy) { shown = shown, shownOf = shownOf, shownFor = shownFor, Full = Full };
            return f;
        }

        /// <summary>The folder as the board keeps it: an archived one as its head (the whole read kept for the index's commit when a database will take it), an open one as it is.</summary>
        internal static Folder Kept(string dir, bool archived, string fingerprint, FolderRead read, bool racy, bool toCommit)
        {
            if (!archived) return new Folder(dir, archived, fingerprint, read, racy);
            FolderRead head = new() { Dir = read.Dir, Archived = true, StoredId = read.StoredId, Item = WorkItemsApi.Head(read.Item) };
            return new Folder(dir, archived, fingerprint, head, racy) { Full = toCommit ? read : null };
        }
    }

    /// <summary>What one repository's work items were read from, and the board assembled from it.</summary>
    internal sealed class Entry
    {
        internal long Generation;
        internal long Version = -1;

        /// <summary>The store's count of outside changes when this was read: while it holds, the only changes since are the app's own writes (see <see cref="Patched"/>).</summary>
        internal long Outside = -1;
        internal string Git = "";
        internal int Epoch = -1;

        /// <summary>How far into OpenSpecStore's record of the app's own writes this cache has looked.</summary>
        internal long Cursor;

        internal List<Folder> Folders = [];
        internal IReadOnlyList<string> Statuses = [];

        /// <summary>The board was painted from the saved index and no listing has checked it yet (<see cref="Verify"/> does).</summary>
        internal bool Unverified;

        /// <summary>Folders were read, changed or dropped since the index was last saved or loaded.</summary>
        internal bool Dirty;

        internal BoardRead? Board;
        internal IReadOnlyList<WorkItem> Visible = [];

        /// <summary>The number each folder of <see cref="Folders"/> shows (the same order: open and archived).</summary>
        internal IReadOnlyList<int> Ids = [];

        /// <summary>The first read is not done: folders are left to read, a batch per writer command (#wi254 2.16, a cold start of a large board).</summary>
        internal bool Partial;
    }

    internal sealed class State
    {
        public readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
        public readonly object Gate = new();

        /// <summary>
        /// The repositories whose start paints from the index database right now (under <see cref="Gate"/>), with the thread that paints: a first read of one waits for the paint instead of
        /// overtaking it (#wi254 2.19: a slow paint lost to the 5 s timer's reconcile, which read the board in batches and rewrote the whole database).
        /// </summary>
        public readonly Dictionary<string, (ManualResetEventSlim Done, int Thread)> Painting = new(StringComparer.OrdinalIgnoreCase);
        public int Loads, FolderReads, Passes, Patches;

        /// <summary>A test seam: the look-ups made in the index of the paths the app wrote (<see cref="Touched"/>), so a test proves a pass is linear, not folders times paths.</summary>
        public int TouchedSteps;

        /// <summary>The time a read is stamped with (a test sets it: a folder is "racy" when a file's modified time is within a few milliseconds of it).</summary>
        public Func<DateTime> Clock = () => DateTime.UtcNow;

        /// <summary>Where the index of each repository is kept between runs; null = nowhere (the tests' default: only the app, and a test about the index, set it).</summary>
        public string? IndexFolder;

        /// <summary>Per project: the FolderStamp the last duplicate-number scan saw.</summary>
        public readonly Dictionary<string, string> Scans = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Per project: the digest of the note files' stamps the last notes repair left (#wi254 2.12).</summary>
        public readonly Dictionary<string, string> NotesSettled = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Per project: what the saved index said of the last repairs (the folder stamp, the notes digest), the fallback when this run has repaired nothing yet (#wi254 2.12).</summary>
        public readonly Dictionary<string, (string? Scanned, string? Notes)> SavedRepairs = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>A test seam: called with the change folder before it is read from disk (a test makes the read slow by blocking here). Null in the app.</summary>
        public Action<string>? Reading;

        /// <summary>
        /// What each repository's board was the last time it was assembled, with the versions it was assembled at: what <see cref="Snapshot"/> answers with one dictionary read, no lock and no file.
        /// Written only under <see cref="Gate"/> by the routine that assembles the board.
        /// </summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, Published> Published = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The background update of each repository: at most one runs, and one more is asked for while it runs.</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, Updater> Updaters = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where the background update runs: the thread pool. A test can queue it instead.</summary>
        public Func<Action, Task> Background = work => Task.Run(work);

        /// <summary>Per repository: the highest work-item and note numbers the shared counters were last raised to (or found at), so an update that brought no higher number touches no counter file.</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Item, int Note)> Raised = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>A pass that found something new ran for a caller that holds another cache's lock (the notes): <see cref="Caches.Landed"/> is raised by that caller once it let go.</summary>
        public int LandedLater;

        /// <summary>Archived items read whole lately (#wi254 2.16), by their folder object: at most <see cref="WholeBound"/>, the one used longest ago goes.</summary>
        public readonly Dictionary<Folder, (WorkItem Item, long Used)> Wholes = new(ReferenceEqualityComparer.Instance);
        public long WholeUse;

        /// <summary>The folders and looks a first read in batches took (#wi254 2.16), with the store's versions they hold for; null when no read is in batches.</summary>
        public (string Changes, long Version, long Outside, List<(string Dir, bool Archived)> Folders, Dictionary<string, Look> Looks)? Batched;

        /// <summary>When a batch of a first read last told the pages (Environment.TickCount64).</summary>
        public long PartialLanding;

        /// <summary>Per repository: the last page of archived items handed out, with the board and the count it was made for (the same list again while nothing moved).</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, (IReadOnlyList<WorkItem> Heads, int Take, IReadOnlyList<WorkItem> Items)> ArchivedPages = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How many archived items read whole are kept for the next ask.</summary>
    internal const int WholeBound = 64;

    /// <summary>
    /// One published board: the items, the visible ones, and the store's version, outside version, git's watcher version and the contributor epoch it was assembled at; with the highest work-item number
    /// (stored ids, archived included) and note number (the stamp paths <c>notes/n&lt;N&gt;.md</c>) it holds, which the id allocator reads instead of the files (#wi254 C1).
    /// </summary>
    internal sealed record Published(long Generation, long Version, long Outside, long Head, int Epoch, BoardRead Board, IReadOnlyList<WorkItem> Visible, int MaxItemId = 0, int MaxNoteId = 0, int MaxStoredItemId = 0,
        bool Partial = false, IReadOnlyDictionary<string, Folder>? ArchivedByDir = null);

    internal sealed class Updater
    {
        public int Running, Again;
    }

    private static readonly BoardRead Nothing = new([], []);

    /// <summary>How many times the board was assembled again (a test counts them).</summary>
    public static int Loads => Caches.S.Items.Loads;

    /// <summary>How many change folders were looked at in full and read again, because their files looked different or the app wrote in them (a test counts them).</summary>
    public static int FolderReads => Caches.S.Items.FolderReads;

    /// <summary>
    /// The visible work items of the repository in scope (hidden ones too with <paramref name="includeHidden"/>); the same list instance while nothing moved. Never waits and never walks the change
    /// folders (see <see cref="Board"/>): after a change from outside it answers with the last board and the pass runs on the pool (#wi247 1.42).
    /// </summary>
    public static IReadOnlyList<WorkItem> All(bool includeHidden = false)
    {
        BoardRead board = Board();
        if (includeHidden) return board.Items;
        State s = Caches.S.Items;
        return s.Published.TryGetValue(OpenSpecStoreApi.RepoRoot ?? "", out Published? p) && ReferenceEquals(p.Board, board) ? p.Visible : [.. board.Items.Where(w => !w.Hidden)];
    }

    /// <summary>One work item of the repository in scope, from <see cref="Board"/> (never waits, never walks the change folders); an archived one read whole (#wi254 2.16: from the index database).</summary>
    public static WorkItem? Get(int id)
    {
        BoardRead board = Board();
        return board.Items.FirstOrDefault(w => w.Id == id) ?? (board.Archived.FirstOrDefault(w => w.Id == id) is { } head ? Whole(head) ?? head : null);
    }

    /// <summary>An open item, or the head of an archived one (number, title, dates, dependencies): what a list of links shows, with nothing read (#wi254 2.16).</summary>
    public static WorkItem? GetOrHead(int id)
    {
        BoardRead board = Board();
        return board.Items.FirstOrDefault(w => w.Id == id) ?? board.Archived.FirstOrDefault(w => w.Id == id);
    }

    /// <summary>
    /// The archived item of <paramref name="head"/> whole (subtasks, tests, features; never its description or worklog), for the repository in scope: the last ones read are kept (64); else as the index
    /// database holds it with the folder's look (a read-only connection, no board file opened), else from its folder. Null when the board holds no such archived folder.
    /// </summary>
    internal static WorkItem? Whole(WorkItem head)
    {
        State s = Caches.S.Items;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        if (!s.Published.TryGetValue(root, out Published? p) || p.ArchivedByDir?.GetValueOrDefault(head.Path) is not Folder f) return null;
        lock (s.Wholes)
            if (s.Wholes.TryGetValue(f, out var kept)) { s.Wholes[f] = (kept.Item, ++s.WholeUse); return kept.Item.Id == head.Id ? kept.Item : kept.Item with { Id = head.Id }; }
        FolderRead? read = f.Full;
        if (read is null && IndexDb.Of(root)?.Whole(f.Dir, f.Fingerprint) is WorkItem saved)
            read = new FolderRead { Dir = f.Dir, Archived = true, StoredId = f.Read.StoredId, Item = WorkItemsApi.Restore(saved with { Path = f.Dir }) };
        read ??= WorkItemsApi.ReadFolder(f.Dir, archived: true);
        if (read is null) return null;
        WorkItem whole = WorkItemsApi.Present(read, head.Id, WorkItemsApi.GetStatuses(), WorkItemsApi.ContributorSource());
        lock (s.Wholes)
        {
            s.Wholes[f] = (whole, ++s.WholeUse);
            if (s.Wholes.Count > WholeBound) s.Wholes.Remove(s.Wholes.MinBy(w => w.Value.Used).Key);
        }
        return whole;
    }

    /// <summary>
    /// The archived items of <paramref name="root"/> the Completed column shows (#wi254 2.16): the <paramref name="take"/> changed last, whole (no body), read from the index database when they are
    /// shown (never held by the board), and how many there are. The same list again while the board and the count are the same.
    /// </summary>
    internal static (IReadOnlyList<WorkItem> Items, int Total) Archived(string root, int take)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(root);
        State s = Caches.S.Items;
        string key = OpenSpecStoreApi.RepoRoot ?? root;
        BoardRead board = Board();
        IReadOnlyList<WorkItem> heads = board.Archived;
        if (s.ArchivedPages.TryGetValue(key, out var page) && page.Take == take && (ReferenceEquals(page.Heads, heads) || SameList(page.Heads, heads))) return (page.Items, heads.Count);   // a write to an open item: the same page
        List<WorkItem> shown = [.. heads.OrderByDescending(w => w.Modified).ThenByDescending(w => w.Id).Take(take)];
        IReadOnlyDictionary<string, WorkItem>? many = shown.Count > WholeBound ? Wholes(key, shown) : null;   // many at once (the analytics): one query, not one each
        IReadOnlyList<WorkItem> items = [.. shown.Select(h => many?.GetValueOrDefault(h.Path) ?? Whole(h) ?? h)];
        s.ArchivedPages[key] = (heads, take, items);
        return (items, heads.Count);
    }

    /// <summary>
    /// <see cref="Archived"/> for the window's thread (#wi254 2.19): the page it read last when the board's archived items and <paramref name="take"/> are the same, an empty page when there are none;
    /// null when it must be read (on the pool, by <see cref="Archived"/>). Never opens the index database or a file.
    /// </summary>
    internal static (IReadOnlyList<WorkItem> Items, int Total)? ArchivedHeld(string root, int take)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(root);
        string key = OpenSpecStoreApi.RepoRoot ?? root;
        IReadOnlyList<WorkItem> heads = Board().Archived;
        if (heads.Count == 0) return ([], 0);
        return Caches.S.Items.ArchivedPages.TryGetValue(key, out var page) && page.Take == take && (ReferenceEquals(page.Heads, heads) || SameList(page.Heads, heads)) ? (page.Items, heads.Count) : null;
    }

    /// <summary>The archived items of <paramref name="heads"/> the index database holds with their folder's look, whole, in one query (by folder path); the others are not in it.</summary>
    private static Dictionary<string, WorkItem> Wholes(string root, IReadOnlyList<WorkItem> heads)
    {
        Dictionary<string, WorkItem> found = new(StringComparer.OrdinalIgnoreCase);
        if (IndexDb.Of(root) is not IndexDb db || !Caches.S.Items.Published.TryGetValue(root, out Published? p) || p.ArchivedByDir is not { } folders) return found;
        IReadOnlyList<string> statuses = WorkItemsApi.GetStatuses();
        var git = WorkItemsApi.ContributorSource();
        Dictionary<string, WorkItem> byPath = heads.GroupBy(h => h.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach ((string dir, WorkItem saved) in db.Wholes(heads.Select(h => folders.GetValueOrDefault(h.Path)).OfType<Folder>().Select(f => (f.Dir, f.Fingerprint))))
            if (folders.GetValueOrDefault(dir) is Folder f && byPath.GetValueOrDefault(dir) is { } head)
                found[dir] = WorkItemsApi.Present(new FolderRead { Dir = dir, Archived = true, StoredId = f.Read.StoredId, Item = WorkItemsApi.Restore(saved with { Path = dir }) }, head.Id, statuses, git);
        return found;
    }

    /// <summary>Whether the first read of <paramref name="root"/> is still in batches (#wi254 2.16).</summary>
    internal static bool Partial(string root) => Caches.S.Items.Published.TryGetValue(IndexDb.Key(root), out Published? p) && p.Partial;

    /// <summary>How many items the bodies cache holds at most (descriptions, events and notes of the items used last); the one used longest ago makes room.</summary>
    public static int BodyBound => BodyCache.Bound;

    /// <summary>How many items the bodies cache holds now (a test counts them).</summary>
    public static int BodyCount => Caches.S.Bodies.Count;

    /// <summary>
    /// The description (proposal body) of an item: read when a page asks, kept for the items used last, and read again only when proposal.md's size or modified time differ from what was read
    /// (or it was read within a few milliseconds of its time, see <see cref="Stamps"/>).
    /// </summary>
    public static string Description(int id)
    {
        if (Get(id) is not WorkItem item) return "";
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        ItemBodies bodies = Caches.S.Bodies.Of(root, id);
        (string stamp, long newest) = Stamps.Of(Path.Combine(item.Path, "proposal.md"));
        if (bodies.Description is { } held && held.Holds(generation, stamp)) return held.Value;
        DateTime readAt = Caches.S.Items.Clock();   // taken before reading, so a write during the read shows as racy
        if (newest > 0 && IndexDb.Of(root)?.Description(item.Path, StampOf(stamp)) is string kept) { bodies.Description = new(generation, stamp, newest, readAt, kept); return kept; }   // as the persisted index read it, with this look (#wi254 C8)
        string text = WorkItemsApi.ReadDescription(id);
        bodies.Description = new(generation, stamp, newest, readAt, text);
        return text;
    }

    /// <summary>The worklog events of an item: read when a page asks, kept for the items used last and read again only when events.log's size or modified time differ; an equal list keeps its instance.</summary>
    public static IReadOnlyList<WorkItemEvent> Events(int id)
    {
        if (Get(id) is not WorkItem item) return [];
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        ItemBodies bodies = Caches.S.Bodies.Of(root, id);
        (string stamp, long newest) = Stamps.Of(Path.Combine(item.Path, "events.log"));
        if (bodies.Events is { } held && held.Holds(generation, stamp)) return held.Value;
        DateTime readAt = Caches.S.Items.Clock();
        IReadOnlyList<WorkItemEvent> read = Same.Keep(bodies.Events?.Value, (newest > 0 ? IndexDb.Of(root)?.Events(item.Path, StampOf(stamp)) : null)?.Where(e => e.Kind != "sync").ToList() ?? WorkItemsApi.ReadEvents(id));   // the persisted index's, while events.log has the look it was read with (#wi254 C8); it may still hold the "sync" lines it was built with (#wi251)
        bodies.Events = new(generation, stamp, newest, readAt, read);
        return read;
    }

    /// <summary>The <c>size|ticks</c> end of a stamp of <see cref="Stamps.Of"/> (what the persisted index compares).</summary>
    private static string StampOf(string stamp)
    {
        int ticks = stamp.LastIndexOf('|'), size = stamp.LastIndexOf('|', ticks - 1);
        return size < 0 ? stamp : stamp[(size + 1)..];
    }

    /// <summary>What the board was the last time it was read, without reading it again (null before the first read, or after the repository was reopened). No lock: the published board.</summary>
    public static BoardRead? LastSeen()
    {
        State s = Caches.S.Items;
        return s.Published.TryGetValue(OpenSpecStoreApi.RepoRoot ?? "", out Published? p) && p.Generation == OpenSpecStoreApi.RepoGeneration ? p.Board : null;
    }

    /// <summary>
    /// The board as the index last published it, for the window's thread: one dictionary read, no lock, no listing, no file (#wi247 1.42; plan single-writer-index C2: readers never build the index).
    /// When it may be behind (a write, an outside change, a git change or nothing assembled yet), <see cref="Current()"/> runs on the pool and <see cref="Caches.Landed"/> is raised when it brought something
    /// new, so the pages read again. Empty before the first assembly.
    /// </summary>
    public static BoardRead Snapshot()
    {
        State s = Caches.S.Items;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        bool held = s.Published.TryGetValue(root, out Published? last) && last.Generation == generation;
        if (!held || Behind(root, last!)) Schedule(s, root);
        return held ? last!.Board : Nothing;
    }

    /// <summary>
    /// The board of the repository in scope for any reader that must not wait (the pages, on the window's thread or the pool): the published board while nothing moved; the folders the app itself wrote are
    /// patched in here (so a page reads its own write; the store hands the written text, the other folders are not looked at). A change from outside, which names no folder, is not looked for here: the last
    /// board answers and every folder is stamped by <see cref="Current()"/> on the pool (<see cref="Caches.Landed"/> follows). A pass running elsewhere is not waited for. The first read of a repository assembles it here.
    /// </summary>
    public static BoardRead Board()
    {
        State s = Caches.S.Items;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        if (!s.Published.TryGetValue(root, out Published? last) || last.Generation != generation) return Current();   // nothing assembled yet (the app's start and Open assemble it first)
        if (!Behind(root, last)) return last.Board;
        bool gate = false;
        try
        {
            Monitor.TryEnter(s.Gate, ref gate);
            if (!gate) { Schedule(s, root); return last.Board; }   // the pass holds the index: what it published last, and the update follows
            return Update(s, walk: false, out _);
        }
        finally { if (gate) Monitor.Exit(s.Gate); }
    }

    /// <summary>
    /// The board of the repository in scope as the files are now: the one update routine. The app's own writes are patched in; a change from outside, or a board painted from the saved index, is a pass:
    /// every change folder is stamped (one listing) and only the ones that differ are read. What the module and the tools read (they run on the pool and must see an outside edit), and what the background
    /// update runs. Raises <see cref="Caches.Landed"/> when a pass found what the published board lacked.
    /// </summary>
    public static BoardRead Current() => Current(tell: true);

    /// <summary><see cref="Current()"/> for a caller that holds another cache's lock (<paramref name="tell"/> false): what landed is left for it to tell (<see cref="TakeLanded"/>).</summary>
    internal static BoardRead Current(bool tell)
    {
        State s = Caches.S.Items;
        BoardRead board;
        bool landed;
        AwaitPaint(s, OpenSpecStoreApi.RepoRoot ?? "");
        lock (s.Gate) board = Update(s, walk: true, out landed);
        RaiseCounters(s, OpenSpecStoreApi.RepoRoot ?? "");
        if (landed && Partial(OpenSpecStoreApi.RepoRoot ?? "") && Environment.TickCount64 - Interlocked.Read(ref s.PartialLanding) < 1000) landed = false;   // a first read in batches is drawn as it comes in, once a second (#wi254 2.16)
        else if (landed && Partial(OpenSpecStoreApi.RepoRoot ?? "")) Interlocked.Exchange(ref s.PartialLanding, Environment.TickCount64);
        if (landed)
        {
            if (tell) Caches.RaiseLanded();   // pages that drew the snapshot from before the pass read again
            else Interlocked.Exchange(ref s.LandedLater, 1);
        }
        return board;
    }

    /// <summary>
    /// The highest number of a counter (<see cref="OpenSpecStoreApi.ItemCounter"/>, <see cref="OpenSpecStoreApi.NoteCounter"/>) the published board of <paramref name="root"/> holds: what the id allocator
    /// takes instead of reading files (one dictionary read, no lock, no file). Null when no board of that root was published (the allocator then scans that root).
    /// </summary>
    internal static int? MaxId(string root, string counter) =>
        Caches.S.Items.Published.TryGetValue(root, out Published? p) ? counter == OpenSpecStoreApi.NoteCounter ? p.MaxNoteId : counter == OpenSpecStoreApi.ItemCounter ? p.MaxItemId : null : null;

    /// <summary>
    /// After an update: the shared counters are raised to the published board's highest numbers when these are higher (git, the sync or a hand-made folder brought numbers made without the counter),
    /// so the next number follows them. Off the cache's gate; the counter's file is read only when the board's numbers moved since the last look.
    /// </summary>
    private static void RaiseCounters(State s, string root)
    {
        if (root.Length == 0 || !s.Published.TryGetValue(root, out Published? p)) return;
        (int Item, int Note) seen = s.Raised.GetValueOrDefault(root);
        if (p.MaxStoredItemId <= seen.Item && p.MaxNoteId <= seen.Note) return;
        try
        {
            // stored numbers only: a provisional one is claimed from the counter when it is stamped (#wi254 C4), and raising the counter to it here would make it look taken
            if (p.MaxStoredItemId > seen.Item) OpenSpecStoreApi.RaiseCounter(root, OpenSpecStoreApi.ItemCounter, p.MaxStoredItemId);
            if (p.MaxNoteId > seen.Note) OpenSpecStoreApi.RaiseCounter(root, OpenSpecStoreApi.NoteCounter, p.MaxNoteId);
            s.Raised[root] = (Math.Max(seen.Item, p.MaxStoredItemId), Math.Max(seen.Note, p.MaxNoteId));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException)   // the counter's lock held past its wait: the next pass raises it; the duplicate repair is the net
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(ItemsCache)), e, "Raising the id counters of {Root} to the board's numbers failed; the next pass tries again", root);
        }
    }

    /// <summary>True (once) when a pass run for a caller that held another lock found something new: that caller raises <see cref="Caches.Landed"/>.</summary>
    internal static bool TakeLanded() => Interlocked.Exchange(ref Caches.S.Items.LandedLater, 0) == 1;

    /// <summary>Whether the published board may be behind the files: the store's version or outside version, git's watcher or the contributor epoch moved since it was assembled.</summary>
    private static bool Behind(string root, Published p) =>
        p.Version != OpenSpecStoreApi.Version || p.Outside != OpenSpecStoreApi.OutsideVersion || p.Epoch != WorkItemsApi.ContributorEpoch || p.Head != HeadVersion(root);

    private static long HeadVersion(string root) => root.Length == 0 ? 0 : GitHistory.GitHistoryApi.HeadVersion(root);

    /// <summary>Asks for <see cref="Current()"/> on the pool, once: a request while it runs makes it run once more after.</summary>
    private static void Schedule(State s, string root)
    {
        Updater u = s.Updaters.GetOrAdd(root, _ => new Updater());
        Interlocked.Exchange(ref u.Again, 1);
        if (Interlocked.CompareExchange(ref u.Running, 1, 0) != 0) return;
        _ = s.Background(() => RunUpdates(s, root, u));   // carries the asker's ambient state: its repository scope, a test's caches
    }

    private static void RunUpdates(State s, string root, Updater u)
    {
        try
        {
            while (Interlocked.Exchange(ref u.Again, 0) == 1) Current();
        }
        catch (Exception e)   // a folder moving under the pass, a file held open: the next change asks again; a pool thread must not throw
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(ItemsCache)), e, "Updating the board index of {Root} in the background failed; the last snapshot stays", root);
        }
        finally
        {
            Volatile.Write(ref u.Running, 0);
        }
        if (Volatile.Read(ref u.Again) == 1 && Interlocked.CompareExchange(ref u.Running, 1, 0) == 0) _ = s.Background(() => RunUpdates(s, root, u));   // asked for between the last pass and the end
    }

    /// <summary>
    /// The update, under the cache's gate: the folders the app wrote since the last update are read again; with <paramref name="walk"/>, after a change from outside (or for a board painted from the saved
    /// index) every folder is stamped and the ones that differ are read. Without it such a change is left for the background update (asked for here). Publishes what it assembled.
    /// </summary>
    private static BoardRead Update(State s, bool walk, out bool landed)
    {
        landed = false;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long head = HeadVersion(root);
        long outside = OpenSpecStoreApi.OutsideVersion;   // before the version: an outside change that lands between the two shows as a mismatch next time, never as a match
        long version = OpenSpecStoreApi.Version;
        long generation = OpenSpecStoreApi.RepoGeneration;   // a repository closed and opened again starts empty: the store forgot what the app had read of it
        var git = WorkItemsApi.ContributorSource();
        string token = git?.Token ?? "";
        int epoch = WorkItemsApi.ContributorEpoch;
        Entry e = EntryOf(s, root, generation);
        if (e.Board is not null && e.Version == version && e.Outside == outside && e.Git == token && e.Epoch == epoch && !(walk && e.Partial)) { Publish(s, root, generation, head, e); return e.Board; }   // a first read in batches goes on with the next walk   // the outside version too: a first look moves it alone, and the published board must catch up with it once

        (IReadOnlyList<string> touched, long cursor) = OpenSpecStoreApi.ChangesSince(e.Cursor);   // asked before reading: a write that lands meanwhile shows next time
        BoardRead? before = e.Board;
        bool pass;
        using (System.Diagnostics.Activity? read = AppLog.Start("board", "read"))
        {
            List<Folder> held = e.Folders;
            List<Folder>? patched = e.Unverified || (walk && e.Partial) ? null : Patched(s, e, root, touched, outside, walk);   // a board painted from the saved index is checked against the disk first
            if (patched is null && !walk && before is not null)   // not only files the app wrote and holds as written: an outside edit (the store's look names it in the same record), a folder made, moved or deleted, config.yaml
            {
                read?.SetTag("result", "deferred");
                Schedule(s, root);   // something changed behind the app's back: every folder is stamped on the pool, not here
                return before;
            }
            pass = patched is null;
            int readsBefore = s.FolderReads;
            read?.SetTag("result", pass ? "pass" : "patch");
            // #wi254 2.16: a first read goes in batches, each a command of the board writer: on the writer a batch's worth is read; off it a read already in batches reads nothing more (the
            // board as far as it got answers); a first read off the writer (a test, a repository no writer has) is read whole as before
            // one batch per command: the module asks the board many times in one command, and each ask must not read another batch
            Budget? budget = InWriter && !batchTaken ? new(Caches.S.IndexBatchFolders, Caches.S.IndexBatchTime) { NewWritten = e.Board is not null } : e.Partial || InWriter ? new(0, TimeSpan.Zero) { NewWritten = true } : null;
            if (InWriter && patched is null) batchTaken = true;
            e.Folders = patched ?? ReadFolders(s, e.Folders, touched, budget);
            if (pass) e.Partial = budget?.Deferred == true;   // folders were left for the next batch (a first read of a large board: #wi254 2.16)
            if (pass) read?.SetTag("result", $"pass, {s.FolderReads - readsBefore} read{(e.Partial ? ", more in the next batch" : "")}");
            if (!held.SequenceEqual(e.Folders)) e.Dirty = true;   // a folder was read again, or came or went: the saved index is behind
            e.Unverified = false;
        }

        List<FolderRead> reads = [.. e.Folders.Select(f => f.Read)];
        IReadOnlyList<int> ids = WorkItemsApi.Number(reads);   // changes without a stored number get a provisional one, written on their first edit
        IReadOnlyList<string> statuses = WorkItemsApi.GetStatuses();   // the project's list: an item with a status outside it (a pull brought it) shows in Backlog
        string statusKey = string.Join('\n', statuses);
        e.Statuses = statuses;
        e.Ids = ids;
        List<WorkItem> items = [.. e.Folders.Select((f, i) => f.Show(ids[i], token, epoch, statusKey, () => WorkItemsApi.Present(f.Read, ids[i], statuses, git)))];

        // the open items are the board; the archived ones are heads beside it (#wi254 2.16), read whole when shown or asked by number
        List<int> open = [.. Enumerable.Range(0, items.Count).Where(i => !e.Folders[i].Archived)], shut = [.. Enumerable.Range(0, items.Count).Where(i => e.Folders[i].Archived)];
        BoardRead board = new([.. open.Select(i => items[i])], [.. open.Select(i => reads[i])]) { Archived = [.. shut.Select(i => items[i])], ArchivedFolders = [.. shut.Select(i => reads[i])] };
        if (e.Board is { } old && SameList(old.Items, board.Items) && SameList(old.Folders, board.Folders) && SameList(old.Archived, board.Archived) && SameList(old.ArchivedFolders, board.ArchivedFolders))
            board = old;   // nothing that shows changed: the same board, so nothing redraws
        else e.Visible = [.. board.Items.Where(w => !w.Hidden)];
        (e.Version, e.Outside, e.Git, e.Epoch, e.Cursor, e.Board) = (version, outside, token, epoch, cursor, board);
        s.Loads++;
        landed = pass && before is not null && !ReferenceEquals(before, board);   // the pass found something the published board lacked
        Publish(s, root, generation, head, e);
        return board;
    }

    private static bool SameList<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) where T : class => a.Count == b.Count && a.Zip(b).All(p => ReferenceEquals(p.First, p.Second));

    private static void Publish(State s, string root, long generation, long head, Entry e)
    {
        bool same = s.Published.TryGetValue(root, out Published? had) && ReferenceEquals(had.Board, e.Board) && had.Generation == generation;
        int maxItem = same ? had!.MaxItemId : Math.Max(e.Board!.Items.Concat(e.Board.Archived).Select(w => w.Id).DefaultIfEmpty(0).Max(), e.Folders.Select(f => f.Read.StoredId ?? 0).DefaultIfEmpty(0).Max());
        int maxNote = same ? had!.MaxNoteId : e.Folders.Select(f => f.MaxNote).DefaultIfEmpty(0).Max();
        int maxStored = same ? had!.MaxStoredItemId : e.Folders.Select(f => f.Read.StoredId ?? 0).DefaultIfEmpty(0).Max();
        IReadOnlyDictionary<string, Folder>? archived = same && had!.Partial == e.Partial ? had.ArchivedByDir
            : e.Folders.Where(f => f.Archived).GroupBy(f => f.Dir, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        Published now = new(generation, e.Version, e.Outside, head, e.Epoch, e.Board!, e.Visible, maxItem, maxNote, maxStored, e.Partial, archived);
        if (!s.Published.TryGetValue(root, out Published? was) || was != now) s.Published[root] = now;
    }

    private static Entry EntryOf(State s, string root, long generation)
    {
        if (!s.Entries.TryGetValue(root, out Entry? e) || e.Generation != generation) s.Entries[root] = e = new Entry { Generation = generation };
        return e;
    }

    /// <summary>
    /// The change folders in board order, each from <paramref name="old"/> when nothing in it changed and else read again; folders that are gone drop out. The folders and their looks come from the
    /// store's walk (<see cref="OpenSpecStoreApi.Stamps"/>: the last look's stamps when nothing moved since, so a reconcile lists the tree once, #wi254 C5), not from a walk of their own.
    /// </summary>
    /// <summary>
    /// How much one pass may read (#wi254 2.16): at most so many folders from their files and about so long (a restore from the index database counts its time only). A folder past it keeps what the
    /// board had of it (a new one waits): <see cref="Deferred"/>, and the board writer queues the next batch. A folder the app wrote in is always read.
    /// </summary>
    internal sealed class Budget(int folders, TimeSpan time)
    {
        private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();
        internal int Reads;
        internal bool Deferred;
        /// <summary>A folder the app wrote in is read whatever the budget, a new one too (not in a first assembly, whose writes are all that came before).</summary>
        internal bool NewWritten;
        internal bool Spent => folders <= 0 || Reads >= folders || (Reads > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(started) >= time);
        internal bool TimeSpent => folders <= 0 || System.Diagnostics.Stopwatch.GetElapsedTime(started) >= time;
    }

    [ThreadStatic] private static bool inWriter;
    [ThreadStatic] private static bool batchTaken;   // this command read its batch of a first read already

    /// <summary>True on a board writer's thread while it runs a command (<see cref="InWriterScope"/>): where a first read in batches goes on (#wi254 2.16).</summary>
    internal static bool InWriter => inWriter;

    /// <summary>Marks the code running on this thread until disposed as a board writer's command.</summary>
    internal static IDisposable InWriterScope()
    {
        (bool before, bool taken) = (inWriter, batchTaken);
        (inWriter, batchTaken) = (true, false);
        return new WriterMark(before, taken);
    }

    private sealed class WriterMark(bool before, bool taken) : IDisposable
    {
        public void Dispose() => (inWriter, batchTaken) = (before, taken);
    }

    private static List<Folder> ReadFolders(State s, List<Folder> old, IReadOnlyList<string> touched, Budget? budget = null)
    {
        Dictionary<string, Folder> before = old.ToDictionary(f => f.Dir, StringComparer.OrdinalIgnoreCase);
        List<Folder> now = [];
        s.Passes++;
        if (OpenSpecStoreApi.OpenSpecRoot is not string openspec) return now;
        string changes = Path.Combine(openspec, "changes");
        // #wi254 2.16: a first read in batches takes the folders' looks once (105,000 stamps at 50 times the owner's board: about a second each time), while nothing moved since
        (long version, long outside) = (OpenSpecStoreApi.Version, OpenSpecStoreApi.OutsideVersion);
        (List<(string Dir, bool Archived)> folders, Dictionary<string, Look> looks) = s.Batched is { } held && held.Changes == changes && held.Version == version && held.Outside == outside
            ? (held.Folders, held.Looks)
            : Looks(OpenSpecStoreApi.Stamps(changes), changes, OpenSpecStoreApi.StampKey(changes));
        s.Batched = null;
        Touched wrote = new(touched);   // indexed once: one look-up per folder (#wi254 C8b)
        foreach ((string dir, bool archived) in folders)
        {
            try { if (Fresh(s, dir, archived, before.GetValueOrDefault(dir), wrote, looks[dir], budget) is Folder folder) now.Add(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // being moved or written while looked at: left out of this read, the watcher's reload is the retry
        }
        if (budget?.Deferred == true) s.Batched = (changes, version, outside, folders, looks);   // the next batch's, while nothing moves; let go once the read is whole
        return now;
    }

    /// <summary>The look of one change folder from the store's stamps (<see cref="ReadFolders"/>), for a folder the app wrote in.</summary>
    private static Look LookOf(string dir)
    {
        string changes = Path.GetDirectoryName(dir)!;
        if (Path.GetFileName(changes).Equals("archive", StringComparison.OrdinalIgnoreCase)) changes = Path.GetDirectoryName(changes)!;
        return Looks(OpenSpecStoreApi.Stamps(dir), changes, OpenSpecStoreApi.StampKey(changes)).Looks.GetValueOrDefault(dir) ?? new Look();
    }

    /// <summary>
    /// The folder: <paramref name="old"/> when its files look the same and the app did not write in it, else read again. The look of a folder is the name, size and modified time
    /// of every file in it, from the store's walk that reads no file, taken before reading, so a write during the read shows as a change next time.
    /// </summary>
    private static Folder? Fresh(State s, string dir, bool archived, Folder? old, Touched touched, Look look, Budget? budget = null)
    {
        (string fingerprint, long newest) = (look.Fingerprint, look.Newest);
        DateTime readAt = s.Clock();   // taken before reading, so a write during the read shows as racy
        bool wrote = touched.Has(dir);
        if (old is not null && old.Archived == archived && old.Fingerprint == fingerprint && !old.Racy && !wrote) return old;
        IndexDb? db = IndexDb.Of(OpenSpecStoreApi.RepoRoot);
        bool held = old is null && db is not null && db.Holds(dir, fingerprint) && !wrote;
        if (budget is not null && !(wrote && (old is not null || budget.NewWritten)) && (held ? budget.TimeSpent : budget.Spent)) { budget.Deferred = true; return old; }   // the next batch's (#wi254 2.16); a folder the board shows and the app wrote in is read now
        if (held && db!.RestoreFolder(dir, archived, fingerprint) is Folder kept) return kept;   // the persisted index holds it with this look: nothing to read (#wi254 C8)
        s.FolderReads++;
        if (budget is not null) budget.Reads++;
        s.Reading?.Invoke(dir);
        if (WorkItemsApi.ReadFolder(dir, archived) is not FolderRead read) return null;
        bool racy = Stamps.Racy(newest, readAt) || read.Item.Warning?.StartsWith(WorkItemsApi.LogHeldWarning, StringComparison.Ordinal) == true;   // an item shown from what was last known (its events.log was held) is read again the next pass: letting go of a file is no change on disk
        // The files were touched but say the same (a save with no change, a checkout that rewrote them: same names and sizes, only the times differ): the old item stays.
        // A file whose size changed (a note's body, which the item itself does not show) is a change of the folder: a new item, as the folder's revision used to make it.
        if (old is not null && !archived && !old.Archived && Sizes(old.Fingerprint) == Sizes(fingerprint) && Same.Value(old.Read.Item, read.Item) && old.Read.StoredId == read.StoredId) return old.WithFingerprint(fingerprint, racy);
        if (old is not null && archived && old.Archived && Sizes(old.Fingerprint) == Sizes(fingerprint) && Same.Value(old.Read.Item, WorkItemsApi.Head(read.Item)) && old.Read.StoredId == read.StoredId && old.Full is null && db is null)
            return old.WithFingerprint(fingerprint, racy);   // an archived head that says the same (with a database, the new look is written: kept below)
        return Folder.Kept(dir, archived, fingerprint, read, racy, toCommit: db is not null);
    }

    /// <summary>A fingerprint without the modified times: the names and sizes of the folder's files.</summary>
    private static string Sizes(string fingerprint) =>
        string.Join('\n', fingerprint.Split('\n').Select(l => l.Split('|') is { Length: 3 } p ? p[0] + "|" + p[1] : l));

    /// <summary>
    /// The look of a folder (names, sizes and modified times of its files, one line each: <c>relative/path|size|UTC ticks</c>, a folder just <c>relative/path</c>) and the newest modified time in it.
    /// Paths use forward slashes and the lines are sorted, so the same folder looks the same on every platform and in every run (the saved index keeps these lines).
    /// </summary>
    internal sealed class Look
    {
        internal readonly List<string> Lines = [];
        internal long Newest;
        private string? fingerprint;
        internal string Fingerprint
        {
            get
            {
                if (fingerprint is not null) return fingerprint;
                Lines.Sort(StringComparer.Ordinal);
                return fingerprint = Lines.Count == 0 ? "" : string.Join('\n', Lines) + "\n";
            }
        }
    }

    /// <summary>
    /// The change folders under <paramref name="changes"/> (open ones first, then the archived, each in name order as the board lists them) and the look of each, from the store's stamps of the walk
    /// (by key, <paramref name="changesKey"/> being the changes folder's, to size and UTC ticks; a folder -1): no directory is listed here (#wi254 C5: the store's walk and the index's fingerprints were two walks).
    /// </summary>
    private static (List<(string Dir, bool Archived)> Folders, Dictionary<string, Look> Looks) Looks(IReadOnlyDictionary<string, (long Length, long Ticks)> stamps, string changes, string changesKey)
    {
        Dictionary<string, Look> looks = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, bool> folders = new(StringComparer.OrdinalIgnoreCase);
        char sep = Path.DirectorySeparatorChar;
        foreach ((string path, (long length, long ticks)) in stamps)
        {
            if (path.Length <= changesKey.Length + 1 || !path.StartsWith(changesKey, StringComparison.OrdinalIgnoreCase) || path[changesKey.Length] is not ('\\' or '/')) continue;
            string[] parts = path[(changesKey.Length + 1)..].Split(sep, '/');
            bool archived = parts[0].Equals("archive", StringComparison.OrdinalIgnoreCase);
            int depth = archived ? 2 : 1;
            if (parts.Length < depth || (parts.Length == depth && length >= 0)) continue;   // the archive folder itself, a file beside the folders (the project's events.log)
            string dir = changes + sep + parts[0] + (archived ? sep + parts[1] : "");
            folders.TryAdd(dir, archived);
            if (!looks.TryGetValue(dir, out Look? look)) looks[dir] = look = new Look();
            if (parts.Length == depth) continue;
            string relative = string.Join('/', parts[depth..]);
            if (length < 0) look.Lines.Add(relative);
            else { look.Lines.Add(relative + "|" + length + "|" + ticks); look.Newest = Math.Max(look.Newest, ticks); }
        }
        List<(string Dir, bool Archived)> ordered =
        [
            .. folders.Where(f => !f.Value).Select(f => f.Key).Order().Select(d => (d, false)),
            .. folders.Where(f => f.Value).Select(f => f.Key).Order().Select(d => (d, true)),
        ];
        return (ordered, looks);
    }

    /// <summary>True when the app itself wrote, deleted or moved this folder or something in it (the store keeps that record).</summary>
    internal static bool Written(string dir, IReadOnlyList<string> touched) => new Touched(touched).Has(dir);

    /// <summary>
    /// The paths the app wrote (the store's record since a cursor), indexed once by every folder above each of them (#wi254 C8b): whether it wrote in a folder is one look-up, so a pass over the
    /// folders is linear in folders plus paths, not their product. Separators count as one (\ and /), case is ignored.
    /// </summary>
    internal sealed class Touched
    {
        private readonly HashSet<string> under = new(StringComparer.OrdinalIgnoreCase);

        internal Touched(IReadOnlyList<string> paths)
        {
            foreach (string path in paths)
            {
                for (string? at = Normal(path); !string.IsNullOrEmpty(at); at = Parent(at))
                {
                    Step();
                    if (!under.Add(at)) break;   // this folder, and so every one above it, is in already
                }
            }
        }

        /// <summary>The app wrote <paramref name="dir"/> itself or something in it.</summary>
        internal bool Has(string dir)
        {
            Step();
            return under.Count > 0 && under.Contains(Normal(dir));
        }

        /// <summary>The folder of <paramref name="byDir"/> (keyed by <see cref="Normal"/>) that holds <paramref name="path"/> or is it; null when none does. Looks up the folders above the path, one each.</summary>
        internal static Folder? Owner(string path, IReadOnlyDictionary<string, Folder> byDir)
        {
            for (string? at = Normal(path); !string.IsNullOrEmpty(at); at = Parent(at))
            {
                Step();
                if (byDir.TryGetValue(at, out Folder? f)) return f;
            }
            return null;
        }

        internal static string Normal(string path) => path.Replace('/', '\\').TrimEnd('\\');

        private static string? Parent(string path)
        {
            int cut = path.LastIndexOf('\\');
            return cut <= 0 ? null : path[..cut];
        }

        private static void Step() => Interlocked.Increment(ref Caches.S.Items.TouchedSteps);
    }

    /// <summary>The folder stamp the last duplicate-number scan of the project saw; null when it was never scanned (or <see cref="Rescan"/> asked for another).</summary>
    public static string? ScannedStamp(string project)
    {
        State s = Caches.S.Items;
        lock (s.Gate) return s.Scans.GetValueOrDefault(project);
    }

    /// <summary>Remembers the stamp the scan of the project saw: no scan until the change folders move again (saved with the index, #wi254 2.12).</summary>
    public static void Scanned(string project, string stamp)
    {
        State s = Caches.S.Items;
        lock (s.Gate) { s.Scans[project] = stamp; Dirty(s, project); }
    }

    /// <summary>The folder stamp the last duplicate-number repair saw: this run's, else the saved index's (#wi254 2.12: a warm start on unchanged folders scans nothing); null when none.</summary>
    public static string? LastScan(string project)
    {
        State s = Caches.S.Items;
        lock (s.Gate) return s.Scans.TryGetValue(project, out string? stamp) ? stamp : s.SavedRepairs.GetValueOrDefault(project).Scanned;
    }

    /// <summary>The digest of the note files' stamps the last notes repair left: this run's, else the saved index's; null when none (#wi254 2.12).</summary>
    public static string? LastNotesRepair(string project)
    {
        State s = Caches.S.Items;
        lock (s.Gate) return s.NotesSettled.TryGetValue(project, out string? digest) ? digest : s.SavedRepairs.GetValueOrDefault(project).Notes;
    }

    /// <summary>Remembers the digest of the note files' stamps a notes repair left (saved with the index).</summary>
    public static void NotesRepaired(string project, string digest)
    {
        State s = Caches.S.Items;
        lock (s.Gate) { s.NotesSettled[project] = digest; Dirty(s, project); }
    }

    /// <summary>The saved index is behind (a repair's stamp moved). Under the gate.</summary>
    private static void Dirty(State s, string project)
    {
        if (s.Entries.TryGetValue(project, out Entry? e)) e.Dirty = true;
    }

    /// <summary>A project being opened is scanned for duplicate numbers once more.</summary>
    public static void Rescan(string project)
    {
        State s = Caches.S.Items;
        lock (s.Gate) s.Scans.Remove(project);
    }

    // ── The index kept between runs (#wi254 C8: a SQLite database per repository, see IndexDb) ──

    /// <summary>The folder the index of each repository is kept in (the app's data folder); null = none is kept. The app sets it at start.</summary>
    public static void UseIndex(string? folder)
    {
        State s = Caches.S.Items;
        lock (s.Gate) s.IndexFolder = folder;
    }

    /// <summary>A folder made from what the persisted index holds (no file read): its item as saved, with its folder revision attached again.</summary>
    internal static Folder Restored(string dir, bool archived, int? storedId, string fingerprint, WorkItem saved, bool racy)
    {
        FolderRead read = new() { Dir = dir, Archived = archived, StoredId = storedId, Item = WorkItemsApi.Restore(saved with { Path = dir }) };
        return Folder.Kept(dir, archived, fingerprint, read, racy, toCommit: false);   // the database holds it: an archived one is its head
    }

    /// <summary>
    /// Paints the repository in scope from its persisted index: the open items and their notes as the database holds them (a partial load: archived items, descriptions and events come from the
    /// database when asked), with no board file listed or opened, until the start's reconcile checks them (<see cref="Verify"/>). False when there is no index that fits (none yet, another version,
    /// another place, unreadable: it is deleted, and the start's reconcile builds it again from the files) or the repository was already read in this run. Call it inside the repository's scope.
    /// </summary>
    internal static bool TryLoadIndex(string root)
    {
        State s = Caches.S.Items;
        string repoRoot = OpenSpecStoreApi.RepoRoot ?? root;
        if (IndexDb.Of(repoRoot) is not IndexDb db) return false;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        ManualResetEventSlim done = new(false);
        lock (s.Gate)
        {
            long generation = OpenSpecStoreApi.RepoGeneration;
            if (s.Entries.TryGetValue(repoRoot, out Entry? have) && have.Generation == generation && have.Board is not null) return false;
            if (s.Painting.ContainsKey(repoRoot)) return false;
            s.Painting[repoRoot] = (done, Environment.CurrentManagedThreadId);   // a first read asked meanwhile (the timer's reconcile, an agent's call) waits for this paint
        }
        try { return PaintFrom(s, db, repoRoot, started); }
        finally
        {
            lock (s.Gate) s.Painting.Remove(repoRoot);
            done.Set();
        }
    }

    /// <summary>A first read of <paramref name="root"/> waits (at most a minute) while its start paints from the index database on another thread: the paint goes first, the read then verifies it.</summary>
    private static void AwaitPaint(State s, string root)
    {
        (ManualResetEventSlim Done, int Thread) painting;
        lock (s.Gate)
        {
            if (!s.Painting.TryGetValue(root, out painting) || painting.Thread == Environment.CurrentManagedThreadId) return;
            if (s.Entries.TryGetValue(root, out Entry? e) && e.Generation == OpenSpecStoreApi.RepoGeneration && e.Board is not null) return;
        }
        painting.Done.Wait(TimeSpan.FromMinutes(1));
    }

    private static bool PaintFrom(State s, IndexDb db, string repoRoot, long started)
    {
        Caches.S.IndexBeforePaint?.Invoke();
        if (db.Paint() is not IndexDb.Painted painted) return false;
        List<Folder> folders;
        int painted_items;
        lock (s.Gate)
        {
            long generation = OpenSpecStoreApi.RepoGeneration;
            if (s.Entries.TryGetValue(repoRoot, out Entry? have) && have.Generation == generation && have.Board is not null) return false;
            folders = [.. painted.Folders.Select(f => Restored(f.Dir, archived: false, f.StoredId, f.Fingerprint, f.Item, f.Racy)).OrderBy(f => f.Dir)];
            Entry e = EntryOf(s, repoRoot, generation);
            long version = OpenSpecStoreApi.Version;
            var git = WorkItemsApi.ContributorSource();
            string token = git?.Token ?? "";
            int epoch = WorkItemsApi.ContributorEpoch;
            e.Folders = folders;
            List<FolderRead> reads = [.. folders.Select(f => f.Read)];
            IReadOnlyList<int> ids = WorkItemsApi.Number(reads);
            IReadOnlyList<string> statuses = painted.Meta.TryGetValue("statuses", out string? saved) && System.Text.Json.JsonSerializer.Deserialize<List<string>>(saved) is { Count: > 0 } list ? list : WorkItemsApi.Statuses;
            string statusKey = string.Join('\n', statuses);
            List<WorkItem> items = [.. folders.Select((f, i) => f.Show(ids[i], token, epoch, statusKey, () => WorkItemsApi.Present(f.Read, ids[i], statuses, git)))];
            e.Board = new BoardRead(items, reads);
            e.Visible = [.. items.Where(w => !w.Hidden)];
            e.Statuses = statuses;
            e.Ids = ids;
            s.SavedRepairs[repoRoot] = (Meta(painted, "scanned"), Meta(painted, "notes_settled"));   // the repairs of this start compare with these (#wi254 2.12)
            (e.Version, e.Git, e.Epoch, e.Cursor) = (version, token, epoch, OpenSpecStoreApi.ChangesSince(long.MaxValue).Cursor);
            e.Unverified = true;
            e.Dirty = false;
            Publish(s, repoRoot, generation, HeadVersion(repoRoot), e);   // the pages draw it at once; the load's reconcile checks it against the disk
            painted_items = items.Count;
            db.Held(folders.Select((f, i) => (f, ids[i])));
        }
        int notes = NotesCache.Paint(repoRoot, painted);
        if (painted.Meta.TryGetValue("seq", out string? seq) && long.TryParse(seq, System.Globalization.CultureInfo.InvariantCulture, out long last)) BoardWriter.For(repoRoot).Resume(last);
        Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(AppLog.Logger(nameof(ItemsCache)), "index-painted-db {Root}: {Items} open items and {Notes} notes from the database in {Ms:F1} ms, no board file read",
            Path.GetFileName(repoRoot), painted_items, notes, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return true;
    }

    private static string? Meta(IndexDb.Painted painted, string key) => painted.Meta.TryGetValue(key, out string? v) && v.Length > 0 ? v : null;

    /// <summary>What the persisted index saves of the repository: the folders in board order with the numbers they show, the statuses, the repairs' stamps and the highest numbers. Null while the board is not verified.</summary>
    internal sealed record IndexView(IReadOnlyList<Folder> Folders, IReadOnlyList<int> Ids, IReadOnlyList<string> Statuses, string? Scanned, string? NotesSettled, int MaxItemId, int MaxNoteId);

    /// <summary>The board of the repository in scope as the persisted index saves it (the board writer's commit); null when nothing verified is held.</summary>
    internal static IndexView? ForIndex(string root)
    {
        State s = Caches.S.Items;
        string repoRoot = OpenSpecStoreApi.RepoRoot ?? root;
        lock (s.Gate)
        {
            if (!s.Entries.TryGetValue(repoRoot, out Entry? e) || e.Generation != OpenSpecStoreApi.RepoGeneration || e.Board is null || e.Unverified || e.Partial || e.Ids.Count != e.Folders.Count) return null;   // a first read in batches is saved once whole
            s.Published.TryGetValue(repoRoot, out Published? p);
            return new IndexView([.. e.Folders], [.. e.Ids], [.. e.Statuses],
                s.Scans.TryGetValue(repoRoot, out string? scanned) ? scanned : s.SavedRepairs.GetValueOrDefault(repoRoot).Scanned,
                s.NotesSettled.TryGetValue(repoRoot, out string? notes) ? notes : s.SavedRepairs.GetValueOrDefault(repoRoot).Notes,
                p?.MaxItemId ?? 0, p?.MaxNoteId ?? 0);
        }
    }

    /// <summary>
    /// Checks a board painted from the index against the disk: one listing of the repository's change folders, each compared to its saved stamps, and only a folder that differs is read again (the work of any
    /// board read, which does it by itself when the repository's version moves). Nothing special happens for a repository that was not painted from an index: it is read as usual.
    /// </summary>
    internal static void Verify()
    {
        State s = Caches.S.Items;
        lock (s.Gate)
            if (s.Entries.TryGetValue(OpenSpecStoreApi.RepoRoot ?? "", out Entry? e) && e.Generation == OpenSpecStoreApi.RepoGeneration && e.Unverified) e.Version = -1;   // the next read goes through the folders
        _ = Current();
    }

    /// <summary>
    /// The persisted index of the repository in scope is brought up to date and its WAL checkpointed (the load's end, the app's exit): a command of the repository's board writer, waited for here
    /// (at most 30 s; run inline when asked on the writer's own thread). The writer saves after every command anyway (#wi254 C8: no debounced save). True when the database holds what the app holds.
    /// </summary>
    internal static bool SaveIndex(string root, bool force = false)
    {
        string repoRoot = OpenSpecStoreApi.RepoRoot ?? root;
        if (IndexDb.Of(repoRoot) is null) return false;
        BoardWriter writer = BoardWriter.For(repoRoot);
        Task<CommandResult> saved = writer.Do(new BoardCommand(BoardWriter.SaveIndexCommand, () =>
        {
            if (IndexDb.Of(repoRoot) is IndexDb db)
            {
                db.Commit(writer.Seq, own: false);
                long wal = db.Maintain(optimizeFts: force);
                Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(AppLog.Logger(nameof(ItemsCache)), "index-saved {Root}: seq {Seq}; this run read {Folders} change folders and {Notes} notes folders from the files; WAL {Wal} bytes",
                    Path.GetFileName(repoRoot), writer.Seq, Caches.S.Items.FolderReads, Caches.S.Notes.FolderReads, wal);
            }
            return (true, "");
        }, Quiet: true));
        return saved.Wait(TimeSpan.FromSeconds(30)) && saved.Result.Success;
    }

    /// <summary>
    /// The safety valve, as a command of the repository's board writer: the database is deleted, every change folder and notes folder is read again from the files, and all of it is written to a new
    /// database in one transaction. Waited for here (on the pool: Settings runs it there).
    /// </summary>
    internal static void RebuildIndex(string root)
    {
        string repoRoot = OpenSpecStoreApi.RepoRoot ?? root;
        if (IndexDb.Of(repoRoot) is not IndexDb db) { Invalidate(repoRoot); _ = Current(); return; }
        Task<CommandResult> rebuilt = BoardWriter.For(repoRoot).Do(new BoardCommand("RebuildIndex", () =>
        {
            db.Rebuild();
            Invalidate(repoRoot);
            NotesCache.Invalidate(repoRoot);
            _ = Current();
            return (true, "");
        }, Quiet: true));
        rebuilt.Wait(TimeSpan.FromMinutes(5));
    }

    // ── Search (#wi254 C8): the persisted index's FTS5 tables, debounced, never on the window's thread ──

    /// <summary>
    /// Items and notes of <paramref name="root"/> that hold every word of <paramref name="query"/>, best first (bm25), with snippets: read from the persisted index on a read-only connection on the
    /// pool, after a quiet time (<see cref="CacheState.SearchDebounce"/>); a newer search of the same repository within it replaces this one, which then answers nothing. Empty when no index is kept.
    /// </summary>
    public static async Task<IReadOnlyList<SearchHit>> Search(string root, string query, int limit = 50)
    {
        CacheState s = Caches.S;
        string key = IndexDb.Key(root);
        long ticket = s.SearchTickets.AddOrUpdate(key, 1, (_, n) => n + 1);
        if (s.SearchDebounce > TimeSpan.Zero) await Task.Delay(s.SearchDebounce, s.Time).ConfigureAwait(false);
        if (s.SearchTickets.TryGetValue(key, out long now) && now != ticket) return [];   // a newer search took its place
        return await Task.Run(() => IndexDb.Of(key)?.Search(query, limit) ?? []).ConfigureAwait(false);
    }

    /// <summary>Forgets what was read of a repository (all of them without a root): the next read goes to disk.</summary>
    public static void Invalidate(string? root = null)
    {
        State s = Caches.S.Items;
        lock (s.Gate) { if (root is null) s.Entries.Clear(); else s.Entries.Remove(root); }
        if (root is null) s.Published.Clear(); else s.Published.TryRemove(root, out _);
        Caches.S.Bodies.Clear(root);   // and the bodies read of its items
    }
}
