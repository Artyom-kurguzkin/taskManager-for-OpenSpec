using Microsoft.Extensions.Logging;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using TaskManager.Helpers;

namespace TaskManager.AppState;

/// <summary>
/// The notes of each open repository, kept per item (one entry per change's notes/ folder, with a stamp of its files: names, sizes, modified times) and assembled from those entries.
/// A change that names its item (the app's own writes are recorded by path; <see cref="Refresh(string, int)"/> names one) looks at that item's folder alone: the other items' folders are
/// neither listed nor read, their entries and parsed notes stay. Only when something moved behind the app's back without saying where (the watcher, <see cref="Refresh(string)"/>) is every
/// folder stamped again, and then only the ones whose stamp differs are read. The module (Notes) reads a folder; what is kept, and until when, is decided here. A read never writes (#wi254 C4):
/// notes whose file name and id disagree, or that share a number, are named by the read and settled by a SettleNotes command queued on the repository's board writer (<see cref="Caches.RepairAsked"/>).
/// </summary>
public static class NotesCache
{
    internal sealed class Entry
    {
        internal long Generation;
        internal long Version = -1;
        internal long Cursor;
        /// <summary>The store's outside version at the last pass over the folders: when it moved, something changed without naming its item and every folder is stamped again.</summary>
        internal long Outside = -1;
        /// <summary>A folder was patched by <see cref="Refresh(string, int)"/>: the notes are assembled again from the entries, without listing the others.</summary>
        internal bool Dirty;
        /// <summary>Notes folders that did not exist at the last pass (so an item without notes is not asked about again until something names it).</summary>
        internal HashSet<string> Absent = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Each notes folder read, by its path, with the look it was read at as a hash (#wi254 2.18: the look's text, a line per note, was 5.8 MB at 50x).</summary>
        internal Dictionary<string, (long Fingerprint, NotesFolderRead Folder)> Folders = new(StringComparer.OrdinalIgnoreCase);
        internal NotesRead? Read;
        /// <summary>Each item the last assembly went over (folder, number, archived): a write that named no notes folder while these stand assembles nothing (#wi254 2.18).</summary>
        internal List<(string Path, int Id, bool Archived)> ItemsSeen = [];
        /// <summary>A walk over every folder found what the published snapshot lacked: <see cref="Caches.Landed"/> is raised once the gates are let go.</summary>
        internal bool Landed;

        /// <summary>The unsettled note files the last repair was asked for (one line each): the same ones found again do not ask again (a held file would ask on every read).</summary>
        internal string Asked = "";
    }

    internal sealed class State
    {
        public readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
        public readonly object Gate = new();
        public int Loads;
        /// <summary>How many notes folders were read from the files (a measurement reads it; a folder the persisted index restored is not counted).</summary>
        public int FolderReads;
        /// <summary>A test seam: when set, the notes folder of every item listed (its files' names, sizes and times looked at) is added to it. Null in the app.</summary>
        public List<string>? ListLog;
        /// <summary>A test seam: called with the folder before it is read from disk (a test makes the read slow by blocking here). Null in the app.</summary>
        public Action<string>? Reading;

        /// <summary>
        /// What each repository's notes were the last time they were assembled, with the store's versions they were assembled at: what <see cref="Snapshot"/> answers with one dictionary read, no lock and no file.
        /// Written only by the update routine (<see cref="Update"/>) and by the routines that mark it behind.
        /// </summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, Published> Published = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The background update of each repository: at most one runs, and one more is asked for while it runs.</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, Updater> Updaters = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Repositories whose read found unsettled notes not asked about yet: the repair is asked for once the gates are let go (no lock: a reader never waits for it).</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Asks = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where the background update runs: the thread pool. A test can queue it instead.</summary>
        public Func<Action, Task> Background = work => Task.Run(work);
    }

    /// <summary>One published snapshot: the notes, and the store's version and outside version they were assembled at (a version of -1: marked behind).</summary>
    internal sealed record Published(long Generation, long Version, long Outside, NotesRead Read);

    internal sealed class Updater
    {
        public int Running, Again;
    }

    private static readonly NotesRead Nothing = new([], 0);

