namespace TaskManager.AppState;

/// <summary>
/// Everything the caches hold, so a test can have its own: the app has one state; a test runs against its own (<see cref="Caches.Isolated"/>),
/// as the modules do, and caches of tests that run at the same time never meet.
/// </summary>
internal sealed class CacheState
{
    public readonly ItemsCache.State Items = new();
    public readonly NotesCache.State Notes = new();
    public readonly FeaturesCache.State Features = new();
    public readonly BoardConfigCache.State Config = new();
    public readonly GitCache.State Git = new();
    public readonly RenderedCache.State Rendered = new();
    public readonly TestResultsCache.State TestResults = new();
    public readonly DocsIndex.State Docs = new();
    /// <summary>What the pages read of items on demand (descriptions, events, notes), for the last 64 items used.</summary>
    public readonly BodyCache Bodies = new();
    /// <summary>The note bodies read last (#wi254 C8b: a note holds its header only; its body is read from the persisted index, else its file, when asked).</summary>
    public readonly NotesCache.BodyLru NoteBodies = new();
    /// <summary>Raised on the pool when a cache's background update brought something new (see <see cref="Caches.Landed"/>).</summary>
    public Action? Landed;
    /// <summary><see cref="Landed"/> with the repository it landed for (see <see cref="Caches.LandedIn"/>).</summary>
    public Action<string>? LandedIn;
    /// <summary>How many times <see cref="Landed"/> was raised: part of what a page's read depends on (see RepoPage), so a landing that comes right after a read is not taken for its echo.</summary>
    public long Landings;
    /// <summary>The board writer of each repository (<see cref="BoardWriter.For"/>), by full path.</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<BoardWriter>> Writers = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Raised on a writer's thread after a command wrote (see <see cref="Caches.Written"/>).</summary>
    public Action<string>? Written;
    /// <summary>A read or a check found something only a repair command may change (see <see cref="Caches.RepairAsked"/>).</summary>
    public Action<string, string>? RepairAsked;
    /// <summary>A reconcile found item files changed with no event (see <see cref="Caches.AdoptAsked"/>).</summary>
    public Action<string, IReadOnlyCollection<string>>? AdoptAsked;
    /// <summary>A repair command renumbered something (see <see cref="Caches.Repaired"/>).</summary>
    public Action<string, Notes.PublicDTOs.DuplicateRepairs>? Repaired;
    /// <summary>The persisted index (SQLite, #wi254 C8) of each repository, by full path (see <see cref="IndexDb.Of"/>).</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, IndexDb> Indexes = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>How long a writer waits with no commit before its index's idle maintenance (WAL checkpoint, FTS optimize); a test makes it short.</summary>
    public TimeSpan IndexIdleAfter = TimeSpan.FromSeconds(10);
    /// <summary>The clock of the caches' waits (the index's idle timer, the searches' quiet time); a test moves it by hand.</summary>
    public TimeProvider Time = TimeProvider.System;
    /// <summary>A test seam: called inside an index commit's transaction before it commits (a test throws, as a kill mid-transaction would leave it). Null in the app.</summary>
    public Action? IndexBeforeCommit;
    /// <summary>A test seam: called by a start's paint from the index database right before it reads the database (a test holds it, as a slow first launch would). Null in the app.</summary>
    public Action? IndexBeforePaint;
    /// <summary>A test seam: called by a reader of the index database before it takes a read-only connection (a test holds it, as a busy disk would). Null in the app.</summary>
    public Action? IndexBeforeRead;
    /// <summary>
    /// How much one index commit writes at most (#wi254 C8b): folders (an item's row, or a notes folder's rows) and time. A first build of a large board is many commits, each a writer command of its
    /// own (<see cref="BoardWriter.IndexBuild"/>), so the commands queued meanwhile (an agent's call) run between them. A test makes it one folder.
    /// </summary>
    public int IndexBatchFolders = 400;
    /// <summary>A board with more change folders than this whose notes were never read has its duplicate repair wait for the notes to be read on the pool (#wi254 C8b); a test makes it 0.</summary>
    public int RepairDeferAbove = 1000;
    public TimeSpan IndexBatchTime = TimeSpan.FromMilliseconds(250);
    /// <summary>A test seam: called by the writer after an index commit that left folders to write (a test queues a command there, or counts the batches). Null in the app.</summary>
    public Action? IndexBatched;
    /// <summary>The quiet time of <see cref="ItemsCache.Search"/>: a newer search of a repository within it replaces the older one.</summary>
    public TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(150);
    /// <summary>The last search asked per repository (<see cref="ItemsCache.Search"/>'s debounce).</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> SearchTickets = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The app's chat store (#wi263): where the board writer's IndexChats finds a repository's chats folder. Set by the store when it is made; null where no chats are kept.</summary>
    public TaskManager.Agents.ChatStore? Chats;   // ponytail: one store per state; two stores of one state (two computers in one test) share the last one's folders, which only matters with an index kept
}

