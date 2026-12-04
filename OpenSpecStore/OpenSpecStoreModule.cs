using System.Collections.Concurrent;

namespace OpenSpecStore;

/// <summary>One open repository: its content version (readers cache against it) and the watcher on its openspec/ folder.</summary>
internal sealed class Repo(string root, StoreState owner)
{
    public string Root { get; } = root;
    public string OpenSpec => Path.Combine(Root, "openspec");
    /// <summary>The set of open repositories this one belongs to: its watcher reports there.</summary>
    public StoreState Owner { get; } = owner;
    /// <summary>Goes up whenever the repo's content may have changed (own write, outside edit).</summary>
    public long Version;
    /// <summary>Goes up when something outside the app's own writes may have changed the content (the watcher noticed an edit, or the host said so with Refresh): what the app wrote itself is in the record of touched paths instead.</summary>
    public long Outside;
    /// <summary>Goes up when a verification found the shape of the board changed from outside: a file added or removed, an item's .openspec.yaml or a note changed (what can bring a number used twice, #wi254 C4).</summary>
    public long Shape;
    public FileSystemWatcher? Watcher;
    /// <summary>Goes up with every path the watcher reported that was not the app's own write, and with every error it raised (#wi254 2.16): a reconcile that saw it unmoved needs no walk.</summary>
    public long Reports;
    public ITimer? Debounce;
    /// <summary>What the watcher reported since its quiet time began, and whether it lost track (an error, a buffer overflow: the whole walk). Guarded by itself.</summary>
    public readonly HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);
    public bool PendingAll;
    public long Opened;   // order of opening (a dictionary reuses freed slots, so its order is not that)
    /// <summary>What was read and parsed of this repository's config.yaml, kept while its content version and the file look the same (see <see cref="Queries.ReadConfigSection{T}"/>).</summary>
    public readonly ConfigCache Config = new();
    /// <summary>The stamps of the files as the last verification saw them (see <see cref="Verification"/>); also the lock of that look.</summary>
    public readonly VerifiedState Verified = new();
}

/// <summary>config.yaml as last read: its text, the sections cut out of it, and what the store knew of outside changes and of the app's own writes when it was.</summary>
internal sealed class ConfigCache
{
    public long Outside = -1, Cursor;
    public bool Read;
    public string? Text;   // null = the file is not there
    public string? Unavailable;   // why the file could not be opened at the last look (never kept: the next call looks again)
    public long Changes;   // how many times the text turned out different from before
    public readonly Dictionary<string, string?> Sections = [];   // x-rtm.<key> as YAML text (null = none); callers get a fresh object parsed from it, as they change what they are given
}

/// <summary>
/// What a file held when the app last read or wrote it (#wi254 2.16): a 128-bit hash of its text (null: the file was not there) and the order it was seen in (the bound drops the oldest). The
/// stale-write check compares the hash with the file's text as it is now; the text itself is not kept (at 50 times the owner's board the texts of every file read were hundreds of MB).
/// </summary>
internal readonly record struct Seen(UInt128? Hash, long Order)
{
    internal static UInt128? HashOf(string? text)
    {
        if (text is null) return null;
        Span<byte> sha = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()), sha);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(sha);
    }

    /// <summary>Whether <paramref name="text"/> (null: no file) is what was seen.</summary>
    internal bool Holds(string? text) => Hash == HashOf(text);
}

/// <summary>A file the app wrote: its text and the size and modified time (ticks, UTC) it had right after the write.</summary>
internal sealed record WrittenFile(string Text, long Length, long Ticks, long Seq);