    /// <summary>A test seam: the notes folders the cache listed (one entry per listing), to prove a change to one item looks at that item's folder alone.</summary>
    public static List<string>? ListLog { get => Caches.S.Notes.ListLog; set => Caches.S.Notes.ListLog = value; }

    /// <summary>How many times the notes were assembled again (a test counts them).</summary>
    public static int Loads => Caches.S.Notes.Loads;

    /// <summary>
    /// The notes as the index last published them, for the window's thread: one dictionary read, no lock, no listing, no file (#wi247 1.41; plan single-writer-index C2: readers never build the index).
    /// When they may be behind (a write or an outside change moved the store since, or nothing was assembled yet), <see cref="Current"/> runs on the pool and <see cref="Caches.Landed"/> is raised when it
    /// brought something new, so the pages read again. Empty before the first assembly.
    /// </summary>
    public static NotesRead Snapshot()
    {
        State s = Caches.S.Notes;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        bool held = s.Published.TryGetValue(root, out Published? last) && last.Generation == generation;
        if (!held || last!.Version != OpenSpecStoreApi.Version || last.Outside != OpenSpecStoreApi.OutsideVersion) Schedule(s, root);
        return held ? last!.Read : Nothing;
    }

    /// <summary>
    /// All notes of the repository in scope, for a reader off the window's thread. The folders the app itself wrote are read here (so a page reads its own write); a change from outside that names no
    /// folder is not looked for here: the last snapshot answers and every folder is stamped by <see cref="Current"/> on the pool (<see cref="Caches.Landed"/> follows). A merge or a pass holding
    /// the index answers with the last snapshot too: this never waits for one. The first read of a repository assembles the notes here.
    /// </summary>
    public static NotesRead Get()
    {
        State s = Caches.S.Notes;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        if (!s.Published.TryGetValue(root, out Published? last) || last.Generation != generation) return Current();   // nothing assembled yet (the app's start assembles on the pool)
        bool steps = false, gate = false;
        NotesRead read;
        try
        {
            Monitor.TryEnter(OpenSpecStoreApi.StepsGate, ref steps);
            if (steps) Monitor.TryEnter(s.Gate, ref gate);
            if (!gate) { Schedule(s, root); return last.Read; }   // a merge or the pass holds the index: what it published last, and the update follows
            read = Update(s, root, generation, walk: false);
        }
        finally
        {
            if (gate) Monitor.Exit(s.Gate);
            if (steps) Monitor.Exit(OpenSpecStoreApi.StepsGate);
        }
        AskIfUnsettled(s, root);
        return read;
    }

    /// <summary>A read found notes to settle: the SettleNotes command is queued on the repository's board writer (fire and forget, one per root while it waits), off the cache's gates.</summary>
    private static void AskIfUnsettled(State s, string root)
    {
        if (s.Asks.TryRemove(root, out _)) Caches.AskRepair(root, BoardWriter.SettleNotes);
    }

    /// <summary>
    /// All notes of the repository in scope as the files are now, and the highest note number seen anywhere: the one update routine. A change that named its folders reads those; a change from
    /// outside that named nothing stamps every folder and reads the ones whose stamp differs. Reading writes nothing: id collisions are queued for the writer (see NotesApi.Settle). What the module and the tools read (they
    /// run on the pool and must see an outside edit), and what the background update runs. Waits for a merge in progress (StepsGate).
    /// </summary>
    public static NotesRead Current()
    {
        State s = Caches.S.Notes;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        NotesRead read;
        bool landed;
        lock (OpenSpecStoreApi.StepsGate)   // never mid-way through a merge: see StepsGate
        lock (s.Gate)
        {
            read = Update(s, root, OpenSpecStoreApi.RepoGeneration, walk: true);
            landed = s.Entries.TryGetValue(root, out Entry? e) && e.Landed;
            if (e is not null) e.Landed = false;
        }
        if (ItemsCache.TakeLanded()) landed = true;   // the board's pass found something too
        if (landed) Caches.RaiseLanded();   // pages that drew the snapshot from before the walk read again
        AskIfUnsettled(s, root);
        return read;
    }

