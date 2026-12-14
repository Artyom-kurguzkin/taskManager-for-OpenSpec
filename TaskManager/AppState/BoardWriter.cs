using System.Collections.Concurrent;
using System.Threading.Channels;
using GitHistory;
using OpenSpecStore;
using TaskManager.Helpers;
using WorkItems.PublicDTOs;

namespace TaskManager.AppState;

/// <summary>
/// A named change of one repository's board: the module command it runs (<see cref="Run"/>), and what runs after it succeeded, before anyone is told (<see cref="Written"/>, on the writer's thread).
/// <see cref="Quiet"/>: a check (a repair, a reconcile) that tells the pages only when it wrote. <see cref="Folders"/>: the change folders (or files) it is about to write, re-stamped before it runs
/// so an outside edit of them is taken in first (plan §3.1 step 1, #wi254 C5); config.yaml always is.
/// </summary>
public sealed record BoardCommand(string Name, Func<(bool Success, string Message)> Run, Action? Written = null, bool Quiet = false, IReadOnlyList<string>? Folders = null);

/// <summary>
/// What a command did: its result, the writer's sequence number after it (moved only by a command that wrote), and the board as the writer published it after the command (the snapshot a page reads
/// its own write from: no wait for the quiet time or a background pass).
/// </summary>
public sealed record CommandResult(bool Success, string Message, long Seq, BoardRead? Board)
{
    public void Deconstruct(out bool success, out string message) => (success, message) = (Success, Message);
}

/// <summary>
/// The board writer of one repository (plan single-writer-index §3.1, #wi254 C3): every change of its board, from a page, an agent's tool call or the start's checks, is a <see cref="BoardCommand"/> in
/// one queue drained by one task on the pool, strictly in order. Per command: the module command runs (its files written through the store as before, under the folder's lock), the index takes in
/// what it wrote (<see cref="ItemsCache.Current()"/> patches the written folders), <see cref="Seq"/> moves, and the workspace is told once per burst (<see cref="Caches.Written"/>: the 300 ms quiet
/// time, then the pages and the sync). Nothing here runs on the window's thread; repositories write in parallel, each in its own queue. A command that throws is a refusal: the loop goes on.
/// One per open repository (decision 6): the workspace makes it when the repository opens and closes it with the tab; an agent's call on a repository the app has not open gets one too.
/// </summary>
public sealed class BoardWriter : IDisposable
{
    private sealed record Queued(BoardCommand Command, ExecutionContext? Context, TaskCompletionSource<CommandResult> Done);

    private readonly Channel<Queued> queue = Channel.CreateUnbounded<Queued>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CacheState caches;
    private readonly Task loop;
    private long seq;
    private long reconciled = long.MinValue;   // Environment.TickCount64 of the last reconcile queued
    private long walkedAt = -1;                // the watcher's report count when the last walk of everything began (-1: none yet, or no watcher)
    private Task idle = Task.CompletedTask;
    private readonly object idleGate = new();
    private readonly object repairGate = new();
    private readonly Dictionary<string, Task<CommandResult>> waitingRepairs = new(StringComparer.Ordinal);   // a repair queued and not started yet, by command name: asking again joins it
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ran = new(StringComparer.Ordinal);
    private readonly object reconcileGate = new();
    private Task<CommandResult>? waitingReconcile;   // a Reconcile queued and not started yet: asking again joins it
    private HashSet<string>? waitingPaths;            // what it looks at: these paths, or everything (null)
    private int completedAtStart;                     // 1 once the first reconcile completed the unfinished moves
    private int repairAfterRead;                      // 1 when a duplicate repair was asked while the first read was in batches: queued once it is whole
    private int notesAfterRead;                       // 1 when that repair is queued: the notes of the folders the read brought are read on the pool first

    /// <summary>The command that takes outside edits into the index (<see cref="Reconcile"/>).</summary>
    public const string ReconcileCommand = "Reconcile";

    /// <summary>The duplicate-number repair of work items and notes (#wi254 C4).</summary>
    public const string RepairDuplicates = "RepairDuplicates";
    /// <summary>The notes repair alone: names and ids that disagree, numbers two notes carry (#wi254 C4).</summary>
    public const string SettleNotes = "SettleNotes";