/// <summary>Which repositories are open, which one is current, what the app last read of their files, and who listens for outside edits.</summary>
internal sealed class StoreState
{
    public readonly Dictionary<string, Repo> Repos = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Repositories a call works in without them being open (an agent's tool call on a repository that is no tab): read and written like an open one, but no watcher, and never listed as open. Guarded by <see cref="Repos"/>.</summary>
    public readonly Dictionary<string, Repo> Guests = new(StringComparer.OrdinalIgnoreCase);
    public Repo? Current;
    public Action? Changed;
    /// <summary>Where an exception goes that the watcher's timer callback catches (it runs on a pool thread, where a throw ends the process): the app sets it to its log, see <see cref="OpenSpecStoreApi.BackgroundFault"/>.</summary>
    public Action<Exception>? Fault;
    /// <summary>Where a refused write goes that its caller could not report otherwise (a step of a merge or a scan): the app sets it to its log, see <see cref="OpenSpecStoreApi.Warning"/>.</summary>
    public Action<string>? Warning;
    /// <summary>A test seam: false = <see cref="OpenSpecStoreModule.StartWatching"/> starts no file system watcher, so a late event from the disk cannot reload a page in the middle of a test. The app always has it on.</summary>
    public bool RealWatcher = true;
    /// <summary>How many times a config.yaml was read from disk (a test counts them).</summary>
    public int ConfigReads;
    /// <summary>A test seam: called with config.yaml's path before it is read from disk (a test makes the read slow by blocking here). Null in the app.</summary>
    public Action<string>? ConfigReading;
    /// <summary>How many times a verification listed the tree (a test counts them).</summary>
    public int Listings;
    /// <summary>How many times a part of the tree was listed: some change folders a command is about to write, the paths the watcher reported (a test counts them).</summary>
    public int FolderListings;
    /// <summary>
    /// The host's reconcile (#wi254 C5): what the watcher's quiet time hands the repository root and the paths it saw (null: it lost track, every file is looked at), instead of looking itself. The app
    /// queues a Reconcile command in the repository's board writer; without a host the watcher looks itself.
    /// </summary>
    public Action<string, IReadOnlyCollection<string>?>? Reconcile;
    /// <summary>A test seam: when set, the full path of every file the store opens to read is added to it (a test counts opens, not time). Null in the app.</summary>
    public List<string>? ReadLog;
    /// <summary>The clock of the watcher's debounce, of the own-write window and of verification (how old the last look is); a test sets a FakeTimeProvider and moves it by hand.</summary>
    public TimeProvider Time = TimeProvider.System;
    /// <summary>What the app wrote, by full path: the text and the stamp (size and modified time) the file had right after, so a reader gets the text without opening the file while the stamp still holds, and the watcher's echo of that write is recognised whenever it arrives.</summary>
    public readonly ConcurrentDictionary<string, WrittenFile> Written = new(StringComparer.OrdinalIgnoreCase);
    public long WrittenSeq;
    /// <summary>What each file held when the app last read or wrote it, for the stale-write check: a hash of its text, never the text (#wi254 2.16).</summary>
    public readonly ConcurrentDictionary<string, Seen> LastSeen = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>How many files <see cref="LastSeen"/> (and each tool call's record) keeps at most: the ones seen longest ago go first. A test makes it small.</summary>
    public int SeenBound = 4096;
    public long SeenSeq;
    /// <summary>
    /// Every path whose folder the readers read again, in order, from two records kept apart (#wi254 2.12): <c>Own</c> true, the app wrote, deleted or moved it itself (see <see cref="OpenSpecStoreModule.Touch"/>);
    /// false, a walk found it changed from outside (git, an editor: see <see cref="OpenSpecStoreModule.Touched"/>). The readers take both; the sync's unsent edits take the app's own only.
    /// </summary>
    public readonly List<(string Path, bool Own)> Touches = [];
    /// <summary>Held by an operation that changes several files that only make sense together, and by readers that repair what they find; see <see cref="OpenSpecStoreApi.StepsGate"/>.</summary>
    public readonly object StepsGate = new();
}

/// <summary>
/// Process-wide state: the open repositories (several at once, each with its own version and watcher), which of them the
/// module Apis read and write right now (<see cref="Current"/>), what the app last read, and its own recent writes.
/// The app has one such state. A test runs against its own (<see cref="Isolated"/>), so tests that run at the same time never see each other's repositories.
/// </summary>
internal static class OpenSpecStoreModule
{
    private static readonly StoreState Shared = new();

    /// <summary>A test seam: the state of the code running from where it was set (one per test); null = the process-wide one, which is all the app ever uses.</summary>
    internal static readonly AsyncLocal<StoreState?> Isolated = new();

    internal static StoreState State => Isolated.Value ?? Shared;

    internal static Dictionary<string, Repo> Repos => State.Repos;

    /// <summary>The host's index: the highest number of a counter it holds for a repository root, null when it holds no board of that root (see OpenSpecStoreApi.UseIndexMax). Not per test: it finds the test's own index.</summary>
    internal static Func<string, string, int?>? IndexMax;
    /// <summary>A call's own repository, set for the code running from where <see cref="InRepo"/> was called (a tool call, a read of another tab); null = the process-wide current.</summary>
    private static readonly AsyncLocal<Repo?> Scoped = new();

    /// <summary>The repository the module Apis read and write for this call: the one the call was scoped to, else the process-wide current one.</summary>
    internal static Repo? Current { get => Scoped.Value ?? State.Current; set => State.Current = value; }

    /// <summary>Makes <paramref name="root"/> the current repository for the code running from here until the scope is disposed, and for that code only: other threads and calls keep theirs.
    /// An open repository is used as it is (one version, one watcher); any other becomes a guest.</summary>
    internal static IDisposable InRepo(string root)
    {
        string full = Path.GetFullPath(root);
        StoreState state = State;
        Repo repo;
        lock (state.Repos)
        {
            if (!state.Repos.TryGetValue(full, out Repo? found) && !state.Guests.TryGetValue(full, out found))
                state.Guests[full] = found = new Repo(full, state) { Opened = Commands.NextOpened() };
            repo = found;
        }
        Repo? before = Scoped.Value;
        Scoped.Value = repo;
        return new Undo(() => Scoped.Value = before);
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        private Action? undo = undo;
        public void Dispose() => Interlocked.Exchange(ref undo, null)?.Invoke();
    }
    internal static event Action? Changed
    {
        add { StoreState s = State; lock (s.Repos) s.Changed += value; }
        remove { StoreState s = State; lock (s.Repos) s.Changed -= value; }
    }

    internal static string? RepoRoot => Current?.Root;
    internal static int ConfigReads => State.ConfigReads;
    internal static long Version => Current is { } c ? Interlocked.Read(ref c.Version) : 0;
    internal static void Bump() { if (Current is { } c) Interlocked.Increment(ref c.Version); }
    /// <summary>The host says files may have changed behind the app's back (a sync pull, a tool call starting): a version bump, and what is kept apart from the app's own writes is read again.</summary>
    internal static void BumpOutside() { if (Current is { } c) { DropWritten(c.Root); Interlocked.Increment(ref c.Outside); Interlocked.Increment(ref c.Version); } }
    internal static long Outside => Current is { } c ? Interlocked.Read(ref c.Outside) : 0;

    /// <summary>What an agent's tool call has read of the files, for that call alone; null = the process-wide record, the window's.</summary>
    private static readonly AsyncLocal<ConcurrentDictionary<string, Seen>?> CallSeen = new();

    /// <summary>
    /// What each file held as the caller last read or wrote it (a hash, see <see cref="Seen"/>). The window has one record; each tool call in the same process has its own
    /// (<see cref="AsCaller"/>), so a call's write never makes the window's older read look current: the window's later write on that read is refused as stale.
    /// </summary>
    internal static ConcurrentDictionary<string, Seen> LastSeen => CallSeen.Value ?? State.LastSeen;

    /// <summary>Records what the caller saw of a file (null: it was not there), within the bound: past it, the eighth seen longest ago is dropped (their writes are no longer checked as stale).</summary>
    internal static void See(string full, string? text)
    {
        StoreState state = State;
        ConcurrentDictionary<string, Seen> seen = LastSeen;
        seen[full] = new Seen(Seen.HashOf(text), Interlocked.Increment(ref state.SeenSeq));
        if (seen.Count > state.SeenBound)
            foreach (string old in seen.OrderBy(s => s.Value.Order).Take(Math.Max(1, state.SeenBound / 8)).Select(s => s.Key).ToList()) seen.TryRemove(old, out _);
    }

    /// <summary>From here until disposed, what this code reads and writes is recorded apart from the window's.</summary>
    internal static IDisposable AsCaller()
    {
        ConcurrentDictionary<string, Seen>? before = CallSeen.Value;
        CallSeen.Value = new(StringComparer.OrdinalIgnoreCase);
        return new Undo(() => CallSeen.Value = before);
    }

    /// <summary>How many written files the store keeps the text of at most, and the largest text kept: what an item's header, tasks and worklog are, not a proposal of pages.</summary>
    private const int WrittenBound = 512, WrittenLargest = 256 * 1024;

    /// <summary>Remembers the text of a file just written and the stamp it has now (one stat, no open): the next read of it needs no open while the stamp holds. Call it after the file is in place.</summary>
    internal static void Remember(string full, string text)
    {
        StoreState state = State;
        try
        {
            FileInfo info = new(full);
            if (!info.Exists || text.Length > WrittenLargest) { state.Written.TryRemove(full, out _); return; }
            state.Written[full] = new WrittenFile(text, info.Length, info.LastWriteTimeUtc.Ticks, Interlocked.Increment(ref state.WrittenSeq));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { state.Written.TryRemove(full, out _); return; }
        if (state.Written.Count > WrittenBound)
            foreach (string old in state.Written.OrderBy(w => w.Value.Seq).Take(WrittenBound / 8).Select(w => w.Key).ToList()) state.Written.TryRemove(old, out _);
    }

    /// <summary>The text the app wrote to the file when the file still has the stamp that write left; null when it was not written by the app, or has changed since (its entry goes).</summary>
    internal static string? WrittenText(string full)
    {
        StoreState state = State;
        if (!state.Written.TryGetValue(full, out WrittenFile? w)) return null;
        if (Holds(full, w)) return w.Text;
        state.Written.TryRemove(full, out _);
        return null;
    }

    private static bool Holds(string full, WrittenFile w)
    {
        try { FileInfo info = new(full); return info.Exists && info.Length == w.Length && info.LastWriteTimeUtc.Ticks == w.Ticks; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Forgets what was written under a path (a folder or a file): it was deleted, moved, or something outside may have changed it.</summary>
    internal static void DropWritten(string path, StoreState? state = null)
    {
        state ??= State;
        string full = Path.GetFullPath(path);
        foreach (string key in state.Written.Keys.Where(k => k.Equals(full, StringComparison.OrdinalIgnoreCase) || k.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToList())
            state.Written.TryRemove(key, out _);
    }

    /// <summary>A change the app causes outside its own file writes (a CLI run): <see cref="Touch"/>, so the readers read the path again and its stamps are taken as the app's own.</summary>
    internal static void MarkOwn(string path) => Touch(path);

    /// <summary>
    /// Records that these paths changed by the app's own hand, then bumps the version once. Readers that cache per folder ask
    /// <see cref="TouchesSince"/> which folders to read again, because a timestamp and a size can miss two quick edits.
    /// Call it after the change is on disk.
    /// </summary>
    internal static void Touch(params string[] paths)
    {
        List<(string Path, bool Own)> touches = State.Touches;
        lock (touches) touches.AddRange(paths.Select(p => (Path.GetFullPath(p), true)));
        if (Current is { } repo) Verification.Adopted(repo, paths.Select(Path.GetFullPath));   // the app's own write is not an outside edit for the next verification, and the stamps stay the files as they are
        else Bump();
    }

    /// <summary>
    /// The verification found these files different from the stamps held: the readers read them again, as after an own write, but in the record of outside changes, never the app's own
    /// (#wi254 2.12: a file a checkout put back is not an edit of the app's to send; the stamps are not taken as the app's own either).
    /// </summary>
    internal static void Touched(Repo repo, IReadOnlyList<string> paths)
    {
        List<(string Path, bool Own)> touches = repo.Owner.Touches;
        lock (touches) touches.AddRange(paths.Select(p => (p, false)));
    }

    /// <summary>
    /// What the watcher's debounce runs once the files stopped moving: the paths it saw that are still not as the last look or the app's own write left them (the echo of the app's write has settled
    /// into the stamps by now) go to the host's reconcile (<see cref="StoreState.Reconcile"/>: a command of the repository's board writer, #wi254 C5), all of them after an error; with no host, a
    /// verification of those paths (not a blanket re-read), which raises <see cref="StoreState.Changed"/> when a file differs.
    /// </summary>
    internal static void OnSettled(Repo repo)
    {
        StoreState? before = Isolated.Value;
        Isolated.Value = ReferenceEquals(repo.Owner, Shared) ? null : repo.Owner;   // the listeners run against the state the repository is open in
        try
        {
            bool all;
            List<string> paths;
            lock (repo.Pending) { (all, paths) = (repo.PendingAll, [.. repo.Pending]); repo.Pending.Clear(); repo.PendingAll = false; }
            if (!all) paths.RemoveAll(p => Verification.Known(repo, p));   // the app's own writes: no news
            if (!all && paths.Count == 0) return;
            if (repo.Owner.Reconcile is { } reconcile) reconcile(repo.Root, all ? null : paths);
            else Verification.Verify(repo, TimeSpan.Zero, all ? null : paths);
        }
        finally { Isolated.Value = before; }
    }

    /// <summary>The paths touched after position <paramref name="cursor"/>, the app's own and the ones a walk found changed, and the position to ask from next time.</summary>
    internal static (IReadOnlyList<string> Paths, long Cursor) TouchesSince(long cursor)
    {
        List<(string Path, bool Own)> touches = State.Touches;
        lock (touches) return ([.. touches.Skip((int)Math.Min(cursor, touches.Count)).Select(t => t.Path)], touches.Count);
    }

    /// <summary>The paths the app's own writes touched after position <paramref name="cursor"/> (never what a walk found changed from outside), and the position to ask from next time (the same positions as <see cref="TouchesSince"/>).</summary>
    internal static (IReadOnlyList<string> Paths, long Cursor) OwnTouchesSince(long cursor)
    {
        List<(string Path, bool Own)> touches = State.Touches;
        lock (touches) return ([.. touches.Skip((int)Math.Min(cursor, touches.Count)).Where(t => t.Own).Select(t => t.Path)], touches.Count);
    }

    internal static void StartWatching(Repo repo)
    {
        if (!repo.Owner.RealWatcher) return;
        FileSystemWatcher watcher = new(repo.OpenSpec)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,   // the default 8 KB overflows on a pull or a checkout of a few hundred files
        };
        void OnEvent(object _, FileSystemEventArgs e) => OnFileSystemEvent(repo, watcher, e);
        watcher.Changed += OnEvent;
        watcher.Created += OnEvent;
        watcher.Deleted += OnEvent;
        watcher.Renamed += (_, e) => { OnFileSystemEvent(repo, watcher, e); ObserveChange(repo, e.OldFullPath); };   // the old name went
        watcher.Error += (_, e) => { lock (repo.Owner.Repos) if (!ReferenceEquals(repo.Watcher, watcher)) return; WatcherLost(repo, e.GetException()); };
        repo.Watcher = watcher;
        watcher.EnableRaisingEvents = true;
    }

    /// <summary>
    /// How many reports the watcher of the open repository <paramref name="root"/> made (paths that were not the app's own writes, errors); null when no watcher runs for it (a guest, a test without
    /// one): then nothing may be skipped on its word.
    /// </summary>
    internal static long? WatcherReports(string root)
    {
        Repo? repo;
        lock (State.Repos) repo = State.Repos.GetValueOrDefault(Path.GetFullPath(root));
        return repo?.Watcher is { EnableRaisingEvents: true } ? Interlocked.Read(ref repo.Reports) : null;
    }

    internal static void StopWatching(Repo repo)
    {
        repo.Watcher?.Dispose();
        repo.Watcher = null;
        repo.Debounce?.Dispose();
        repo.Debounce = null;
    }

    private static void OnFileSystemEvent(Repo repo, FileSystemWatcher sender, FileSystemEventArgs e)
    {
        lock (repo.Owner.Repos) if (!ReferenceEquals(repo.Watcher, sender)) return;   // late event from a watcher that was already stopped (repo closed)
        // A folder's "Changed" only echoes a change to a file inside it (even a read can trigger it); the file event covers it.
        if (e.ChangeType == WatcherChangeTypes.Changed && Directory.Exists(e.FullPath)) return;
        ObserveChange(repo, e.FullPath);
    }

    /// <summary>
    /// What the file system reported for a path. The app's own writes are no news: inside the own-write window, or, whenever the report arrives, when the file still has the size and time the
    /// app's write left (an echo that came late, from a slow disk, a virus scan or a sync client, must not undo what the write put in the caches). Anything else is an outside change: one
    /// <see cref="StoreState.Changed"/> after the quiet time of <c>300</c> ms on the state's clock.
    /// </summary>
    internal static void ObserveChange(Repo repo, string fullPath)
    {
        string full = Path.GetFullPath(fullPath);
        if (Verification.Known(repo, full)) return;   // the stamp the last look or the app's own write left: no news (#wi254 C5: the one record of the app's writes)
        Interlocked.Increment(ref repo.Reports);
        lock (repo.Pending) repo.Pending.Add(full);
        Settle(repo);
    }

    /// <summary>
    /// The watcher lost track (its buffer overflowed, or it failed): every file is looked at, once the quiet time has passed (#wi254 C5). The timer of the app's reconcile catches what it missed meanwhile.
    /// </summary>
    internal static void WatcherLost(Repo repo, Exception? error)
    {
        Interlocked.Increment(ref repo.Reports);
        lock (repo.Pending) repo.PendingAll = true;
        try { repo.Owner.Warning?.Invoke($"The file watcher of {Path.GetFileName(repo.Root)} lost track ({error?.Message ?? "no reason given"}): every board file is looked at again"); }
        catch (Exception) { }   // the host's log must not stop the look
        Settle(repo);
    }

    /// <summary><see cref="WatcherLost"/> for an open repository by its root (a test stands in for the watcher's error event); false when it is not open.</summary>
    internal static bool WatcherLost(string root, Exception? error = null)
    {
        Repo? repo;
        lock (State.Repos) repo = State.Repos.GetValueOrDefault(Path.GetFullPath(root));
        if (repo is null) return false;
        WatcherLost(repo, error);
        return true;
    }

    private static void Settle(Repo repo)
    {
        StoreState owner = repo.Owner;
        repo.Debounce?.Dispose();
        // What the files stopped moving: a verification (one listing against the held stamps, see OnSettled), not a blanket re-read; the timer runs on the state's clock, so a test moves it by hand.
        // a timer callback that throws ends the process; files still moving are the usual cause (IO errors are expected: the next event fires again), anything else (a listener's bug) is handed to the app's log
        repo.Debounce = owner.Time.CreateTimer(_ =>
        {
            try { OnSettled(repo); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            catch (Exception ex) { try { owner.Fault?.Invoke(ex); } catch (Exception) { } }
        }, null, TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
    }
}