/// <summary>All caching of the app lives in this folder: one static class per kind of data, each remembering the module versions it was read at.</summary>
public static class Caches
{
    /// <summary>A test seam: the caches of the code running from where it was set (one set per test); null = the process-wide ones, which is all the app ever uses.</summary>
    internal static readonly AsyncLocal<CacheState?> Isolated = new();

    private static readonly CacheState Shared = new();

    internal static CacheState S => Isolated.Value ?? Shared;

    private static int installed;

    /// <summary>
    /// A cache that answered the window from what it held and updated itself on the pool (<see cref="ItemsCache.Board"/>, <see cref="NotesCache.Snapshot"/>, <see cref="TestResultsCache.Known"/>, <see cref="DocsIndex"/>) brought
    /// something new: the workspace tells the pages, which read again. Raised on the pool, never under a cache's lock.
    /// </summary>
    public static event Action? Landed
    {
        add { lock (S) S.Landed += value; }
        remove { lock (S) S.Landed -= value; }
    }

    /// <summary>
    /// <see cref="Landed"/> with the repository (full path, "" when none was in scope) whose cache brought something new: a workspace tells its pages only of the projects it has open (#wi254 2.20:
    /// a write or a read in a repository an agent or a tool reached in passing drew every page again).
    /// </summary>
    public static event Action<string>? LandedIn
    {
        add { lock (S) S.LandedIn += value; }
        remove { lock (S) S.LandedIn -= value; }
    }

    /// <summary>A board writer's command wrote in the repository it names (on the writer's thread): the workspace tells the pages after the writes' quiet time, and the sync follows.</summary>
    public static event Action<string>? Written
    {
        add { lock (S) S.Written += value; }
        remove { lock (S) S.Written -= value; }
    }

    /// <summary>
    /// A read or a check found something only a repair may change (notes whose name and id disagree, a folder that appeared from outside): the repository (full path) and the command
    /// (<see cref="BoardWriter.RepairDuplicates"/>, <see cref="BoardWriter.SettleNotes"/>). The workspace queues it on that repository's writer when the repository is open; nothing
    /// else does (#wi254 C4: readers never write, they ask). Raised on whatever thread read; the handler must only queue.
    /// </summary>
    public static event Action<string, string>? RepairAsked
    {
        add { lock (S) S.RepairAsked += value; }
        remove { lock (S) S.RepairAsked -= value; }
    }

    /// <summary>
    /// A reconcile's walk found item files changed with no event (#wi246 decision 3, #wi254 C6): the repository (full path) and the change folders it found them in (full paths). The workspace hands
    /// them to the board sync, which queues an AdoptEdits command on the repository's writer that looks at those folders only (#wi254 2.12). Raised on the writer's thread; the handler must only queue.
    /// </summary>
    public static event Action<string, IReadOnlyCollection<string>>? AdoptAsked
    {
        add { lock (S) S.AdoptAsked += value; }
        remove { lock (S) S.AdoptAsked -= value; }
    }