    /// <summary>Asks for <see cref="Current"/> on the pool, once: a request while it runs makes it run once more after.</summary>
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
        catch (Exception e)   // a folder moving under the walk, a file held open: the next change asks again; a pool thread must not throw
        {
            AppLog.Logger(nameof(NotesCache)).LogWarning(e, "Updating the notes index of {Root} in the background failed; the last snapshot stays", root);
        }
        finally
        {
            Volatile.Write(ref u.Running, 0);
        }
        if (Volatile.Read(ref u.Again) == 1 && Interlocked.CompareExchange(ref u.Running, 1, 0) == 0) _ = s.Background(() => RunUpdates(s, root, u));   // asked for between the last pass and the end
    }

    /// <summary>
    /// The update, under StepsGate and the cache's gate: the folders the app wrote since the last update are read again; with <paramref name="walk"/>, after a change from outside that named nothing,
    /// every folder is stamped and the ones whose stamp differs are read. Without it such a change is left for the background update (asked for here). Publishes what it assembled.
    /// </summary>
    private static NotesRead Update(State s, string root, long generation, bool walk)
    {
        long version = OpenSpecStoreApi.Version;
        if (!s.Entries.TryGetValue(root, out Entry? e) || e.Generation != generation) s.Entries[root] = e = new Entry { Generation = generation };
        long outside = OpenSpecStoreApi.OutsideVersion;   // asked before looking: an outside change that lands meanwhile shows next time
        bool unnamed = e.Read is not null && e.Outside != outside;
        if (unnamed && !walk) Schedule(s, root);   // something changed behind the app's back: every folder is stamped on the pool, not here
        if (e.Read is not null && e.Version == version && !e.Dirty && !(walk && unnamed)) return e.Read;

        (IReadOnlyList<string> touched, long cursor) = OpenSpecStoreApi.ChangesSince(e.Cursor);   // asked before reading: a write that lands meanwhile shows next time
        bool everything = e.Read is null || (walk && unnamed);   // nobody says where: every folder is stamped again
        bool patched = e.Dirty;   // a folder was patched in by Refresh: the read held lacks it
        WorkItems.PublicDTOs.BoardRead itemsBoard = walk ? ItemsCache.Current(tell: false) : ItemsCache.Board();
        if (!everything && !patched && e.Read is not null && !touched.Any(NamesNotes) && SameItems(e.ItemsSeen, itemsBoard))
        {   // #wi254 2.18: a write that named no notes folder (a board_log, a status) with the same items: nothing to look at, nothing assembled or published anew (at 50x a pass over 7,200 folders per write)
            (e.Version, e.Cursor) = (version, cursor);
            s.Published[root] = new Published(generation, version, e.Outside, e.Read);
            return e.Read;
        }
        Dictionary<string, (long Fingerprint, NotesFolderRead Folder)> now = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> absent = new(StringComparer.OrdinalIgnoreCase);
        List<NotesFolderRead> folders = [];
        bool rebound = false;
        ItemsCache.Touched wrote = new(touched);   // indexed once by folder: one look-up per item, not a comparison with every path written (#wi254 C8b)
        e.ItemsSeen = [.. itemsBoard.Items.Concat(itemsBoard.Archived).Select(w => (w.Path, w.Id, w.Archived))];
        foreach (WorkItems.PublicDTOs.WorkItem wi in itemsBoard.Items.Concat(itemsBoard.Archived))   // the archived items' notes too: their heads name the folder (#wi254 2.16)   // the walk sees the change folders as they are now; a read that names its folders takes the board as it stands
        {
            string dir = Path.Combine(wi.Path, "notes");
            bool written = wrote.Has(dir);
            if (!everything && !written)   // nobody named this item: what was read of it stands, no listing
            {
                if (e.Folders.TryGetValue(dir, out var kept))
                {
                    rebound |= NotesApi.Rebind(kept.Folder, wi.Id);   // a provisional number moved: no file to read again, only the owner of the notes changes
                    if (wi.Archived) kept = (kept.Fingerprint, NotesApi.Thin(kept.Folder));
                    now[dir] = kept;
                    folders.Add(kept.Folder);
                    continue;
                }
                if (e.Absent.Contains(dir)) { absent.Add(dir); continue; }
            }
            DirectoryInfo info = new(dir);
            Listed(s, dir);
            if (!info.Exists) { absent.Add(dir); continue; }
            long fingerprint = Fingerprint(info);   // taken before reading, so a write during the read shows as a change next time
            NotesFolderRead folder;
            if (e.Folders.TryGetValue(dir, out var old) && old.Fingerprint == fingerprint && !written)
            {
                folder = old.Folder;
                rebound |= NotesApi.Rebind(folder, wi.Id);
            }
            else folder = (written ? null : IndexDb.Of(root)?.RestoreNotes(dir, fingerprint, wi.Id)) ?? ReadFolder(dir, wi.Id, old.Folder, IndexDb.Of(root)?.KnownNotes(dir));   // a note unchanged since the last read is not opened again   // the persisted index holds it with this look: nothing to read (#wi254 C8)
            if (wi.Archived) folder = NotesApi.Thin(folder);   // #wi254 2.18: an archived item's notes are not held, only their numbers (read from the database when asked)
            now[folder.Dir ?? dir] = (fingerprint, folder);   // the folder's own path string as the key: one string per folder (#wi254 2.18)
            folders.Add(folder);
        }
        (e.Absent, e.Dirty) = (absent, false);
        if (everything) e.Outside = outside;   // a read that named its folders leaves the outside change to the walk
        bool same = e.Read is not null && !rebound && !patched && now.Count == e.Folders.Count && now.All(p => e.Folders.TryGetValue(p.Key, out var had) && ReferenceEquals(had.Folder, p.Value.Folder));
        if (same)   // every folder is the one held (a write that named no notes folder: a board_log, a status): no new read is assembled, nothing is published again (#wi254 2.18: 23,850 notes settled per write at 50x)
        {
            (e.Version, e.Cursor) = (version, cursor);
            s.Published[root] = new Published(generation, version, e.Outside, e.Read!);
            return e.Read!;
        }
        e.Folders = now;
        NotesRead read = NotesApi.Settle(folders);   // pure: what is unsettled is named, not written (#wi254 C4)
        string unsettled = string.Join('\n', read.Unsettled);
        if (unsettled.Length > 0 && unsettled != e.Asked) s.Asks[root] = 1;   // asked for once per set of files: a file the repair could not change is not asked about on every read
        e.Asked = unsettled;
        NotesRead? before = e.Read;
        if (before is not null && before.MaxId == read.MaxId && before.Notes.Count == read.Notes.Count && before.Notes.Zip(read.Notes).All(p => ReferenceEquals(p.First, p.Second))) read = before;
        else if (before is not null && everything) e.Landed = true;   // the walk found something the snapshot lacked
        (e.Version, e.Cursor, e.Read) = (version, cursor, read);
        s.Published[root] = new Published(generation, version, e.Outside, read);
        s.Loads++;
        return read;
    }