    /// <summary>
    /// #wi254 C6: an item file changed with no event (a hand edit, an editor) becomes this computer's events (#wi246 decision 3). The reconcile asks for it (<see cref="Caches.RepairAsked"/>)
    /// when its walk found an item file other than a log changed; the board sync, which keeps what the events said last, queues it on this writer.
    /// </summary>
    public const string AdoptEdits = "AdoptEdits";

    /// <summary>#wi254 C6: the board files a git merge left unmerged are merged and staged (MergeResolver), in the writer, not on git's watcher.</summary>
    public const string ResolveMerge = "ResolveMerge";

    /// <summary>#wi263: the chat files taken into the chat index (<see cref="IndexChats"/>).</summary>
    public const string IndexChatsCommand = "IndexChats";

    private readonly object chatsGate = new();
    private readonly HashSet<string> chatsChanged = new(StringComparer.Ordinal), chatsRemoved = new(StringComparer.Ordinal), chatsReplaced = new(StringComparer.Ordinal);
    private bool chatsAll;

    /// <summary>
    /// Queues the one command that brings the chat index up to date (#wi263), coalesced like a repair: <paramref name="changed"/> chat ids are read from where the last read stopped (a turn ended here),
    /// <paramref name="replaced"/> ones whole again (a file rewritten, not appended to), <paramref name="removed"/> ones lose their rows (the prune moved them); with nothing named the chats folder is listed and
    /// compared with the stamps (the open and each reconcile). Quiet, on the writer's thread, never the window's; the pages are told (<see cref="Caches.LandedIn"/>) when rows changed. Nothing is queued where no
    /// index or no chat store is kept.
    /// </summary>
    public Task<CommandResult> IndexChats(IReadOnlyCollection<string>? changed = null, IReadOnlyCollection<string>? removed = null, IReadOnlyCollection<string>? replaced = null)
    {
        if (caches.Chats is not { } store || IndexDb.Of(Root) is null) return Task.FromResult(new CommandResult(true, "", Seq, null));
        lock (chatsGate)
        {
            if (changed is null && removed is null && replaced is null) chatsAll = true;
            chatsChanged.UnionWith(changed ?? []);
            chatsRemoved.UnionWith(removed ?? []);
            chatsReplaced.UnionWith(replaced ?? []);
        }
        return Once(IndexChatsCommand, () =>
        {
            bool all;
            string[] ch, rm, rp;
            lock (chatsGate)
            {
                (all, ch, rm, rp) = (chatsAll, [.. chatsChanged], [.. chatsRemoved], [.. chatsReplaced]);
                chatsAll = false;
                chatsChanged.Clear(); chatsRemoved.Clear(); chatsReplaced.Clear();
            }
            if (IndexDb.Of(Root) is { } db && db.IndexChats(store.Folder(Root), all ? null : ch, rm, rp)) Caches.RaiseLanded();   // the chats list and the panel read again
            return (true, "");
        });
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Name, long Seq, bool Wrote)> history = new();