    internal static void AskAdopt(string root, IReadOnlyCollection<string> folders)
    {
        if (root.Length == 0 || folders.Count == 0) return;
        try { S.AdoptAsked?.Invoke(root, folders); }
        catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(TaskManager.Helpers.AppLog.Logger(nameof(Caches)), e, "Asking for AdoptEdits in {Root} failed", root); }
    }

    /// <summary>A repair command renumbered items or notes of the repository (on the writer's thread): the workspace says so in every window.</summary>
    public static event Action<string, Notes.PublicDTOs.DuplicateRepairs>? Repaired
    {
        add { lock (S) S.Repaired += value; }
        remove { lock (S) S.Repaired -= value; }
    }

    internal static void AskRepair(string root, string command)
    {
        if (root.Length == 0) return;
        try { S.RepairAsked?.Invoke(root, command); }
        catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(TaskManager.Helpers.AppLog.Logger(nameof(Caches)), e, "Asking for {Command} in {Root} failed", command, root); }
    }

    private static long trimmedAt, heldAfterTrim, landedAt;

    /// <summary>
    /// Gives the memory a load or a burst of work left behind back to Windows (#wi254 2.18). At 50 times the owner's board the start left 317 MB committed for 112 MB live (its large listings fragment
    /// the heap: 42% of gen 2 and 75% of the large-object heap free), and the snapshots each write publishes die in gen 2 and the large-object heap, which are collected seldom. When the heap holds
    /// more than 32 MB beyond what the last trim kept, one blocking, compacting collection that decommits what it frees. At most every 10 s; called off the window's thread and off the writers (the
    /// start's end and the writer's idle maintenance): about 100 ms at 50x, nothing when there is nothing to gain. #wi254 2.19: only when the board is idle (no writer has commands queued, nothing
    /// landed for 2 s), so the pause never falls in an agent's burst or while the pages draw; no longer after every reconcile. Says what it did.
    /// </summary>
    internal static string TrimMemory(string after)
    {
        if (S.Writers.Values.Any(w => w.IsValueCreated && w.Value.Waiting > 0)) return "busy";
        if (Environment.TickCount64 - Interlocked.Read(ref landedAt) < 2000) return "landed";
        long heap = GC.GetTotalMemory(forceFullCollection: false);
        if (heap - Interlocked.Read(ref heldAfterTrim) < 32L << 20) return "small";
        long now = Environment.TickCount64, last = Interlocked.Read(ref trimmedAt);
        if (last != 0 && now - last < 10_000) return "soon";
        if (Interlocked.CompareExchange(ref trimmedAt, now, last) != last) return "soon";   // another caller is trimming
        long before = GC.GetGCMemoryInfo().TotalCommittedBytes;
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Interlocked.Exchange(ref heldAfterTrim, GC.GetTotalMemory(forceFullCollection: false));
        Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(TaskManager.Helpers.AppLog.Logger(nameof(Caches)), "memory trimmed after {After}: the heap committed {Before} MB, now {Now} MB, in {Ms} ms",
            after, before >> 20, GC.GetGCMemoryInfo().TotalCommittedBytes >> 20, (int)watch.ElapsedMilliseconds);
        return "trimmed";
    }

    /// <summary>How many background updates brought something new so far (<see cref="Landed"/>).</summary>
    public static long Landings => Interlocked.Read(ref S.Landings);

    internal static void RaiseLanded()
    {
        Interlocked.Increment(ref S.Landings);
        Interlocked.Exchange(ref landedAt, Environment.TickCount64);
        try { S.Landed?.Invoke(); S.LandedIn?.Invoke(OpenSpecStore.OpenSpecStoreApi.RepoRoot ?? ""); }
        catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(TaskManager.Helpers.AppLog.Logger(nameof(Caches)), e, "Telling the pages a cache update landed failed"); }
    }

    /// <summary>
    /// Hands the modules their cached reads (once; the app calls it at start, a test at its first test). A module answers its own Api calls from the cache of its kind,
    /// so the code inside it and the tool calls see what the screens see; with none installed a module reads afresh on every call.
    /// </summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref installed, 1) == 1) return;
        WorkItems.WorkItemsApi.UseBoard(ItemsCache.Current, ItemsCache.LastSeen);
        WorkItems.WorkItemsApi.UseWhole(ItemsCache.Whole);   // an archived item asked by number: the index database's, not held by the board (#wi254 2.16)   // the module and the tools read the change folders as they are now (on the pool); the pages read ItemsCache.Board/All/Get, which never walk them
        Notes.NotesApi.UseNotes(NotesCache.Current, NotesCache.Folders, NotesCache.ForWorkItem);   // the module and the tools read the files as they are now (on the pool); the window reads NotesCache.Snapshot
        Notes.NotesApi.UseBodies(NotesCache.Body);
        Notes.NotesApi.UseArchived(NotesCache.Archived);   // a note of an archived item asked by number: read when asked, not held (#wi254 2.18)   // a note's body: the bodies read last, the persisted index, else its file (#wi254 C8b)
        OpenSpecStore.OpenSpecStoreApi.UseIndexMax(ItemsCache.MaxId);   // new numbers: the counter and the published board's highest, no file read (#wi254 C1)
        WorkItems.WorkItemsApi.UseDescriptions(ItemsCache.Description);
        WorkItems.WorkItemsApi.UseEvents(ItemsCache.Events);
        WorkItems.WorkItemsApi.UseNoteTimes(dir => IndexDb.Holding(dir)?.NoteTimes(dir));   // a folder read takes its known notes' created times from the index database, not their heads (#wi254 2.18)
        Features.FeaturesApi.UseReader(FeaturesCache.Get);
        GitHistory.GitHistoryApi.UseReads(new(GitCache.Changes, GitCache.Log, GitCache.Single, GitCache.People, GitCache.Uncommitted));
        LinkedTestRuns.LinkedTestRunsApi.UseReader(TestResultsCache.Get);
    }

    /// <summary>Forgets what every cache read of a repository (of all of them without a root): the next reads go to the modules.</summary>
    public static void Invalidate(string? root = null)
    {
        ItemsCache.Invalidate(root);
        NotesCache.Invalidate(root);
        FeaturesCache.Invalidate(root);
        BoardConfigCache.Invalidate(root);
        TestResultsCache.Invalidate(root);
        GitCache.Invalidate(root);
        RenderedCache.Invalidate();
        DocsIndex.Invalidate();
    }
}