    /// <summary>Whether a path the app wrote is a notes folder or in one.</summary>
    private static bool NamesNotes(string path)
    {
        string sep = Path.DirectorySeparatorChar.ToString();
        return path.Contains(sep + "notes" + sep, StringComparison.OrdinalIgnoreCase) || path.EndsWith(sep + "notes", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/notes/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/notes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the board's items are the ones the last assembly went over: the same folders, numbers and archived flags, in the same order.</summary>
    private static bool SameItems(List<(string Path, int Id, bool Archived)> seen, WorkItems.PublicDTOs.BoardRead board)
    {
        if (seen.Count != board.Items.Count + board.Archived.Count) return false;
        int i = 0;
        foreach (WorkItems.PublicDTOs.WorkItem w in board.Items.Concat(board.Archived))
        {
            (string path, int id, bool archived) = seen[i++];
            if (id != w.Id || archived != w.Archived || !string.Equals(path, w.Path, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    /// <summary>Marks the published snapshot of <paramref name="root"/> behind: the next <see cref="Snapshot"/> asks for an update on the pool.</summary>
    private static void Behind(State s, string root)
    {
        if (s.Published.TryGetValue(root, out Published? p)) s.Published[root] = p with { Version = -1 };
    }
    /// <summary>A notes folder read from disk, said at Debug (RTM_LOG=Debug) so a run log shows which folders a change reads.</summary>
    private static NotesFolderRead ReadFolder(string dir, int workItemId, NotesFolderRead? before = null, Func<string, (SavedNote Saved, long Hash)?>? known = null)
    {
        AppLog.Logger(nameof(NotesCache)).LogDebug("notes folder read {Folder} (#wi{Id})", dir, workItemId);
        Caches.S.Notes.Reading?.Invoke(dir);
        Interlocked.Increment(ref Caches.S.Notes.FolderReads);
        return NotesApi.ReadFolder(dir, workItemId, before, known);   // #wi254 2.19: a note the index database holds with the same content hash is not parsed
    }

    private static void Listed(State s, string dir)
    {
        AppLog.Logger(nameof(NotesCache)).LogDebug("notes folder listed {Folder}", dir);
        if (s.ListLog is { } listed) lock (listed) listed.Add(dir);
    }

    /// <summary>The look of a notes folder's files: names, sizes and modified times, in a fixed order (the persisted index works the same look out of its change folder's: <see cref="IndexDb.NotesLook(string)"/>).</summary>
    private static long Fingerprint(DirectoryInfo info) => IndexDb.LookOf(IndexDb.NotesLook(info.GetFiles("n*.md").Select(f => (f.Name, f.Length, f.LastWriteTimeUtc.Ticks))));

    /// <summary>
    /// One item's notes folder changed (a verification found it, or a tool wrote it): its folder alone is listed, and read again when its stamp differs; the next <see cref="Get()"/> assembles the notes from the entries
    /// without listing the other folders. An item the cache does not know (new, moved, gone) or another repository asks for a stamp of every folder at the next read. Nothing is read when nothing is held yet.
    /// </summary>
    public static void Refresh(string root, int id)
    {
        State s = Caches.S.Notes;
        lock (OpenSpecStoreApi.StepsGate)
        lock (s.Gate)
        {
            if (!s.Entries.TryGetValue(root, out Entry? e) || e.Generation != OpenSpecStoreApi.RepoGeneration || e.Read is null) return;
            if (!string.Equals(root, OpenSpecStoreApi.RepoRoot, StringComparison.OrdinalIgnoreCase) || ItemsCache.GetOrHead(id) is not WorkItems.PublicDTOs.WorkItem wi) { e.Outside = -1; Behind(s, root); return; }
            string dir = Path.Combine(wi.Path, "notes");
            DirectoryInfo info = new(dir);
            Listed(s, dir);
            if (!info.Exists) { if (e.Folders.Remove(dir) | e.Absent.Add(dir)) { e.Dirty = true; Behind(s, root); } return; }
            long fingerprint = Fingerprint(info);
            if (e.Folders.TryGetValue(dir, out var old) && old.Fingerprint == fingerprint) return;   // the same files: nothing to read
            NotesFolderRead read = ReadFolder(dir, wi.Id, old.Folder);
            e.Folders[dir] = (fingerprint, wi.Archived ? NotesApi.Thin(read) : read);
            e.Absent.Remove(dir);
            e.Dirty = true;
            Behind(s, root);
        }
    }

    /// <summary>Something may have changed in the repository's notes without saying where: the next read stamps every notes folder and reads the ones whose stamp differs.</summary>
    public static void Refresh(string root)
    {
        State s = Caches.S.Notes;
        lock (s.Gate) if (s.Entries.TryGetValue(root, out Entry? e)) { e.Outside = -1; e.Dirty = true; Behind(s, root); }
    }

    /// <summary>The notes folders of the repository in scope as the index holds them, brought up to date first (as <see cref="Current"/>): what the notes repair settles, in the board writer.</summary>
    public static IReadOnlyList<NotesFolderRead> Folders()
    {
        State s = Caches.S.Notes;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        lock (OpenSpecStoreApi.StepsGate)
        lock (s.Gate)
        {
            Update(s, root, OpenSpecStoreApi.RepoGeneration, walk: true);
            s.Asks.TryRemove(root, out _);   // the repair that asked is the one running
            s.Entries.TryGetValue(root, out Entry? e);
            if (e is null) return [];
            List<NotesFolderRead> all = [.. e.Folders.Values.Select(f => f.Folder)];
            HashSet<NotesFolderRead> expand = [.. NotesApi.ToExpand(all)];   // #wi254 2.18: an archived folder is read whole only when it holds what the repair settles; it stays thin in the index
            if (expand.Count == 0) return all;
            return [.. e.Folders.Select(p => expand.Contains(p.Value.Folder) ? Whole(root, p.Key, p.Value.Fingerprint, p.Value.Folder.WorkItemId) : p.Value.Folder)];
        }
    }

    /// <summary>A notes folder read whole, not kept: from the persisted index when it holds this look, else from the files.</summary>
    private static NotesFolderRead Whole(string root, string notesDir, long fingerprint, int workItemId) =>
        IndexDb.Of(root)?.RestoreNotes(notesDir, fingerprint, workItemId) ?? ReadFolder(notesDir, workItemId, known: IndexDb.Of(root)?.KnownNotes(notesDir));

    /// <summary>
    /// An archived item's notes (#wi254 2.18: not held by the index): its folder is listed (no file opened) and its notes come from the persisted index when it holds that look, else from the files,
    /// into the bodies cache of the items used last. Empty when it has no notes folder.
    /// </summary>
    private static IReadOnlyList<Note> ArchivedNotes(string root, long generation, WorkItems.PublicDTOs.WorkItem item)
    {
        string dir = Path.Combine(item.Path, "notes");
        DirectoryInfo info = new(dir);
        if (!info.Exists) return [];
        List<FileInfo> files = [.. info.GetFiles("n*.md")];
        long fingerprint = IndexDb.LookOf(IndexDb.NotesLook(files.Select(f => (f.Name, f.Length, f.LastWriteTimeUtc.Ticks))));
        string stamp = fingerprint.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ItemBodies bodies = Caches.S.Bodies.Of(root, item.Id);
        if (bodies.Notes is { } held && held.Holds(generation, stamp)) return held.Value.Parsed;
        long newest = files.Select(f => f.LastWriteTimeUtc.Ticks).DefaultIfEmpty(0).Max();
        DateTime readAt = Caches.S.Items.Clock();
        NotesFolderRead folder = Whole(root, dir, fingerprint, item.Id);
        bodies.Notes = new(generation, stamp, newest, readAt, folder);
        return folder.Parsed;
    }

    /// <summary>A note no read holds (an archived item's, #wi254 2.18), for <see cref="NotesApi.Get"/>: its item's notes are read when asked (see <see cref="ArchivedNotes"/>). Null when no archived item has it.</summary>
    internal static Note? Archived(int id)
    {
        NotesRead read = Get();
        if (read.ArchivedOwner(id) is not int owner || ItemsCache.GetOrHead(owner) is not { Archived: true } item) return null;
        return ArchivedNotes(OpenSpecStoreApi.RepoRoot ?? "", OpenSpecStoreApi.RepoGeneration, item).FirstOrDefault(n => n.Id == id);
    }

    /// <summary>
    /// The start's paint from the persisted index (#wi254 C8): the notes of the open items as the database holds them (no notes folder listed or read), published as the repository's notes until the
    /// start's reconcile looks at the folders (it lists them and reads none whose look is the database's). Returns how many notes were painted.
    /// </summary>
    internal static int Paint(string root, IndexDb.Painted painted)
    {
        State s = Caches.S.Notes;
        long generation = OpenSpecStoreApi.RepoGeneration;
        Dictionary<string, int> ids = ItemsCache.Board().Items.ToDictionary(i => i.Path, i => i.Id, StringComparer.OrdinalIgnoreCase);
        lock (OpenSpecStoreApi.StepsGate)
        lock (s.Gate)
        {
            if (s.Entries.TryGetValue(root, out Entry? have) && have.Generation == generation && have.Read is not null) return 0;
            Entry e = new() { Generation = generation };
            List<NotesFolderRead> folders = [];
            foreach ((string dir, (string fingerprint, IReadOnlyList<SavedNote> notes)) in painted.Notes)
            {
                if (!ids.TryGetValue(dir, out int id)) continue;
                NotesFolderRead read = NotesApi.Restore(notes, id);
                string notesDir = Path.Combine(dir, "notes");
                e.Folders[read.Dir ?? notesDir] = (IndexDb.LookOf(fingerprint), read);
                folders.Add(read);
            }
            foreach (string dir in painted.NoNotes) e.Absent.Add(Path.Combine(dir, "notes"));
            NotesRead read0 = NotesApi.Settle(folders);
            (e.Version, e.Outside, e.Cursor, e.Read, e.Asked) = (OpenSpecStoreApi.Version, OpenSpecStoreApi.OutsideVersion, OpenSpecStoreApi.ChangesSince(long.MaxValue).Cursor, read0, string.Join('\n', read0.Unsettled));
            s.Entries[root] = e;
            s.Published[root] = new Published(generation, e.Version, e.Outside, read0);
            return read0.Notes.Count;
        }
    }

    // ── Bodies (#wi254 C8b): a note holds its header; its body is read when asked ──

    /// <summary>The note bodies read last, by file and stamp: at most <see cref="Bound"/>, the one used longest ago makes room. Counts where the bodies came from (a test reads them).</summary>
    internal sealed class BodyLru
    {
        /// <summary>How many bodies are kept.</summary>
        public const int Bound = 200;
        private readonly object gate = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, string Body)>> map = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Key, string Body)> order = new();
        public int DbReads, FileReads, Hits;

        public int Count { get { lock (gate) return map.Count; } }

        public bool TryGet(string key, out string body)
        {
            lock (gate)
            {
                if (map.TryGetValue(key, out var node)) { order.Remove(node); order.AddFirst(node); body = node.Value.Body; Hits++; return true; }
                body = "";
                return false;
            }
        }

        public void Add(string key, string body)
        {
            lock (gate)
            {
                if (map.TryGetValue(key, out var had)) order.Remove(had);
                map[key] = order.AddFirst((key, body));
                while (map.Count > Bound && order.Last is { } last) { map.Remove(last.Value.Key); order.RemoveLast(); }
            }
        }

        public void Clear() { lock (gate) { map.Clear(); order.Clear(); } }
    }

    /// <summary>
    /// A note's body, for <see cref="Note.Body"/> (installed by <see cref="Caches.Install"/>): from the bodies read last; else from the persisted index of the note's repository when it holds the file
    /// with the note's stamp (a read-only connection: the writer is not waited for); else from the file as it is now. Never kept in the note.
    /// </summary>
    internal static string? Body(Note note)
    {
        BodyLru lru = Caches.S.NoteBodies;
        string key = note.Path + "\n" + note.Stamp;
        if (lru.TryGet(key, out string body)) return body;
        string? kept = note.Stamp.Length > 0 ? IndexDb.Holding(note.Path)?.NoteBody(note.Path, note.Stamp) : null;
        if (kept is null) { Interlocked.Increment(ref lru.FileReads); body = NotesApi.ReadBody(note.Path); }
        else { Interlocked.Increment(ref lru.DbReads); body = kept; }
        lru.Add(key, body);
        return body;
    }

    public static IReadOnlyList<Note> All() => Get().Notes;

    /// <summary>Whether the notes of <paramref name="root"/> were assembled in this run (no file read, no lock).</summary>
    internal static bool Assembled(string root) =>
        Caches.S.Notes.Published.TryGetValue(OpenSpecStoreApi.RepoRoot ?? root, out Published? p) && p.Generation == OpenSpecStoreApi.RepoGeneration;

    /// <summary>
    /// One item's notes. When all the notes are held and nothing changed without naming its item they are picked from there (looking again only at the folders written to); otherwise only this item's notes/ folder is read (the other items' are not opened), into the bodies cache
    /// (the items used last), and read again only when its files' names, sizes or modified times differ. A page of one item does not settle id collisions across all the notes: <see cref="Get()"/> does, when all notes are asked for.
    /// </summary>
    public static IReadOnlyList<Note> ForWorkItem(int workItemId)
    {
        State s = Caches.S.Notes;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        if (ItemsCache.GetOrHead(workItemId) is { Archived: true } archived) return ArchivedNotes(root, generation, archived);   // #wi254 2.18: not held by the index
        bool warm = s.Published.TryGetValue(root, out Published? last) && last.Generation == generation && last.Outside == OpenSpecStoreApi.OutsideVersion;   // no lock: a pass running elsewhere is not waited for
        if (warm) return Get().Notes.Where(n => n.WorkItemId == workItemId).ToList();   // all notes are warm and nothing moved unnamed: assembling again looks only at the folders written to
        if (ItemsCache.GetOrHead(workItemId) is not WorkItems.PublicDTOs.WorkItem item) return [];
        if (FromIndex(root, generation, item) is { } indexed) return indexed;   // the index holds the repository's notes: this folder is looked at (its files' stamp) and read only when it differs
        string dir = Path.Combine(item.Path, "notes");
        DirectoryInfo info = new(dir);
        if (!info.Exists) return [];
        List<FileInfo> files = [.. info.GetFiles("n*.md").OrderBy(f => f.FullName, StringComparer.CurrentCulture)];
        string stamp = dir + "|" + string.Join('\n', files.Select(f => $"{f.Name}|{f.Length}|{f.LastWriteTimeUtc.Ticks}"));
        long newest = files.Select(f => f.LastWriteTimeUtc.Ticks).DefaultIfEmpty(0).Max();
        ItemBodies bodies = Caches.S.Bodies.Of(root, workItemId);
        if (bodies.Notes is { } held && held.Holds(generation, stamp)) return held.Value.Parsed;
        DateTime readAt = Caches.S.Items.Clock();   // taken before reading, so a write during the read shows as racy
        NotesFolderRead folder = ReadFolder(dir, workItemId);
        bodies.Notes = new(generation, stamp, newest, readAt, folder);
        return folder.Parsed;
    }

    /// <summary>
    /// One item's notes from the index when the repository's notes are held (null when they are not: nothing was assembled yet). The folder goes through <see cref="Refresh(string, int)"/>, the index's one
    /// routine for a single folder: it is stamped and read from disk only when the stamp differs from what the index holds. The page asks and never writes the index. The next <see cref="Get()"/> assembles from it.
    /// </summary>
    private static IReadOnlyList<Note>? FromIndex(string root, long generation, WorkItems.PublicDTOs.WorkItem item)
    {
        State s = Caches.S.Notes;
        bool steps = false, gate = false;
        try
        {
            Monitor.TryEnter(OpenSpecStoreApi.StepsGate, ref steps);
            if (steps) Monitor.TryEnter(s.Gate, ref gate);
            if (!gate) return null;   // a merge or the background pass holds the index: this one folder is read on its own instead of waiting (#wi247 1.41)
            if (!s.Entries.TryGetValue(root, out Entry? e) || e.Generation != generation || e.Read is null) return null;
            Refresh(root, item.Id);
            string dir = Path.Combine(item.Path, "notes");
            if (!e.Folders.TryGetValue(dir, out var held)) return e.Absent.Contains(dir) ? [] : null;
            NotesApi.Rebind(held.Folder, item.Id);
            return held.Folder.Parsed;
        }
        finally
        {
            if (gate) Monitor.Exit(s.Gate);
            if (steps) Monitor.Exit(OpenSpecStoreApi.StepsGate);
        }
    }

    public static Note? Get(int id) => Get().Notes.FirstOrDefault(n => n.Id == id) ?? Archived(id);

    /// <summary>Forgets what was read of a repository (all of them without a root): the next read goes to disk.</summary>
    public static void Invalidate(string? root = null)
    {
        State s = Caches.S.Notes;
        lock (s.Gate) { if (root is null) s.Entries.Clear(); else s.Entries.Remove(root); }
        if (root is null) s.Published.Clear(); else s.Published.TryRemove(root, out _);
        if (root is null) Caches.S.NoteBodies.Clear();   // keyed by file and stamp: a repository's own entries are let go as they age
    }
}