    /// <summary>The last commands that ran, in the order they ran: name, the writer's sequence after it and whether it wrote (a test reads the order; at most 256 are kept).</summary>
    internal IReadOnlyList<(string Name, long Seq, bool Wrote)> History => [.. history];

    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Name, double Ms)> timings = new();

    /// <summary>How long the last commands took, in the order they ran (a measurement reads it; at most 256 are kept).</summary>
    internal IReadOnlyList<(string Name, double Ms)> Timings => [.. timings];

    private volatile string? running;
    private int waiting;

    /// <summary>How many commands are queued and not started (a test's seam waits for a command it queued from another thread).</summary>
    internal int Waiting => Volatile.Read(ref waiting);

    /// <summary>The name of the command running now, null between commands (a test asks it from a seam inside a step).</summary>
    internal string? Running => running;

    /// <summary>The repository's root (full path).</summary>
    public string Root { get; }

    /// <summary>How many commands wrote so far: what the board published after the last of them is at.</summary>
    public long Seq => Interlocked.Read(ref seq);

    private BoardWriter(string root, CacheState caches)
    {
        Root = root;
        this.caches = caches;
        loop = Task.Run(Drain);   // one task for the writer's life; it carries no caller's state (each command runs in its own, see Run)
    }

    /// <summary>The writer of <paramref name="root"/>: the one already made, or a new one.</summary>
    public static BoardWriter For(string root)
    {
        CacheState s = Caches.S;
        string key = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return s.Writers.GetOrAdd(key, k => new Lazy<BoardWriter>(() => new BoardWriter(k, s))).Value;
    }

    /// <summary>Closes the writer of <paramref name="root"/>, if there is one (its queued commands still run; a later <see cref="For"/> makes a new one).</summary>
    internal static void Close(string root)
    {
        string key = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Caches.S.Writers.TryRemove(key, out Lazy<BoardWriter>? w) && w.IsValueCreated) w.Value.Dispose();
    }

    /// <summary>The start painted from the persisted index: the sequence goes on from the one it saved (once, before any command wrote).</summary>
    internal void Resume(long saved) => Interlocked.CompareExchange(ref seq, saved, 0);

    /// <summary>Waits until every writer's queue is empty: the commands asked so far have run.</summary>
    internal static Task Idle() => Task.WhenAll(Caches.S.Writers.Values.Where(w => w.IsValueCreated).Select(w => w.Value.IdleTask));

    private Task IdleTask { get { lock (idleGate) return idle; } }

    /// <summary>Queues the command; the task ends when it ran. The caller's ambient state (a test's modules, the call's actor and trace) goes with it; the repository is this writer's.</summary>
    public Task<CommandResult> Do(BoardCommand command)
    {
        Queued q = new(command, ExecutionContext.Capture(), new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        Interlocked.Increment(ref waiting);
        lock (idleGate)
        {
            if (!queue.Writer.TryWrite(q)) q.Done.SetResult(new CommandResult(false, $"{Path.GetFileName(Root)} was closed: nothing was written.", Seq, null));
            idle = q.Done.Task;   // FIFO: the last one queued is the last one to end
        }
        return q.Done.Task;
    }

    /// <summary><see cref="Do(BoardCommand)"/> for a command given as a call.</summary>
    public Task<CommandResult> Do(string name, Func<(bool Success, string Message)> run, Action? written = null) => Do(new BoardCommand(name, run, written));

    /// <summary>
    /// The 2 s rule of an agent's call (plan §3.1): a <see cref="Reconcile"/> of everything is queued when the last one was queued longer ago than <paramref name="age"/>, so a call that follows sees an
    /// outside edit; the call that awaits it queues itself after the duplicate repair the reconcile queued, if any. Null when one is recent enough, and (#wi254 2.16: the watcher as the hint, the timer's
    /// walk as the guarantee) when the repository's file watcher runs and reported nothing since the last walk of everything began.
    /// </summary>
    public Task<CommandResult>? ReconcileIfOlder(TimeSpan age)
    {
        long now = Environment.TickCount64, last = Interlocked.Read(ref reconciled);
        if (last != long.MinValue && now - last < age.TotalMilliseconds) return null;
        if (OpenSpecStoreApi.WatcherReports(Root) is long reports && reports == Interlocked.Read(ref walkedAt)) return null;
        return Reconcile();
    }

    /// <summary>
    /// Queues the one command by which edits made outside the app enter the index (#wi254 C5; plan §3.1 "the reconcile loop"): the store's walk of <paramref name="paths"/>' change folders (null: of
    /// everything, as at start, after a git change, on the timer or when the watcher lost track) against the stamps it holds, every folder that differs (or was racy) read again and nothing else, the
    /// files winning. Then: the duplicate repair queued when the board's shape moved (a folder appeared, moved or went, an id or a note's number may have changed), and every merge, archive or fold
    /// that wrote its intent and never its end, with its sources still there, completed (at the first reconcile, any; later, those begun a minute ago or more). Asked again while one waits, the same
    /// task is returned with the paths added (a burst of triggers is one command). Quiet: the pages are told only when it found something.
    /// </summary>
    public Task<CommandResult> Reconcile(IReadOnlyCollection<string>? paths = null)
    {
        Interlocked.Exchange(ref reconciled, Environment.TickCount64);
        lock (reconcileGate)   // held while queued: the command's start (which takes it) cannot run before it is listed as waiting
        {
            if (waitingReconcile is { } waiting)
            {
                if (paths is null) waitingPaths = null;
                else waitingPaths?.UnionWith(paths);
                return waiting;
            }
            waitingPaths = paths is null ? null : new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            Task<CommandResult> task = Do(new BoardCommand(ReconcileCommand, () =>
            {
                IReadOnlyCollection<string>? under;
                lock (reconcileGate) { under = waitingPaths is null ? null : [.. waitingPaths]; waitingReconcile = null; waitingPaths = null; }
                return RunReconcile(under);
            }, Quiet: true));
            waitingReconcile = task;
            return task;
        }
    }

    /// <summary>The reconcile, in the writer (see <see cref="Reconcile"/>).</summary>
    private (bool Success, string Message) RunReconcile(IReadOnlyCollection<string>? under)
    {
        ran.AddOrUpdate(under is null ? ReconcileCommand + "(all)" : ReconcileCommand + "(paths)", 1, (_, n) => n + 1);
        long shape = OpenSpecStoreApi.ShapeVersion, cursor = OpenSpecStoreApi.ChangesSince(long.MaxValue).Cursor;
        long? reports = under is null ? OpenSpecStoreApi.WatcherReports(Root) : null;   // before the walk: a report during it asks for the next one
        OpenSpecStoreApi.Verify(null, under);   // the one walk: a listing against the held stamps; what differs is touched for the readers, the app's own writes are already in the stamps (no echo)
        if (reports is long seen) Interlocked.Exchange(ref walkedAt, seen);
        ItemsCache.Verify();   // the index takes in the folders that differ (a board painted from the saved index is checked against the walk first), from the same walk's stamps
        if (OpenSpecStoreApi.ShapeVersion != shape) _ = Repair(RepairDuplicates);   // a folder copied in, a pull, a sync: queued, not run here
        // #wi246 decision 3: queued after this command, by the sync that keeps what the events said, for the folders the walk found changed only (#wi254 2.12; a racy file looked at
        // again with the same content is not found at all, so it asks nothing)
        Caches.AskAdopt(Root, EditedWithoutEvent(OpenSpecStoreApi.ChangesSince(cursor).Paths));
        if (WriterLock.Refusal(Root) is null) CompleteMoves();   // decision 3: only the holder of the board's writer lock completes a move (another instance may be in the middle of it)
        if (under is null) _ = IndexChats();   // #wi263: the chats folder listed against the index's stamps, queued behind this command
        return (true, "");
    }

    /// <summary>The change folders (full paths) in which the walk found an item's file changed (not a log: a log is events already) in this repository; empty when none.</summary>
    private HashSet<string> EditedWithoutEvent(IReadOnlyList<string> found)
    {
        string changes = Path.Combine(Root, "openspec", "changes");
        HashSet<string> folders = new(StringComparer.OrdinalIgnoreCase);
        foreach (string p in found)
        {
            if (!p.StartsWith(changes + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(p), "events.log", StringComparison.OrdinalIgnoreCase) || !File.Exists(p)) continue;
            string[] parts = p[(changes.Length + 1)..].Split(Path.DirectorySeparatorChar);
            if (parts.Length < 2) continue;   // a file in changes/ itself: no item's
            bool archived = parts[0].Equals("archive", StringComparison.OrdinalIgnoreCase);
            if (archived && parts.Length < 3) continue;
            folders.Add(archived ? Path.Combine(changes, parts[0], parts[1]) : Path.Combine(changes, parts[0]));
        }
        return folders;
    }

    /// <summary>Decision 7, second half: the merges, archives and folds that never finished are completed, one log line each.</summary>
    private void CompleteMoves()
    {
        bool atStart = Interlocked.Exchange(ref completedAtStart, 1) == 0;
        IReadOnlyList<string> completed;
        try { completed = WorkItems.WorkItemsApi.CompleteUnfinishedMoves(atStart ? TimeSpan.Zero : TimeSpan.FromMinutes(1)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(BoardWriter)), e, "Completing the unfinished moves of {Root} failed; the next reconcile tries again", Path.GetFileName(Root));
            return;
        }
        foreach (string line in completed)
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(BoardWriter)), "Completed an interrupted move in {Root}: {Move}", Path.GetFileName(Root), line);
    }

    /// <summary>
    /// Plan §3.1 step 1: before a command runs, the folders it is about to write (<see cref="BoardCommand.Folders"/>) and config.yaml are stamped again; one that changed outside is taken in first
    /// (read again, forgotten as last seen), so the command works on the files as they are instead of being refused as stale. A file that changes between this look and the write is still refused.
    /// </summary>
    private static void TakeInOutsideEdits(BoardCommand command)
    {
        if (OpenSpecStoreApi.RepoRoot is not string root) return;
        List<string> under = [OpenSpecStoreApi.ConfigFile(root), .. command.Folders ?? []];
        try { OpenSpecStoreApi.Verify(null, under); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // a look only: the command goes on
    }

    /// <summary>
    /// Queues a repair command (<see cref="RepairDuplicates"/> or <see cref="SettleNotes"/>) once: asked again while one of that name waits in the queue, the same task is returned (two triggers in one burst
    /// are one command). Fire and forget for a reader; nothing here waits. A repair that finds nothing writes nothing and moves no <see cref="Seq"/>.
    /// </summary>
    public Task<CommandResult> Repair(string name) => Once(name, name == SettleNotes ? RunSettleNotes : RunRepairDuplicates);

    /// <summary>
    /// Queues a quiet command of that name once: asked again while one of that name waits in the queue (not yet started), the same task is returned and <paramref name="run"/> is dropped (two
    /// triggers in one burst are one command). The repairs (<see cref="Repair"/>), the merge resolution and the adoption of hand edits (#wi254 C6) are queued this way.
    /// </summary>
    public Task<CommandResult> Once(string name, Func<(bool Success, string Message)> run)
    {
        lock (repairGate)   // held while queued: the command's start (which takes it) cannot run before it is listed as waiting
        {
            if (waitingRepairs.TryGetValue(name, out Task<CommandResult>? waiting)) return waiting;
            Task<CommandResult> task = Do(new BoardCommand(name, () =>
            {
                lock (repairGate) waitingRepairs.Remove(name);   // running: a trigger from now on queues another
                return run();
            }, Quiet: true));
            waitingRepairs[name] = task;
            return task;
        }
    }

    /// <summary>How many commands of that name this writer has started (a test counts the repairs).</summary>
    internal int Ran(string name) => ran.GetValueOrDefault(name);

    /// <summary>
    /// The duplicate repair, in the writer: work items only when a change folder appeared, went, moved or changed its number since the last repair (the folder stamp; provisional numbers are stamped
    /// from the shared counter first), then the notes. Merge's and fold's events first, refusals keep what they could not finish (the module commands, unchanged).
    /// </summary>
    /// #wi254 2.12: incremental against what the last repair saw, this run's or the saved index's: the work items only when the folder stamp moved (or two items carry one number in the index),
    /// the notes only when a note file's stamp moved since the last notes repair (from the walk's stamps: no listing, no note read). A warm start on an unchanged board reads no folder.
    private (bool Success, string Message) RunRepairDuplicates()
    {
        if (ItemsCache.Partial(Root)) { Interlocked.Exchange(ref repairAfterRead, 1); return (true, ""); }   // a first read in batches: the numbers are not all known yet; asked again once it is whole (#wi254 2.16)
        string stamp = WorkItems.WorkItemsApi.FolderStamp();
        bool folders = ItemsCache.LastScan(Root) != stamp || ItemsCache.LastSeen() is { } board && board.Items.Concat(board.Archived).GroupBy(i => i.Id).Any(g => g.Count() > 1);
        string notes = NotesDigest();
        if (!folders && ItemsCache.LastNotesRepair(Root) == notes) return (true, "");   // nothing moved since the last repair: nothing to read
        // a large board whose notes were never read (a first start), or whose first read just ended in batches (the notes of the folders it brought were never read, #wi254 2.16): they are read on
        // the pool, and the repair asks again then, so the writer is not held for minutes (#wi254 C8b)
        if (NotesUnread() || Interlocked.Exchange(ref notesAfterRead, 0) == 1)
        {
            _ = Task.Run(() =>
            {
                using (OpenSpecStoreApi.InRepo(Root)) _ = NotesCache.Current();
                _ = Repair(RepairDuplicates);
            });
            return (true, "");
        }
        Notes.PublicDTOs.DuplicateRepairs repaired = Notes.NotesApi.RepairDuplicates(folders);
        if (folders) ItemsCache.Scanned(Root, WorkItems.WorkItemsApi.FolderStamp());   // after the renumbering, which moved numbers
        ItemsCache.NotesRepaired(Root, NotesDigest());   // after its own writes (their stamps are the walk's now)
        Told(repaired);
        return (true, "");
    }

    /// <summary>The repository's notes were never assembled and it has more change folders than <see cref="CacheState.RepairDeferAbove"/>: reading them all here would hold the writer.</summary>
    private bool NotesUnread() =>
        !NotesCache.Assembled(Root) && (ItemsCache.LastSeen() is { } board ? board.Items.Count + board.Archived.Count : 0) > caches.RepairDeferAbove;

    /// <summary>A digest of every note file's path (inside the repository) and stamp under the change folders, from the walk's stamps (no listing while they are current).</summary>
    private string NotesDigest()
    {
        string notes = Path.DirectorySeparatorChar + "notes" + Path.DirectorySeparatorChar;
        System.Text.StringBuilder text = new();
        foreach ((string path, (long length, long ticks)) in OpenSpecStoreApi.Stamps(Path.Combine(Root, "openspec", "changes")).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            if (length >= 0 && path.Contains(notes, StringComparison.OrdinalIgnoreCase) && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                text.Append(path).Append('|').Append(length).Append('|').Append(ticks).Append('\n');
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    private (bool Success, string Message) RunSettleNotes()
    {
        Told(new Notes.PublicDTOs.DuplicateRepairs([], [.. Notes.NotesApi.RepairDuplicateIds().Select(r => new Notes.PublicDTOs.RenumberedNote(r.OldId, r.NewId, r.Path))]));
        return (true, "");
    }

    private void Told(Notes.PublicDTOs.DuplicateRepairs repaired)
    {
        if (repaired.Items.Count + repaired.Notes.Count == 0) return;
        try { caches.Repaired?.Invoke(Root, repaired); }
        catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(BoardWriter)), e, "Telling about the repairs in {Root} failed", Path.GetFileName(Root)); }
    }

    private async Task Drain()
    {
        await foreach (Queued q in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Interlocked.Decrement(ref waiting);
            CommandResult result;
            try
            {
                if (q.Context is null) result = Run(q.Command);
                else
                {
                    CommandResult? r = null;
                    ExecutionContext.Run(q.Context, _ => r = Run(q.Command), null);
                    result = r!;
                }
            }
            catch (Exception e)   // nothing may end the loop
            {
                Warn(e, q.Command);
                result = new CommandResult(false, $"{q.Command.Name} failed: {e.Message}", Seq, null);
            }
            q.Done.TrySetResult(result);
        }
    }

    /// <summary>One command, in this repository: run, take its writes into the index, move the sequence, tell.</summary>
    private CommandResult Run(BoardCommand command)
    {
        using System.Diagnostics.Activity? write = AppLog.Start("write", command.Name);   // a child of the caller's trace (its context came with the command)
        using IDisposable store = OpenSpecStoreApi.InRepo(Root), git = GitHistoryApi.InRepo(Root), mark = ItemsCache.InWriterScope();
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        running = command.Name;
        try { return RunInScope(command, started, write); }
        finally { running = null; }
    }

    private CommandResult RunInScope(BoardCommand command, long started, System.Diagnostics.Activity? write)
    {
        if (!WriterLock.MayRunReadOnly(command.Name) && WriterLock.Refusal(Root) is string refused)   // decision 3: another app instance owns this board; nothing is written
        {
            write?.SetTag("result", "refused: read-only");
            return new CommandResult(false, refused, Seq, ItemsCache.LastSeen());
        }
        if (!command.Quiet) TakeInOutsideEdits(command);   // before the version is taken: an outside edit taken in is not this command's write
        long before = OpenSpecStoreApi.Version;
        ran.AddOrUpdate(command.Name, 1, (_, n) => n + 1);
        (bool Success, string Message) done;
        try { done = command.Run(); }
        catch (Exception e)
        {
            Warn(e, command);
            write?.SetTag("result", "threw");
            done = (false, $"{command.Name} failed: {e.Message}");
        }
        write?.SetTag("result", done.Success ? "ok" : "refused: " + done.Message);
        bool wrote = OpenSpecStoreApi.Version != before;
        if (!done.Success && !wrote) return new CommandResult(false, done.Message, Seq, ItemsCache.LastSeen());
        if (done.Success)
            try { command.Written?.Invoke(); }
            catch (Exception e) { Warn(e, command); }
        BoardRead? board = null;
        try { board = ItemsCache.Current(); }   // the folders the command wrote are read from what it wrote: published before anyone is told
        catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(BoardWriter)), e, "Bringing the board index of {Root} up to date after {Command} failed; its next read does", Path.GetFileName(Root), command.Name); }
        // #wi254 2.16: a first read of a large board is a batch per command (ItemsCache's budget): the next batch is a command of its own, behind what is queued, so an agent's call waits for one batch
        if (ItemsCache.Partial(Root))
        {
            _ = Once(IndexBuild, () => (true, ""));
            try { caches.IndexBatched?.Invoke(); }
            catch (Exception e) { Warn(e, command); }
        }
        else if (Interlocked.Exchange(ref repairAfterRead, 0) == 1)
        {
            Interlocked.Exchange(ref notesAfterRead, 1);
            _ = Repair(RepairDuplicates);
        }
        long now = wrote ? Interlocked.Increment(ref seq) : Seq;
        Persist(command, now, own: wrote && !command.Quiet);
        history.Enqueue((command.Name, now, wrote));
        while (history.Count > 256) history.TryDequeue(out _);
        timings.Enqueue((command.Name, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        while (timings.Count > 256) timings.TryDequeue(out _);
        if (wrote || (done.Success && !command.Quiet))
            try { caches.Written?.Invoke(Root); }   // the workspace's quiet time: one Changed per burst, then the sync
            catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(BoardWriter)), e, "Telling the pages of {Root} about {Command} failed", Path.GetFileName(Root), command.Name); }
        return new CommandResult(done.Success, done.Message, now, board ?? ItemsCache.LastSeen());
    }

    /// <summary>The idle maintenance of the persisted index (WAL checkpoint, FTS optimize), queued once after <see cref="CacheState.IndexIdleAfter"/> with no commit.</summary>
    public const string IndexIdle = "IndexIdle";

    /// <summary>
    /// The next batch of an index commit that left folders to write (#wi254 C8b: a first build of a large board): a quiet command that writes nothing itself; its commit is the batch. Queued once,
    /// behind what is waiting, so an agent's call during a first build waits for one batch, not for the build.
    /// </summary>
    public const string IndexBuild = "IndexBuild";

    /// <summary>The command that brings the persisted index up to date and checkpoints it (<see cref="ItemsCache.SaveIndex"/>): the load's end, the app's exit.</summary>
    public const string SaveIndexCommand = "SaveIndex";

    private ITimer? idleTimer;

    /// <summary>
    /// #wi254 C8: after the command, one transaction of the persisted index with what it changed (rows and meta, the <see cref="Seq"/> it moved to): the writer is the database's only writer, and
    /// no debounced save is left. A commit that wrote arms the idle maintenance. A failure is logged; the files win and the next command saves again.
    /// </summary>
    private void Persist(BoardCommand command, long now, bool own)
    {
        if (IndexDb.Of(Root) is not IndexDb db) return;
        try
        {
            bool wrote = db.Commit(now, own);
            if (db.Pending)
            {
                _ = Once(IndexBuild, () => (true, ""));   // the next batch, after what is queued now
                caches.IndexBatched?.Invoke();
            }
            if (!wrote || command.Name == IndexIdle) return;
            TimeSpan after = caches.IndexIdleAfter;
            if (idleTimer is null) idleTimer = caches.Time.CreateTimer(_ => Once(IndexIdle, () =>
            {
                IndexDb.Of(Root)?.Maintain(optimizeFts: false);
                _ = Task.Run(() => Caches.TrimMemory("a burst of commands"));   // off the writer (#wi254 2.18)
                return (true, "");
            }), null, after, Timeout.InfiniteTimeSpan);   // made in a command's context: the timer's work carries it
            else idleTimer.Change(after, Timeout.InfiniteTimeSpan);
        }
        catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.Logger(nameof(BoardWriter)), e, "Saving the index of {Root} after {Command} failed; the next command saves it", Path.GetFileName(Root), command.Name); }
    }

    private void Warn(Exception e, BoardCommand command)
    {
        Microsoft.Extensions.Logging.LoggerExtensions.LogError(AppLog.Logger(nameof(BoardWriter)), e, "{Command} in {Root} threw; the writer goes on", command.Name, Path.GetFileName(Root));
        try { OpenSpecStoreApi.Warning?.Invoke($"{command.Name} in {Path.GetFileName(Root)} threw: {e.Message}"); }
        catch (Exception) { }   // the host's log must not end the loop
    }

    /// <summary>No more commands are taken; the ones queued still run.</summary>
    public void Dispose()
    {
        queue.Writer.TryComplete();
        idleTimer?.Dispose();
    }

    /// <summary>Waits for the queued commands to run, at most <paramref name="limit"/> (a test, the app's exit).</summary>
    internal bool WaitClosed(TimeSpan limit) => loop.Wait(limit);
}
