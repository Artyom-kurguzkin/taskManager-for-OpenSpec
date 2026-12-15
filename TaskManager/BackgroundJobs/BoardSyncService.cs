using System.Collections.Concurrent;
using System.Text.Json;
using BoardSync;
using BoardSync.PublicDTOs;
using GitHistory;
using GitHistory.PublicDTOs;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;
using TaskManager.AppState;
using TaskManager.Helpers;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TaskManager.Tests")]

namespace TaskManager.BackgroundJobs;

/// <summary>
/// How the service is timed. <paramref name="Quiet"/>: how long the board must stay unchanged before a sync starts (every change restarts the wait);
/// <paramref name="Run"/> replaces the engine call (tests watch or fake it); <paramref name="UtcNow"/> is the clock, for the engine and for the state line.
/// </summary>
public sealed record SyncSetup(TimeSpan Quiet, Func<SyncOptions, Task<SyncReport>>? Run = null, Func<DateTime>? UtcNow = null)
{
    public static SyncSetup Default => new(TimeSpan.FromMinutes(2));

    /// <summary>Test seam (the test assembly sets it once at load): no timer of any kind is ever created, whatever a setup says; the waits only record when they are due.</summary>
    internal static bool NoRealTimers { get; set; }

    /// <summary>Test seam: what <see cref="SettleWindow"/> is unless a setup says otherwise (the test assembly writes its files and syncs at once, so it turns the window off).</summary>
    internal static TimeSpan DefaultSettleWindow { get; set; } = SyncOptions.DefaultSettleWindow;

    /// <summary>How recently a file must have been written for a pass to leave it alone (see <see cref="SyncOptions.SettleWindow"/>); a pass that left files settling is followed by another after this wait.</summary>
    public TimeSpan SettleWindow { get; init; } = DefaultSettleWindow;

    /// <summary>The wait may be restarted by every change, but never ends later than this after the first change that no sync has taken yet: an agent that writes every minute still syncs.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How often an idle computer asks the storage whether its manifest moved (one conditional request) while the window has focus; a full pass runs only when it did. Infinite or zero: no check.</summary>
    public TimeSpan Idle { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The same while the window does not have focus.</summary>
    public TimeSpan IdleUnfocused { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether the window has focus now (the host wires its window; a service without one counts as focused).</summary>
    public Func<bool> Focused { get; init; } = () => true;

    /// <summary>A number from -1 to 1 that moves each idle interval by up to a quarter either way, so computers that started together do not ask together.</summary>
    public Func<double> Jitter { get; init; } = () => Random.Shared.NextDouble() * 2 - 1;

    /// <summary>False: no timer runs (the quiet wait and the idle check only record when they are due; a test calls QuietElapsed and IdleElapsed itself).</summary>
    public bool RealTimers { get; init; } = true;

    /// <summary>How the app waits for files to settle when it is closing (a test moves its clock instead of sleeping).</summary>
    public Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = (span, stop) => Task.Delay(span, stop);
}

/// <summary>Files of one change folder (or the attachments folder) that were written too recently to be synced yet; <paramref name="Files"/> are paths relative to the board's folder.</summary>
public sealed record SettlingFolder(string Folder, IReadOnlyList<string> Files);

/// <summary>What the Settings page shows for a project: one plain line.</summary>
/// <param name="TrashFolder">The folder the sync keeps what it removed in (30 days), when it exists; null otherwise. The attachments' trash is beside the board's: when both exist this is the sync folder that holds both.</param>
/// <param name="TooLarge">The line about files over the size limit (either sync), while there are any.</param>
/// <param name="Proposal">What the repository's settings ask for when this computer has not allowed it: the project stays inert until it does.</param>
public sealed record SyncStatus(bool Connected, string Line, bool Running, int Unsent, string? TrashFolder = null, StorageProposal? Proposal = null, string? SkippedLinks = null, string? TooLarge = null);

/// <summary>
/// Syncs each connected project's board (openspec/changes) with its storage in the background, one sync at a time per project, never on the UI
/// thread: when the project opens, once the board has been quiet for two minutes after a change (never later than fifteen minutes after the first change), when the app closes and on request.
/// Nothing syncs on a timer by itself: an idle computer only asks the storage, with one conditional request a minute (five when the window has no focus), whether the manifest moved, and syncs when it did.
/// The sync's own writes are not changes: they do not start a wait. A project set to "this folder only" has nothing here: no timer, no task, no file. What a sync brings in is told in a toast; what it had to drop in a conflict is kept on the work item.
/// </summary>
public sealed class BoardSyncService : IDisposable
{
    private sealed class Link(string root)
    {
        public readonly string Root = root;
        public Timer? Quiet;                // the one wait: restarted by every change, a sync when it elapses
        public DateTime? QuietDue;          // when it ends, by the service's clock; null = no wait pending
        public DateTime? FirstChangeAt;     // the first change no pass has taken yet: the wait never ends later than MaxWait after it
        public Timer? Idle;                 // the idle check: a conditional request for the manifest, a pass only when it moved
        public DateTime? IdleDue;
        public bool AppWrote;             // the app wrote in the board since the settle wait last looked: set by whichever look (Absorb) saw it first, taken by Settled, cleared when a pass gathers its edits
        public long OwnVersion = -1;      // the store's version of the project right after the sync's own last command in the writer (#wi254 C6): a change report at that version is the sync's own echo
        public Task? AdoptWaiting;        // an AdoptEdits the reconcile asked for, queued and not started yet: asking again joins it
        public readonly HashSet<string> AdoptFolders = new(StringComparer.OrdinalIgnoreCase);   // the change folders it looks at (#wi254 2.12): what the reconciles found changed meanwhile
        public bool AdoptAll;               // an ask with no folders named: every item
        public bool Running, Dropped;
        public TaskCompletionSource<SyncReport?>? Again;   // a trigger arrived while a pass ran: the one more pass that follows, and who waits for it
        public Task Pass = Task.CompletedTask;             // the last pass started (it also covers the "again" pass that follows it)
        public readonly HashSet<string> Edited = new(StringComparer.Ordinal);   // board-relative paths the app wrote since the last sync that succeeded
        public long Cursor;
        public SyncReport? Last;
        public SyncReport? LastAtt;         // the last attachments sync (null: none yet, off, or no folder to sync)
        public readonly Dictionary<string, (long Length, long Ticks)> OwnWrites = new(StringComparer.Ordinal);   // files a pass wrote itself (downloads, merges): "b:" board-relative or "a:" attachments-relative path, as it left them; such a file is not "written inside the window" by anyone else
        public bool AttFailedInRow;
        public string? AttBlockedToasted;
        public string? TooLargeToasted;     // the set of too-large files a toast was shown for
        public DateTime LastAt;
        public string? Problem;             // the storage could not be opened (a bad address)
        public bool FailedInRow;
        public string? BlockedToasted;
        public string? SkippedToasted;          // the set of skipped links a toast was shown for: one toast per set, not one per sync
        public string EditedFile = "";          // where Edited is kept between runs of the app
        public string? SeenDir;                 // the attachments folder (repository-relative) this computer last had in effect for the project; kept in attachments-dir.txt
        public bool SeenLoaded;                 // SeenDir was read from its file (inside the first FollowAttachments command, #wi254 2.12) or set here
        public bool StatusSeeded, BoardSeeded;  // the seeds' memory said done: no command needed for them any more
        public readonly object SaveLock = new();
        public string? LastPause;               // what the status last showed as the git pause: shown again when the sync state cannot be read at that moment
    }

    private readonly BoardStorageSettings settings;
    private readonly UiService ui;
    private readonly SyncSetup setup;
    private readonly object gate = new();
    private readonly Dictionary<string, string> known = [];                  // key -> root, every open project
    private readonly Dictionary<string, Link> links = [];                    // key -> link, only the connected ones
    private readonly ConcurrentDictionary<string, int> runs = new();
    private readonly Dictionary<string, string> pendingToasted = [];          // key -> address hash a toast was shown for: one toast per proposal
    private readonly Dictionary<string, string> signInToasted = [];          // project key -> host a sign-in toast was shown for
    private long seenVersion;

    private readonly SettingsStore? app;   // where the project's attachments folder is read from; none: the Notes module's own value is used and nothing is followed

    public BoardSyncService(BoardStorageSettings settings, UiService ui, SyncSetup? setup = null, SettingsStore? app = null)
    {
        this.app = app;
        this.settings = settings;
        this.ui = ui;
        this.setup = setup ?? SyncSetup.Default;
        settings.Changed += ConfigureAll;
    }

    /// <summary>Runs work inside a project (the workspace switches the module state to it). The default runs it as it is.</summary>
    public Action<string, Action> InProject { get; set; } = (_, work) => work();

    /// <summary>
    /// #wi254 C6: runs a named command of the project in its board writer's queue (the workspace sets it): the sync's every write of the board (the apply of a pass, the replay, the adoption
    /// of hand edits, the marker repair, the seeds, the notes and conflicts it records) is strictly ordered with the pages', the agents' and the reconcile's, and the index takes it in as the
    /// app's own. The task ends when the command ran (or was dropped because the project closed). null: the work runs inside the project at once (<see cref="InProject"/>).
    /// </summary>
    public Func<string, string, Action, Task>? InWriter { get; set; }

    /// <summary>A test seam: called with the file's name before the sync reads one of its memory files in the project's data folder (status-events.json, board-events.json, attachments-dir.txt, ...). Null in the app.</summary>
    internal Action<string>? MemoryReading { get; set; }

    /// <summary>One board command of the sync, in the project's writer (or inside the project, with none); what the work throws is thrown here.</summary>
    private async Task Command(Link l, string name, Action work)
    {
        if (InWriter is not { } writer) { InProject(l.Root, () => { work(); NoteOwnVersion(l); }); return; }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        await writer(l.Root, name, () =>
        {
            try { work(); }
            catch (Exception e) { failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
            NoteOwnVersion(l);   // inside the command: nothing else of this project wrote between the work and this
        }).ConfigureAwait(false);
        failed?.Throw();
    }

    /// <summary><see cref="Command"/> waited for, for a step that is not async (what a report asks for after the pass: its conflicts and notes). Runs on the pass's thread, never the writer's.</summary>
    private void CommandNow(Link l, string name, Action work) => Command(l, name, work).GetAwaiter().GetResult();

    /// <summary>The project's store version as the sync's own command left it (read in the project; the writer's scope or <see cref="InProject"/>'s).</summary>
    private static void NoteOwnVersion(Link l)
    {
        long version = OpenSpecStoreApi.Version;
        lock (l) l.OwnVersion = version;
    }

    /// <summary>The project's store version now; -2 when it cannot be read (closed meanwhile).</summary>
    private long VersionOf(Link l)
    {
        long version = -2;
        try { InProject(l.Root, () => version = OpenSpecStoreApi.Version); }
        catch (InvalidOperationException) { }
        return version;
    }

    /// <summary>
    /// The app attached or removed a file: it counts as a change, the wait restarts. The attachments folder is not watched (there is no change feed
    /// for it); files put there from outside are picked up by the next sync.
    /// </summary>
    public void AttachmentsChanged()
    {
        List<Link> all;
        lock (gate) all = [.. links.Values];
        foreach (Link l in all) Schedule(l);
    }

    /// <summary>Raised when a project's state line may have changed.</summary>
    public event Action? Changed;

    /// <summary>Raised after the service wrote events or notes on work items (the pages read again).</summary>
    public event Action? Touched;

    // ── which projects ──

    /// <summary>A project is open: if it is connected (and complete) it syncs once now. Returns that pass (completed when the project is not connected).</summary>
    public Task Attach(string root)
    {
        lock (gate) known[SettingsStore.Key(root)] = root;
        Task pass = Configure(root);
        ToastProposal(root, "This project asks to keep its board in step through a storage. Review it in Settings, Board storage: nothing syncs until you allow it on this computer.");
        return pass;
    }

    /// <summary>One toast per proposed address: the repository names a storage this computer has not allowed.</summary>
    private void ToastProposal(string root, string text)
    {
        if (settings.Proposal(root) is null || settings.AddressHash(root) is not { } hash) return;
        lock (gate)
        {
            string key = SettingsStore.Key(root);
            if (pendingToasted.TryGetValue(key, out string? shown) && shown == hash) return;
            pendingToasted[key] = hash;
        }
        ui.Toast(text, ToastKind.Warning);
    }

    /// <summary>Opens the interactive SharePoint sign-in for a site address (the host wires it); the "Sign in" toast's button calls it.</summary>
    public Func<string, Task>? SignIn { get; set; }

    /// <summary>Drops the SharePoint session for a site address (the host wires it): called when SharePoint refused the session, so the next pass asks to sign in instead of retrying it.</summary>
    public Action<string>? SessionExpired { get; set; }

    /// <summary>
    /// True when a failed sync failed because SharePoint refused the session (#wi272): the session is dropped and the "Sign in" toast is shown in place of a "sync failed" one. The toast is for when
    /// the board cannot sync, never merely because the app restarted: a session kept from an earlier run is tried first.
    /// </summary>
    private bool SessionRefused(string root, SyncReport? report)
    {
        if (report is not { Outcome: SyncOutcome.Failed, SignInExpired: true } || settings.SharePointSite(root) is not { } site) return false;
        SessionExpired?.Invoke(site);
        ToastSignIn(root, site);
        return true;
    }

    /// <summary>One "sign in to SharePoint" toast per host while there is no session: its button opens the sign-in window and re-syncs.</summary>
    private void ToastSignIn(string root, string site)
    {
        string host = Uri.TryCreate(site, UriKind.Absolute, out Uri? u) ? u.Host : site;
        lock (gate)
        {
            string key = SettingsStore.Key(root);
            if (signInToasted.TryGetValue(key, out string? shown) && shown == host) return;
            signInToasted[key] = host;
        }
        ui.ToastSticky($"Sign in to SharePoint ({host}) to keep this board in sync.", ToastKind.Warning, "Sign in", () => _ = SignInThenSync(root, site));
    }

    private async Task SignInThenSync(string root, string site)
    {
        try { if (SignIn is { } f) await f(site); }
        catch { return; }   // the window was closed or sign-in failed; the status line still asks to sign in
        lock (gate) signInToasted.Remove(SettingsStore.Key(root));   // re-arm, so a later session expiry prompts again
        await SyncNow(root);
    }

    /// <summary>The projects that stay open are the ones listed; the others stop syncing.</summary>
    public void Prune(IEnumerable<string> open)
    {
        HashSet<string> keep = [.. open.Select(SettingsStore.Key)];
        List<Link> drop = [];
        lock (gate)
        {
            foreach (string key in known.Keys.Where(k => !keep.Contains(k)).ToList()) known.Remove(key);
            foreach (string key in links.Keys.Where(k => !known.ContainsKey(k)).ToList()) { drop.Add(links[key]); links.Remove(key); }
        }
        foreach (Link l in drop) Stop(l);
    }

    private void ConfigureAll()
    {
        string[] roots;
        lock (gate) roots = [.. known.Values];
        foreach (string root in roots) Configure(root);
    }

    private Task Configure(string root)
    {
        string key = SettingsStore.Key(root);
        bool connected = settings.Config(root) is not null && settings.Problem(root) is null;
        bool asked = !connected && settings.Proposal(root) is not null;   // waiting for this computer's approval: not a disconnect, nothing the app wrote is forgotten
        Link? link;
        bool created = false, disconnected = false;
        lock (gate)
        {
            links.TryGetValue(key, out link);
            if (!connected)
            {
                links.Remove(key);
                disconnected = true;
            }
            else if (link is null)
            {
                links[key] = link = new Link(root) { Cursor = OpenSpecStoreApi.OwnChangesSince(long.MaxValue).Cursor, EditedFile = Path.Combine(settings.ProjectFolder(root), EditedFileName) };
                LoadEdited(link);   // the attachments folder this computer last had is read by the first pass, in its FollowAttachments command (#wi254 2.12)
                created = true;
            }
        }
        if (!connected)
        {
            if (link is not null) { Stop(link); if (disconnected && !asked) ForgetEdited(link); }
            Changed?.Invoke();
            return Task.CompletedTask;
        }
        if (created)
        {
            try { if (GitAttributes.Ensure(root) is string notice) ui.Toast(notice, ToastKind.Info); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ui.Toast($"Could not write .gitattributes: {e.Message}", ToastKind.Warning); }
        }
        link!.Problem = null;
        Task pass = Request(link);   // a full pass: the storage may hold what this computer missed, and what changed here may not be there yet
        Changed?.Invoke();
        return pass;
    }

    private static void Stop(Link l)
    {
        lock (l)
        {
            l.Dropped = true;
            l.Quiet?.Dispose();
            l.Idle?.Dispose();
            l.QuietDue = null;
            l.FirstChangeAt = null;
            l.IdleDue = null;
            l.Again?.TrySetResult(null);
            l.Again = null;
        }
        SaveEdited(l);   // what the app wrote and no sync has taken yet is there when the project is opened again
    }

    public bool IsActive(string root) { lock (gate) return links.ContainsKey(SettingsStore.Key(root)); }

    /// <summary>How many times the engine ran for this project (also after it stopped syncing).</summary>
    public int Runs(string root) => runs.GetValueOrDefault(SettingsStore.Key(root));

    private Link? LinkOf(string root) { lock (gate) return links.GetValueOrDefault(SettingsStore.Key(root)); }

    // ── triggers: a project opens, the board has been quiet for two minutes after a change, the app closes, or the user asks ──

    /// <summary>The service's clock as the state line shows it (local time).</summary>
    private DateTime Now() => (setup.UtcNow?.Invoke() ?? DateTime.UtcNow).ToLocalTime();

    private DateTime UtcNow() => setup.UtcNow?.Invoke() ?? DateTime.UtcNow;

    private bool RealTimers => setup.RealTimers && !SyncSetup.NoRealTimers;

    /// <summary>How many timer objects exist now (the quiet wait's and the idle check's, over every project); none while <see cref="SyncSetup.RealTimers"/> is off or the test seam is on.</summary>
    internal int LiveTimers
    {
        get
        {
            List<Link> all;
            lock (gate) all = [.. links.Values];
            int n = 0;
            foreach (Link l in all) lock (l) n += (l.Quiet is null ? 0 : 1) + (l.Idle is null ? 0 : 1);
            return n;
        }
    }

    /// <summary>The board's content changed (the app's own save, the board server's write or an outside edit): the two-minute wait starts again.</summary>
    public void BoardChanged()
    {
        if (app is not null)   // config.yaml can change from outside (a pull): the folder is looked at on every change, and a different one gets a pass that follows it
        {
            List<Link> open;
            lock (gate) open = [.. links.Values];
            foreach (Link l in open) if (l.SeenDir is { } seen && seen != app.AttachmentsDir(l.Root)) Schedule(l);
        }
        long version = OpenSpecStoreApi.TotalVersion;
        if (Interlocked.Exchange(ref seenVersion, version) == version) return;   // only a page redrawing: no content moved
        List<Link> all;
        lock (gate) all = [.. links.Values];
        foreach (Link l in all)
        {
            bool wroteByApp = Absorb(l);
            long own;
            lock (l) own = l.OwnVersion;
            if (!wroteByApp && own >= 0 && VersionOf(l) == own) continue;   // #wi254 C6: the sync's own commands in the writer and nothing since (their stamps are the app's, so no watcher news either): no second pass
            Schedule(l);
        }
    }

    /// <summary>
    /// (Re)starts the quiet wait: one timer per project, one sync when it elapses. The wait restarts with every change but never ends later than
    /// <see cref="SyncSetup.MaxWait"/> after the first change that no pass has taken yet.
    /// </summary>
    private void Schedule(Link l, TimeSpan? wait = null)
    {
        lock (l)
        {
            if (l.Dropped) return;
            DateTime now = UtcNow();
            l.FirstChangeAt ??= now;
            DateTime due = now + (wait ?? setup.Quiet), cap = l.FirstChangeAt.Value + setup.MaxWait;
            if (wait is not null && l.QuietDue is { } pending && pending < due) due = pending;   // a shorter wait never pushes a pending one back
            if (due > cap) due = cap;
            l.QuietDue = due;
            if (!RealTimers) return;
            l.Quiet ??= new Timer(_ => QuietElapsed(l.Root));
            l.Quiet.Change(due > now ? due - now : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    // ── the sync's own writes are not changes to sync (#wi254 C6: they are commands of the board writer, which takes their stamps as the app's own; see BoardChanged) ──

    /// <summary>
    /// The pass's apply, as a command of the project's board writer (#wi254 C6): the engine scanned, planned and transferred off the writer; this queues the apply once the app's writes have
    /// been quiet for the settle window (<see cref="Settled"/>), and in the command the files are written (each hash checked again: one written meanwhile, by an agent's command queued ahead,
    /// is left and planned again next pass), taken into the store as the app's own (the index patches their folders, the walk and the watcher find no news, the writer's sequence moves) and
    /// kept out of the app's unsent edits.
    /// </summary>
    private async Task ApplyRemote(Link l, Func<IReadOnlyList<string>> apply)
    {
        await Settled(l).ConfigureAwait(false);
        await Command(l, "ApplyRemote", () =>
        {
            if (Absorb(l)) lock (l) { if (!l.Dropped) Schedule(l); }   // what the app wrote since the pass gathered its edits is the app's: it goes up with the next pass
            IReadOnlyList<string> written = apply();
            OpenSpecStoreApi.MarkOwnChanges(written);
            TakeSyncWrites(l);
            // a folder, an item file or a note from another computer may carry a number used here: the duplicate repair, queued after this command (the app's own writes never move the
            // store's shape, so the reconcile that used to find these files no longer asks for it)
            if (written.Any(p => !string.Equals(Path.GetFileName(p), "events.log", StringComparison.OrdinalIgnoreCase))) Caches.AskRepair(l.Root, BoardWriter.RepairDuplicates);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// #wi170's settle window and postponement cap as queue order (#wi254 C6; the store lock it had is the writer's queue now): while the app keeps writing (an agent's burst: what the store
    /// recorded since the last look grew), the apply is not queued yet; it waits one settle window at a time, on the service's clock, and is queued once a window passed with no write, or
    /// <see cref="SettleCap"/> after it first waited. The writes it waited for go up with another pass.
    /// </summary>
    private async Task Settled(Link l)
    {
        if (setup.SettleWindow <= TimeSpan.Zero) return;
        DateTime start = UtcNow();
        while (AppWroteSinceLastLook(l) && UtcNow() - start < SettleCap)
        {
            lock (l) { if (l.Dropped) return; Schedule(l); }
            await setup.Wait(setup.SettleWindow, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the app wrote in the board since the settle wait last asked. Any look at the store's record moves the cursor (the change report's timer, a pass gathering edits), so the news is kept
    /// on the link: a look that took it first would otherwise leave the wait seeing a quiet board and the apply landing in the middle of a burst.
    /// </summary>
    private static bool AppWroteSinceLastLook(Link l)
    {
        Absorb(l);
        lock (l) { bool wrote = l.AppWrote; l.AppWrote = false; return wrote; }
    }

    /// <summary>The paths the sync's own command just wrote are passed over in the store's record of the app's writes: they are not edits to send.</summary>
    private static void TakeSyncWrites(Link l)
    {
        lock (l) l.Cursor = OpenSpecStoreApi.OwnChangesSince(l.Cursor).Cursor;
    }

    // ── the idle check ──

    /// <summary>(Re)starts the idle wait: every minute while the window has focus, every five when not, moved by up to a quarter either way.</summary>
    private void ScheduleIdle(Link l)
    {
        lock (l)
        {
            if (l.Dropped) return;
            TimeSpan every = setup.Focused() ? setup.Idle : setup.IdleUnfocused;
            if (every <= TimeSpan.Zero || every == Timeout.InfiniteTimeSpan) { l.IdleDue = null; return; }
            TimeSpan wait = TimeSpan.FromTicks((long)(every.Ticks * (1 + 0.25 * Math.Clamp(setup.Jitter(), -1, 1))));
            l.IdleDue = UtcNow() + wait;
            if (!RealTimers) return;
            l.Idle ??= new Timer(_ => _ = IdleElapsed(l.Root));
            l.Idle.Change(wait, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>When the next idle check is due, by the service's clock; null when there is none.</summary>
    public DateTime? IdleDue(string root) => LinkOf(root) is { } l ? Locked(l, () => l.IdleDue) : null;

    /// <summary>
    /// The idle wait ended (the timer calls this): one conditional request for the manifest with the version saved by the last pass; a full pass only when the storage answers that it changed.
    /// Nothing is asked while a pass runs or a wait for one is pending (that pass looks anyway). Never throws and shows nothing: a storage that cannot be reached is tried again next time.
    /// </summary>
    public async Task IdleElapsed(string root)
    {
        if (LinkOf(root) is not { } l) return;
        try
        {
            bool busy;
            lock (l) busy = l.Dropped || l.Running || l.QuietDue is not null;
            if (!busy && await RemoteChanged(l)) await Request(l);
        }
        catch (Exception) { }
        finally { ScheduleIdle(l); }
    }

    private async Task<bool> RemoteChanged(Link l)
    {
        (IBoardStorage? storage, _) = settings.Open(l.Root);
        if (storage is null) return false;
        try
        {
            string? version = SavedVersion(Path.Combine(settings.StateFolder(l.Root), "state.json"));
            StoredFile? file = await storage.GetIfChanged("manifest.json", version);
            return file is null ? version is not null : !file.IsNotModified;   // no manifest and none known: nothing to fetch; one that went away is news
        }
        finally { (storage as IDisposable)?.Dispose(); }
    }

    /// <summary>The storage version the last pass saved in state.json (its first property, so only the start of the file is read); null when there is none.</summary>
    private static string? SavedVersion(string stateFile)
    {
        try
        {
            using FileStream stream = new(stateFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);   // a pass may be saving it
            byte[] head = new byte[8192];
            int n = stream.Read(head, 0, head.Length);
            Utf8JsonReader reader = new(head.AsSpan(0, n), isFinalBlock: false, default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                if (!reader.ValueTextEquals("storageVersion") && !reader.ValueTextEquals("StorageVersion")) return null;   // the version is written first: another property first means there is none
                return reader.Read() && reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>When the pending wait for this project ends, by the service's clock; null when nothing is pending.</summary>
    public DateTime? QuietDue(string root) => LinkOf(root) is { } l ? Locked(l, () => l.QuietDue) : null;

    private static T Locked<T>(Link l, Func<T> read) { lock (l) return read(); }

    /// <summary>The wait ended without another change (the timer calls this): one sync. Returns that pass; completed when the project is not connected.</summary>
    public Task QuietElapsed(string root) => LinkOf(root) is { } l ? Request(l) : Task.CompletedTask;

    /// <summary>The pass last started for this project (completed when none): what a test awaits after a page click.</summary>
    public Task LastPass(string root) => LinkOf(root) is { } l ? Locked(l, () => l.Pass) : Task.CompletedTask;

    /// <summary>
    /// One pass for the project, now, or one more right after the one running (a trigger that arrives while a pass runs makes exactly one more pass, however many arrive).
    /// The returned task completes with the report of the pass it caused or joined; null when the project is not connected.
    /// </summary>
    private Task<SyncReport?> Request(Link l)
    {
        Task<SyncReport?> result;
        lock (l)
        {
            if (l.Dropped) return Task.FromResult<SyncReport?>(null);
            if (l.Running) return (l.Again ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            l.Running = true;
            result = Task.Run(() => Pass(l));
            l.Pass = result;
        }
        Changed?.Invoke();
        return result;
    }

    private async Task<SyncReport?> Pass(Link l)
    {
        SyncReport? first = await Once(l);
        while (true)
        {
            TaskCompletionSource<SyncReport?>? again;
            lock (l)
            {
                again = l.Again;
                l.Again = null;
                if (again is null) { l.Running = false; break; }
            }
            again.TrySetResult(await Once(l));
        }
        ScheduleIdle(l);
        Changed?.Invoke();
        return first;
    }

    private async Task<SyncReport?> Once(Link l)
    {
        lock (l)
        {
            l.QuietDue = null;                                      // this pass takes what the wait was for; a change from here on starts it again
            l.FirstChangeAt = null;
            l.Quiet?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        try { return await RunOnce(l); }
        catch (Exception e) { SyncReport report = new(SyncOutcome.Failed, settings.Scrub(l.Root, e.Message), [], [], [], [], [], [], []) { SignInExpired = e is BoardStorageException { SignInExpired: true } }; Handle(l, report, []); return report; }   // a bug in here must never end the app: it shows as a failed sync
    }

    /// <summary>Syncs now (after the one running, if any) and returns what that sync did; null when the project is not connected.</summary>
    public Task<SyncReport?> SyncNow(string root) => LinkOf(root) is { } l ? Request(l) : Task.FromResult<SyncReport?>(null);

    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(15);

    /// <summary>A file written this recently is taken by the engine anyway (see <see cref="SyncOptions.SettleWindow"/>), so the app never waits longer for one.</summary>
    internal static readonly TimeSpan SettleCap = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The files that wait for the settle window now, by folder: what the state line counts and the close dialog names. Empty when nothing waits. It answers from the files as they are this moment
    /// (written less than the window ago by the service's clock) as well as from what the last pass reported: a merge in the app writes files and no pass has run yet, but closing then must still ask.
    /// </summary>
    public IReadOnlyList<SettlingFolder> Settling()
    {
        List<Link> all;
        lock (gate) all = [.. links.Values];
        Dictionary<string, SortedSet<string>> byFolder = new(StringComparer.Ordinal);
        foreach (Link l in all)
            foreach ((string folder, string file) in SettlingOf(l)) (byFolder.TryGetValue(folder, out SortedSet<string>? files) ? files : byFolder[folder] = new(StringComparer.Ordinal)).Add(file);
        return [.. byFolder.Select(f => new SettlingFolder(f.Key, [.. f.Value])).OrderBy(f => f.Folder, StringComparer.Ordinal)];
    }

    /// <summary>
    /// (folder, file) of what the project is leaving settling: what its last pass reported, and the files written inside the settle window right now (a stat walk of the board and the attachments folder:
    /// the board's files by change folder, the attachments by their own folder). Takes the link's lock itself for the report, never while it walks.
    /// </summary>
    private List<(string Folder, string File)> SettlingOf(Link l)
    {
        List<(string Folder, string File)> found = [];
        lock (l)
        {
            // what the last pass reported is only true for one window after it: files written before it have settled by then, and the next pass is minutes away
            if (l.Last is { Outcome: SyncOutcome.Synced or SyncOutcome.NothingToDo } board && (setup.SettleWindow <= TimeSpan.Zero || UtcNow() - l.LastAt.ToUniversalTime() < setup.SettleWindow))
            {
                foreach (string path in board.Settling) found.Add((FolderOf(path), path));
                if (l.LastAtt is { Outcome: SyncOutcome.Synced or SyncOutcome.NothingToDo } att)
                    foreach (string path in att.Settling) found.Add(("attachments", "attachments/" + path));
            }
            if (l.Dropped) return found;
        }
        if (setup.SettleWindow <= TimeSpan.Zero) return found;
        DateTime now = UtcNow();
        string changes = Path.Combine(l.Root, "openspec", "changes");
        foreach (string path in BoardSyncApi.RecentlyWritten(changes, now, setup.SettleWindow)) if (!IsOwnWrite(l, "b:", changes, path)) found.Add((FolderOf(path), path));
        if (settings.SyncAttachments(l.Root))
        {
            try { string dir = AttachmentsDirOf(l.Root); foreach (string path in BoardSyncApi.RecentlyWritten(dir, now, setup.SettleWindow)) if (!IsOwnWrite(l, "a:", dir, path)) found.Add(("attachments", "attachments/" + path)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { }   // no usable folder: nothing there to wait for
        }
        return [.. found.Distinct()];
    }

    /// <summary>True when the file is exactly as a pass of this service left it (size and time): the sync's own download or merge is not a write that still has to settle.</summary>
    private static bool IsOwnWrite(Link l, string kind, string dir, string relative)
    {
        (long Length, long Ticks) own;
        lock (l) if (!l.OwnWrites.TryGetValue(kind + relative, out own)) return false;
        try { FileInfo f = new(Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar))); return f.Exists && (f.Length, f.LastWriteTimeUtc.Ticks) == own; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>Notes the files this pass wrote (downloaded, merged, replaced) as it left them, for <see cref="IsOwnWrite"/>; entries older than the settle window are dropped.</summary>
    private void NoteOwnWrites(Link l, SyncReport board, SyncReport? attachments)
    {
        if (setup.SettleWindow <= TimeSpan.Zero) return;
        List<(string Key, string Full)> wrote = [];
        string changes = Path.Combine(l.Root, "openspec", "changes");
        foreach (string path in board.Downloaded.Concat(board.Merged).Concat(board.Replaced)) wrote.Add(("b:" + path, Path.Combine(changes, path.Replace('/', Path.DirectorySeparatorChar))));
        if (attachments is not null)
        {
            string dir = AttachmentsDirOf(l.Root);
            foreach (string path in attachments.Downloaded.Concat(attachments.Merged).Concat(attachments.Replaced)) wrote.Add(("a:" + path, Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar))));
        }
        long keepFrom = (UtcNow() - setup.SettleWindow).Ticks;
        lock (l)
        {
            foreach (string key in l.OwnWrites.Where(e => e.Value.Ticks < keepFrom).Select(e => e.Key).ToList()) l.OwnWrites.Remove(key);
            foreach ((string key, string full) in wrote)
                try { FileInfo f = new(full); if (f.Exists) l.OwnWrites[key] = (f.Length, f.LastWriteTimeUtc.Ticks); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
    }

    private static string FolderOf(string path) => path.Contains('/') ? path[..path.IndexOf('/')] : path;

    private string AttachmentsDirOf(string root) => app is null ? NotesApi.AttachmentsRoot(root) : Path.GetFullPath(Path.Combine(root, app.AttachmentsDir(root)));

    /// <summary>
    /// The app is closing and the user chose to wait: passes run (one settle window apart, by the setup's wait) until nothing is settling, for at most <see cref="SettleCap"/>, which is when the engine takes
    /// any file anyway. <paramref name="stop"/> ends it earlier.
    /// </summary>
    public async Task WaitForSettle(CancellationToken stop = default)
    {
        DateTime start = UtcNow();
        while (Settling().Count > 0 && UtcNow() - start < SettleCap && !stop.IsCancellationRequested)
        {
            try { await setup.Wait(setup.SettleWindow > TimeSpan.Zero ? setup.SettleWindow : TimeSpan.FromSeconds(1), stop); }
            catch (OperationCanceledException) { return; }
            List<Link> waiting;
            lock (gate) waiting = [.. links.Values];
            await Task.WhenAll(waiting.Where(l => SettlingOf(l).Count > 0).Select(Request));
        }
    }

    /// <summary>
    /// The app is closing: every project whose wait is still pending (changes not synced yet) syncs once, awaited for at most 15 seconds (<paramref name="stop"/> ends it earlier);
    /// a failure or the limit is swallowed, so the app always closes.
    /// </summary>
    public async Task SyncOnExit(CancellationToken stop = default)
    {
        List<Link> all;
        lock (gate) all = [.. links.Values];
        List<Task> passes = [];
        foreach (Link l in all)
        {
            bool pending;
            lock (l) pending = l.QuietDue is not null;
            if (pending) passes.Add(Request(l));
            else lock (l) if (l.Running) passes.Add(l.Pass);
        }
        try { await Task.WhenAll(passes).WaitAsync(ExitLimit, stop); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        catch (Exception) { }   // a failed pass is already shown as a failed sync; closing never waits on it
    }

    // ── one sync ──

    private async Task<SyncReport?> RunOnce(Link l)
    {
        string root = l.Root;
        (IBoardStorage? storage, string? problem) = settings.Open(root);
        if (storage is null)
        {
            l.Problem = problem;
            if (settings.SignInSite(root) is { } signInSite) ToastSignIn(root, signInSite);
            ToastProposal(root, "The board storage address in config.yaml changed. Confirm it in Settings, Board storage: nothing is synced until you allow it on this computer.");
            Changed?.Invoke();
            return null;
        }
        l.Problem = null;
        FollowAttachmentsFolder(l);               // before anything syncs: a folder that moved on another computer is moved here first, so the board brings notes that already say so
        settings.KeepStateForThisAddress(root);   // the sync's memory belongs to one storage: another address starts over, for the board and the attachments
        string? git = GitFolder(root);
        // #wi254 C6: each step that writes the board is a command of the project's writer, in this order (the engine's scan, plan and transfer run off it):
        await RepairMarkers(l, git);              // before the pause for markers is looked at: a file git left half merged is rebuilt here, the pause is for what cannot be
        await SeedStatusEvents(l);                // before the pass: the events it writes go up with this one
        await SeedBoardEvents(l);                 // the same for every item, subtask and note no event describes yet (#wi246): once, and two computers with the same files write the same lines
        await AdoptBoardEdits(l);                 // a file edited without an event (an editor, a pull) becomes this computer's events, which go up with this pass
        HashSet<string> sent = GatherEdited(l);
        string? project;
        using (GitHistoryApi.InRepo(root)) project = git is null ? null : GitHistoryApi.FirstCommit();      // the project's name: the first commit's hash; none without git
        SyncOptions options = new(Path.Combine(root, "openspec", "changes"), settings.StateFolder(root), storage, settings.DeviceId(), setup.UtcNow, sent, git, SettleWindow: setup.SettleWindow,
            ProjectId: project, CommittedContent: git is null ? null : rel => InWorkingLineEndings(root, rel, () => { using (GitHistoryApi.InRepo(root)) return GitHistoryApi.CommittedText("openspec/changes/" + rel); }))
        {
            Projected = SyncOptions.EveryProjectedFile,   // the item files are rebuilt from the logs after the pass (ReplayBoard): the sync carries them, it never merges them
            NextNoteId = seen => OpenSpecStoreApi.Allocate(root, OpenSpecStoreApi.NoteCounter, OpenSpecStoreApi.MaxNoteNameUnder, seen),   // #wi254 C1: the sync's clash and carry notes take their numbers from the shared counter
            ApplyThrough = apply => ApplyRemote(l, apply),   // #wi254 C6: the apply is a command of the project's writer
        };
        Changed?.Invoke();
        string key = SettingsStore.Key(root);
        SyncReport report;
        try
        {
            report = await Engine(options);
            runs.AddOrUpdate(key, 1, (_, n) => n + 1);
            if (report.Message is { Length: > 0 } message) report = report with { Message = settings.Scrub(root, message) };   // a key id is only ever shown as its last four characters
            SyncReport? attachments = report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo ? await SyncAttachments(l, storage) : null;   // after a board sync that did not fail or pause
            if (report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo) await ReplayStatusEvents(l);   // after the items: a status an item arrived with is on the list
            if (report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo) await ReplayBoard(l, report);  // then every item's log and the project's: the files say what the events say
            Handle(l, report, sent, attachments, attachmentsRan: report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo);
            NoteOwnWrites(l, report, attachments);
            RecordNotes(report, attachments);
            if (setup.SettleWindow > TimeSpan.Zero && report.Settling.Count + (attachments?.Settling.Count ?? 0) > 0) Schedule(l, setup.SettleWindow);   // files were written too recently to take: one more pass once they have settled
        }
        finally { (storage as IDisposable)?.Dispose(); }
        return report;
    }

    // ── the project's statuses: every edit is an event in the project's own events.log, which the sync carries like the items' logs; the list is what replaying the events leaves ──

    private sealed class StatusMemory
    {
        public bool Seeded { get; set; }
        public List<string> Applied { get; set; } = [];
    }

    private string StatusMemoryFile(string root) => Path.Combine(settings.ProjectFolder(root), "status-events.json");

    private StatusMemory ReadStatusMemory(string root)
    {
        MemoryReading?.Invoke("status-events.json");
        try { return JsonSerializer.Deserialize<StatusMemory>(File.ReadAllBytes(StatusMemoryFile(root))) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private void SaveStatusMemory(string root, StatusMemory memory)
    {
        try { Directory.CreateDirectory(settings.ProjectFolder(root)); DataFile.WriteAtomic(StatusMemoryFile(root), JsonSerializer.Serialize(memory)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the next pass replays what is not remembered: the replay is safe to repeat
    }

    /// <summary>Once per project on this computer: a list set before the log existed (Research added on a laptop that did not have it yet) is written as events, so the other computers get it.</summary>
    /// The memory is read and kept inside the command (#wi254 2.12: nothing reads the sync's state beside a write); once it said done, no command is queued for it again.
    private async Task SeedStatusEvents(Link l)
    {
        string root = l.Root;
        lock (l) if (l.StatusSeeded) return;
        try
        {
            await Command(l, "SeedEvents", () =>
            {
                StatusMemory memory = ReadStatusMemory(root);
                if (!memory.Seeded)
                {
                    WorkItemsApi.SeedStatusEvents();
                    memory.Seeded = true;
                    SaveStatusMemory(root, memory);
                }
                lock (l) l.StatusSeeded = true;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // not recorded: seeded at the next pass
    }

    /// <summary>Replays the status events the other computers wrote, each once (the ids are remembered on this computer), on the project's list; the items a removal moved are the app's writes and go up with the next pass.</summary>
    private async Task ReplayStatusEvents(Link l)
    {
        string root = l.Root;
        bool changed = false;
        try
        {
            await Command(l, "ReplayStatusEvents", () =>   // the memory is read and kept inside the command (#wi254 2.12)
            {
                StatusMemory memory = ReadStatusMemory(root);
                (IReadOnlyList<string> done, changed) = WorkItemsApi.ReplayStatusEvents(new HashSet<string>(memory.Applied));
                if (done.Count > 0) { memory.Applied.AddRange(done); SaveStatusMemory(root, memory); }
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (!changed) return;
        Touched?.Invoke();
        lock (l) { if (!l.Dropped) Schedule(l); }
    }

    // ── the board from its event logs (#wi246): seed once, then replay after every pass; a file edited without an event is adopted as one ──

    private string BoardMemoryFile(string root) => Path.Combine(settings.ProjectFolder(root), "board-events.json");

    private BoardReplayMemory ReadBoardMemory(string root)
    {
        MemoryReading?.Invoke("board-events.json");
        try { return JsonSerializer.Deserialize<BoardReplayMemory>(File.ReadAllBytes(BoardMemoryFile(root))) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }   // lost or unreadable: one full replay
    }

    private void SaveBoardMemory(string root, BoardReplayMemory memory)
    {
        try { Directory.CreateDirectory(settings.ProjectFolder(root)); DataFile.WriteAtomic(BoardMemoryFile(root), JsonSerializer.Serialize(memory)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The notes' files, and the project's plans and attachments folders as this app's settings keep them.</summary>
    private ReplayHooks HooksFor(string root) => NotesApi.ReplayHooks() with
    {
        ReadFolder = app is null ? null : key => key == "plansDir" ? app.PlansDir(root) : app.AttachmentsDir(root),
        WriteFolder = app is null ? null : (key, dir) => (key == "plansDir" ? app.SetPlansDir(root, dir) : app.SetAttachmentsDir(root, dir)).Success,
    };

    /// <summary>Once per project on this computer, before its first pass: what the files hold and no event says yet is written as imported events, which go up with that pass.</summary>
    /// The memory is read and kept inside the command (#wi254 2.12); once it said done, no command is queued for it again.
    private async Task SeedBoardEvents(Link l)
    {
        string root = l.Root;
        lock (l) if (l.BoardSeeded) return;
        try
        {
            await Command(l, "SeedEvents", () =>
            {
                BoardReplayMemory memory = ReadBoardMemory(root);
                if (!memory.Seeded)
                {
                    WorkItemsApi.SeedBoardEvents(HooksFor(root));
                    memory.Seeded = true;
                    SaveBoardMemory(root, memory);
                }
                lock (l) l.BoardSeeded = true;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // not recorded: seeded at the next pass
    }

    /// <summary>
    /// The files edited without an event become this computer's events, as a command of the project's writer: before each pass, and whenever the writer's reconcile found an item file changed
    /// from outside (#wi246 decision 3, #wi254 C6). The memory is read and kept inside the command, so the pass's replay and this never interleave. Nothing before the seed.
    /// </summary>
    private Task AdoptBoardEdits(Link l, bool asked = false) => Command(l, BoardWriter.AdoptEdits, () =>
    {
        IReadOnlyCollection<string>? folders = null;   // the pass's adoption: every item (an unchanged folder is passed over by its stamp)
        if (asked)
            lock (l)
            {
                l.AdoptWaiting = null;   // running: a later ask queues another
                if (!l.AdoptAll) folders = [.. l.AdoptFolders];
                l.AdoptFolders.Clear();
                l.AdoptAll = false;
            }
        string root = l.Root;
        BoardReplayMemory memory = ReadBoardMemory(root);
        if (!memory.Seeded) return;
        // a file git left with conflict markers is not an edit to adopt: the next pass repairs it first, then adopts
        if (asked && BoardSyncApi.MarkedFiles(Path.Combine(root, "openspec", "changes"), settings.StateFolder(root)).Count > 0) return;
        try { WorkItemsApi.AdoptBoardEdits(memory, HooksFor(root), folders); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        SaveBoardMemory(root, memory);
    });

    /// <summary>
    /// The writer's reconcile found an item's file changed with no event (#wi254 C6): the adoption is queued on the project's writer, once while one waits. Not while a pass runs: the files it
    /// is about to download and replay are not this computer's edits, and the pass adopts first anyway (the edit also schedules one). Completed at once for a project that does not sync.
    /// </summary>
    public Task AdoptEdits(string root, IReadOnlyCollection<string>? folders = null)
    {
        if (LinkOf(root) is not { } l) return Task.CompletedTask;
        lock (l)
        {
            if (l.Dropped || l.Running) return Task.CompletedTask;
            if (folders is null) l.AdoptAll = true;
            else l.AdoptFolders.UnionWith(folders);   // #wi254 2.12: only the folders the reconciles found changed are looked at
            return l.AdoptWaiting ??= AdoptBoardEdits(l, asked: true);
        }
    }

    /// <summary>
    /// After a pass: the logs are folded and the files made to say what they say (another computer's events), with no new events; what was edited here without an event becomes this computer's events,
    /// which go up with the next pass. The pages redraw when anything was written; a storage address another computer proposed is shown once, never applied.
    /// </summary>
    private async Task ReplayBoard(Link l, SyncReport report)
    {
        string root = l.Root;
        BoardReplayResult? result = null;
        try
        {
            await Command(l, "ReplayEvents", () =>
            {
                BoardReplayMemory memory = ReadBoardMemory(root);
                foreach (string path in report.ArrivedProjected) if (!memory.Arrived.Contains(path)) memory.Arrived.Add(path);   // another computer's copies: written over from the logs, never adopted
                if (report.ArrivedProjected.Count > 0) SaveBoardMemory(root, memory);   // kept even if the replay below fails, so the next adoption does not take them for edits
                if (Absorb(l)) lock (l) { if (!l.Dropped) Schedule(l); }   // what the app wrote before the replay is the app's
                try { result = WorkItemsApi.ReplayBoard(memory, HooksFor(root)); }
                finally { TakeReplayWrites(l); }
                SaveBoardMemory(root, memory);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (result is null) return;
        if (result.Proposal is { } proposal)
            ui.Toast($"Another computer moved the board storage ({string.Join(" ", proposal.Address.Values.Where(v => v.Length > 0))}). Confirm it in Settings, Board storage: nothing is synced there until you allow it on this computer.", ToastKind.Warning);
        if (!result.Changed) return;
        Touched?.Invoke();   // the board, the side menu's arrangements and hidden items redraw from the files the replay wrote
        Changed?.Invoke();
        if (result.Adopted.Count > 0) lock (l) { if (!l.Dropped) Schedule(l); }   // this computer's new events go up
    }

    /// <summary>
    /// The item files the replay rewrote from the logs are the sync's own writes, like a download (#wi246 C8: the sync no longer downloads them, the replay writes them): they schedule no pass,
    /// do not count as settling and are not the app's unsent edits. The event lines an adoption appended are this computer's edits and go up as usual.
    /// </summary>
    private void TakeReplayWrites(Link l)
    {
        List<string> files = [];
        lock (l)
        {
            (IReadOnlyList<string> paths, long cursor) = OpenSpecStoreApi.OwnChangesSince(l.Cursor);
            l.Cursor = cursor;
            List<string> logs = [.. paths.Where(p => Path.GetFileName(p) == "events.log")];
            if (AddEdited(l, logs)) ScheduleSave(l);
            files.AddRange(paths.Except(logs).Where(File.Exists));
            string changes = Path.Combine(l.Root, "openspec", "changes");
            files.RemoveAll(f => Path.GetRelativePath(changes, f) is var rel && (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)));
            if (files.Count == 0 || setup.SettleWindow <= TimeSpan.Zero) return;
            foreach (string full in files)
                try { FileInfo f = new(full); l.OwnWrites["b:" + Path.GetRelativePath(changes, full).Replace('\\', '/')] = (f.Length, f.LastWriteTimeUtc.Ticks); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
    }

    // ── conflict markers a git merge left in board files ──

    /// <summary>
    /// A git merge that both branches touched can leave markers in .openspec.yaml, tasks.md, a note or events.log, and be committed that way. Each such file is rebuilt from the two sides of
    /// the merge (git names them, see <see cref="GitHistoryApi.ConflictSides"/>; without them the hunks in the file are the sides) by the board's own merge, the newer side winning what
    /// both changed. It writes the working tree only (never stages or commits), counts as an edit of the app so the sync uploads it, and puts one sync-conflict event per lost change on the item.
    /// A file that cannot be rebuilt stays as it is and pauses the sync, as does a merge that is still open: git owns that state, the sync goes on when it is finished.
    /// </summary>
    private async Task RepairMarkers(Link l, string? git)
    {
        if (git is null) return;
        string root = l.Root, local = Path.Combine(root, "openspec", "changes");
        List<(string Path, MarkerRepair Repair)> repaired = [];
        IReadOnlyList<string> marked;
        try { marked = [.. BoardSyncApi.MarkedFiles(local, settings.StateFolder(root))]; }   // a look, off the writer: nothing to repair costs no command
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (!marked.Any(BoardSyncApi.CanRepairMarkers)) return;
        await Command(l, "RepairMarkers", () =>
        {
            try
            {
                foreach (string rel in marked)
                {
                    if (!BoardSyncApi.CanRepairMarkers(rel)) continue;
                    string full = Path.Combine(local, rel.Replace('/', Path.DirectorySeparatorChar));
                    string? text = DataFile.ReadText(full);
                    if (text is null) continue;
                    ConflictSides? sides = GitHistoryApi.ConflictSides("openspec/changes/" + rel, text);
                    if (BoardSyncApi.RepairMarkers(rel, text, sides?.Base, sides?.Ours, sides?.Theirs, sides?.TheirsIsNewer ?? false) is not { } repair) continue;
                    string? found = null;
                    (bool written, _) = OpenSpecStoreApi.UpdateText(full, now => (found = now) == text ? repair.Text : now);   // through the store: its lock, its stamps (no echo, no blanket re-read)
                    if (!written || found != text) continue;   // changed since it was read: left for the next pass
                    lock (l) if (AddEdited(l, [full])) ScheduleSave(l);
                    repaired.Add((rel, repair));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // what could not be written still has its markers: the sync pauses for it
            if (repaired.Count == 0) return;
            foreach ((string path, MarkerRepair repair) in repaired)
                foreach (MergeConflict c in repair.Conflicts)
                {
                    try { LogRepairedConflict(local, path, c, repair.FromGit); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
        });
        if (repaired.Count == 0) return;
        ui.Toast(repaired.Count == 1
            ? $"Repaired the conflict markers git left in {repaired[0].Path}: the newer side won what both sides changed (see the work item's worklog)"
            : $"Repaired the conflict markers git left in {repaired.Count} board files: the newer side won what both sides changed. {string.Join(", ", repaired.Take(3).Select(r => r.Path))}{(repaired.Count > 3 ? "…" : "")}", ToastKind.Info);
        Touched?.Invoke();
    }

    private static void LogRepairedConflict(string local, string path, MergeConflict c, bool fromGit)
    {
        if (ItemOf(local, path) is not { } found) return;
        NotesApi.RecordRepairedConflict(found.Item.Id, found.File, path, c.What, c.Kept, c.Dropped, fromGit);
    }

    private Task<SyncReport> Engine(SyncOptions options) => setup.Run is { } run ? run(options) : BoardSyncApi.Sync(options);

    // ── what the sync did on its own is a technical log, not an event of the item (#wi251) ──

    /// <summary>
    /// Every note of the reports (a folder or file put back, a folder followed to where another computer moved it, edits carried into a merged item) goes to the app log.
    /// It is not written on the item's events.log: the item's feed is its domain events, and the sync's own steps are not (older versions wrote them as <c>sync</c> events; the readers skip those).
    /// </summary>
    private static void RecordNotes(SyncReport board, SyncReport? attachments)
    {
        foreach (SyncNote note in (IEnumerable<SyncNote>)[.. board.Notes, .. attachments?.Notes ?? []])
            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(AppLog.For<BoardSyncService>(), "Sync {Kind} (item {Item}, folder {Folder}): {Text}", note.Kind, note.ItemId, note.Folder, note.Text);
    }

    /// <summary>
    /// The attachments the items' event logs say were taken off a note on purpose, as sync paths (<c>wi&lt;item&gt;/n&lt;note&gt;/&lt;file&gt;</c>): the log line is <c>attachment-removed | n&lt;note&gt;: &lt;file&gt;</c>.
    /// An attachment missing anywhere else is put back by the attachments sync.
    /// </summary>
    private HashSet<string> RemovedAttachments(string root)
    {
        HashSet<string> removed = new(StringComparer.Ordinal);
        InProject(root, () =>
        {
            foreach (WorkItem item in WorkItemsApi.GetEverything())
                foreach (WorkItemEvent e in WorkItemsApi.GetEvents(item.Id))
                    if (e.Kind == "attachment-removed" && e.Text.IndexOf(": ", StringComparison.Ordinal) is > 0 and int colon)
                        removed.Add($"wi{item.Id}/{e.Text[..colon]}/{e.Text[(colon + 2)..]}");
        });
        return removed;
    }

    /// <summary>The text of a board file as the last commit has it, with the line endings the working file has: the base of a merge reads the same lines whichever way git handed them back.</summary>
    private static string? InWorkingLineEndings(string root, string rel, Func<string?> committed)
    {
        if (committed() is not { } text) return null;
        bool crlf;
        try
        {
            string file = Path.Combine(root, "openspec", "changes", rel.Replace('/', Path.DirectorySeparatorChar));
            crlf = File.Exists(file) && File.ReadAllText(file).Contains("\r\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return text; }
        string unix = text.Replace("\r\n", "\n");
        return crlf ? unix.Replace("\n", "\r\n") : unix;
    }

    // ── the attachments folder: a second sync beside the board's, into the same storage under "attachments/" ──

    /// <summary>
    /// Syncs the project's attachments folder (whole files only: a picture is never merged) through the storage the board sync just used, so an
    /// attachment never reaches a storage the board would not reach. A folder that is not there is not made, and a storage that holds no attachments
    /// is not written to for a project without any: nothing happens until a file or a remote manifest exists.
    /// </summary>
    private async Task<SyncReport?> SyncAttachments(Link l, IBoardStorage storage)
    {
        string root = l.Root;
        if (!settings.SyncAttachments(root)) return null;   // switched off: nothing runs, the state folder is left as it is, nothing is deleted in the storage
        string dir = AttachmentsDirOf(root), state = settings.AttachmentsStateFolder(root);
        KeepStateForThisFolder(root, state);
        IBoardStorage view = BoardSyncApi.Under(storage, AttachmentsPrefix);
        SyncReport report;
        try
        {
            // The folder was never made, or was moved or deleted. The engine would refuse a known folder that is gone (and delete nothing), and would make state for an unknown one: say nothing.
            if (!Directory.Exists(dir) && (File.Exists(Path.Combine(state, "state.json")) || await view.Get("manifest.json") is null)) return null;
            HashSet<string> removed = RemovedAttachments(root);      // read before the engine runs: what the items' logs say was removed on purpose
            SyncOptions options = new(dir, state, view, settings.DeviceId(), setup.UtcNow, null, null, WholeFilesOnly: true, SettleWindow: setup.SettleWindow, RemovedOnPurpose: removed.Contains);
            report = await Engine(options);
        }
        catch (BoardStorageException e) { report = new SyncReport(SyncOutcome.Failed, e.Message, [], [], [], [], [], [], []) { SignInExpired = e.SignInExpired }; }
        if (report.Message is { Length: > 0 } message) report = report with { Message = settings.Scrub(root, message) };
        return report;
    }

    // ── the attachments folder is a project setting: it can change under this computer ──

    private const string SeenDirFile = "attachments-dir.txt", StateDirFile = "attachments-state-dir.txt";

    private string? ReadMemory(string root, string name)
    {
        MemoryReading?.Invoke(name);
        try { return DataFile.ReadText(Path.Combine(settings.ProjectFolder(root), name))?.Trim() is { Length: > 0 } text ? text : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private void WriteMemory(string root, string name, string value)
    {
        try { Directory.CreateDirectory(settings.ProjectFolder(root)); DataFile.WriteAtomic(Path.Combine(settings.ProjectFolder(root), name), value); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the next look writes it again
    }

    /// <summary>
    /// The project's attachments folder is a setting in the repository, so a pull can change it. A different folder than the one this computer last had, with files in the old one,
    /// is followed here: they are moved (once; the notes may already say the new place, which the move allows) and one toast says so. Compared on open as well, for a change that came
    /// while the app was closed. Runs inside the sync loop, so a move waits for a sync that is running. A change made in this app's settings was recorded by
    /// <see cref="AttachmentsFolderChangingHere"/> first and is never moved here (the settings page asks the user itself).
    /// </summary>
    private void FollowAttachmentsFolder(Link l)
    {
        if (app is null) return;
        string root = l.Root, current = app.AttachmentsDir(root);
        lock (l) if (l.SeenLoaded && l.SeenDir == current) return;   // nothing moved: no command
        AttachmentsMoveResult? result = null;
        CommandNow(l, "FollowAttachments", () =>   // it rewrites the notes' links: a writer command; the memory of the folder is read and kept inside it too (#wi254 2.12)
        {
            bool loaded;
            lock (l) loaded = l.SeenLoaded;
            string? read = loaded ? null : ReadMemory(root, SeenDirFile), seen;
            lock (l)
            {
                if (!l.SeenLoaded) (l.SeenDir, l.SeenLoaded) = (read, true);
                seen = l.SeenDir;
                l.SeenDir = current;
            }
            if (seen == current) return;
            WriteMemory(root, SeenDirFile, current);
            if (seen is null) return;   // the first look at this project: nothing to follow from
            try { if (NotesApi.CountAttachmentFiles(root, seen) > 0) result = NotesApi.MoveAttachments(root, seen, current); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result = new AttachmentsMoveResult(false, e.Message); }
            if (result is { Success: true }) WriteMemory(root, StateDirFile, current);   // the moved files are the same set: the attachments sync's memory is about the new place now
        });
        if (result is null) return;   // nothing in the old folder: this computer has nothing to move (the attachments sync brings what the storage holds)
        if (!result.Success)
        {
            ui.Toast($"Attachments could not be moved to {current} to follow the project's settings: {result.Message}", ToastKind.Warning);
            return;
        }
        ui.Toast($"Attachments moved to {current} to follow the project's settings: {result.Message}", ToastKind.Info);
        Touched?.Invoke();
        lock (l) { if (!l.Dropped) Schedule(l); }   // the notes the move rewrote are the app's writes
    }

    /// <summary>
    /// This app's settings page changes the attachments folder (and, for "Move", moves the files itself): it says so BEFORE it saves, so the service does not take the change for a pull.
    /// <paramref name="moved"/>: the files went with it, so the attachments sync's memory (keyed by the path inside the folder) is still right. A folder changed without moving the files
    /// ("Keep them where they are") is a different set: the sync starts over for it as a first connection, which never deletes anything in the storage.
    /// </summary>
    public void AttachmentsFolderChangingHere(string root, string newDir, bool moved)
    {
        if (LinkOf(root) is not { } l) return;
        lock (l) (l.SeenDir, l.SeenLoaded) = (newDir, true);
        WriteMemory(root, SeenDirFile, newDir);
        if (moved) WriteMemory(root, StateDirFile, newDir);
    }

    /// <summary>
    /// The attachments sync's memory is keyed by paths inside the folder. When the folder it was made for is not the one in effect (and no move carried it over), it is about files that are
    /// not there: dropped, so those paths are not taken for deletions. The first sync after that is a first connection.
    /// </summary>
    private void KeepStateForThisFolder(string root, string state)
    {
        if (app is null) return;
        string current = app.AttachmentsDir(root);
        string? made = ReadMemory(root, StateDirFile);
        if (made == current) return;
        try { if (made is not null) BoardStorageSettings.ForgetSyncState(state); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }   // not recorded: tried again at the next sync
        WriteMemory(root, StateDirFile, current);
    }

    private const string AttachmentsPrefix = "attachments";

    private static string? GitFolder(string root)
    {
        string git = Path.Combine(root, ".git");
        return Directory.Exists(git) || File.Exists(git) ? git : null;
    }

    /// <summary>
    /// The board-relative paths the app wrote since the last sync that succeeded. The module that writes tells the store (every own write is
    /// recorded there, in this process, an agent's tool call included); a log an older board server left in the data folder is read and cleared here once.
    /// What git or an editor wrote is in neither: it is an outside edit. The set is kept in a file in the
    /// project's data folder too, so a restart of the app does not turn the app's unsynced edits into outside edits.
    /// </summary>
    private HashSet<string> GatherEdited(Link l)
    {
        DrainServerWrites();
        lock (l)
        {
            Absorb(l);
            l.AppWrote = false;   // what was written before this gather goes up with this pass: the settle wait waits only for writes after it
            return [.. l.Edited];
        }
    }

    /// <summary>
    /// Takes what the store recorded of the app's own writes since the last look into the set and keeps the set on disk: the record of the writer's own writes (the module commands, the sync's
    /// apply and replay, an adoption's events), never what a walk found changed from outside (#wi254 2.12: a checkout that put older content back is not the app's edit, so the planner's
    /// stale rule keeps it from going up; a hand edit goes up once an adoption made it this computer's events, which are own writes). True when the app wrote in the project's board since the last look, a file
    /// already in the set included (an agent's burst writes the same files again: #wi254 C6's settle wait counts those).
    /// </summary>
    private static bool Absorb(Link l)
    {
        lock (l)
        {
            (IReadOnlyList<string> paths, long cursor) = OpenSpecStoreApi.OwnChangesSince(l.Cursor);
            l.Cursor = cursor;
            if (AddEdited(l, paths)) ScheduleSave(l);
            string local = Path.Combine(l.Root, "openspec", "changes");
            bool wrote = paths.Any(p => Path.GetRelativePath(local, p) is var rel && !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel));
            if (wrote) l.AppWrote = true;
            return wrote;
        }
    }

    /// <summary>Adds the full paths that lie in the project's board to the set, a folder as the files in it; true when the set grew.</summary>
    private static bool AddEdited(Link l, IEnumerable<string> fullPaths)
    {
        string local = Path.Combine(l.Root, "openspec", "changes");
        int before = l.Edited.Count;
        foreach (string full in fullPaths)
        {
            string rel = Path.GetRelativePath(local, full);
            if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) continue;
            if (Directory.Exists(full))
                foreach (string file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)) l.Edited.Add(Path.GetRelativePath(local, file).Replace('\\', '/'));
            else l.Edited.Add(rel.Replace('\\', '/'));
        }
        return l.Edited.Count != before;
    }

    // ── the set of app edits survives a restart ──

    internal const string EditedFileName = "edited-in-app.txt";

    /// <summary>The most this app reads of a file in its data folder that another process can also write (server-writes.log, edited-in-app.txt).</summary>
    internal const long MaxLogBytes = 16 * 1024 * 1024;

    private static void LoadEdited(Link l)
    {
        try
        {
            if (!File.Exists(l.EditedFile) || new FileInfo(l.EditedFile).Length > MaxLogBytes) return;   // too large to be ours: unreadable, and the next save replaces it
            foreach (string line in DataFile.ReadLines(l.EditedFile))
                if (line.Trim() is { Length: > 0 } path && !path.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(path)) l.Edited.Add(path.Replace('\\', '/'));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // unreadable = none: the worst case is a stale file taken for an outside edit
    }

    /// <summary>The set grew or shrank: it is written at once (a small file, and only when the set changed), so nothing waits on a timer.</summary>
    private static void ScheduleSave(Link l)
    {
        lock (l) if (l.Dropped) return;
        SaveEdited(l);
    }

    /// <summary>Writes the set to its file (one path per line, atomically); an empty set removes the file.</summary>
    private static void SaveEdited(Link l)
    {
        string[] paths;
        lock (l)
        {
            paths = [.. l.Edited.Order(StringComparer.Ordinal)];
        }
        if (l.EditedFile.Length == 0) return;
        lock (l.SaveLock)
        {
            try
            {
                if (paths.Length == 0) { DataFile.Delete(l.EditedFile); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(l.EditedFile)!);
                DataFile.WriteAtomic(l.EditedFile, string.Join('\n', paths) + "\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the next change writes it again
        }
    }

    private static void ForgetEdited(Link l)
    {
        lock (l) l.Edited.Clear();
        SaveEdited(l);
    }

    private readonly object drainGate = new();

    /// <summary>
    /// Reads and clears the board server's log of the files it wrote and hands every path to the project it lies in (the log is one file for all
    /// projects, so no project may take what is another's). The sets are saved before the log is deleted, so a crash in between loses nothing, and a
    /// batch a crashed run left behind (.reading) is read first. Paths of a project that is not syncing yet stay in the log until it is, if the file still exists.
    /// </summary>
    private void DrainServerWrites()
    {
        string file = Path.Combine(settings.DataFolder, ServerWrites.FileName);
        lock (drainGate)
        {
            List<string> batches = [.. Directory.Exists(settings.DataFolder) ? Directory.EnumerateFiles(settings.DataFolder, ServerWrites.FileName + ".*.reading") : []];
            try
            {
                if (File.Exists(file))
                {
                    string taken = file + "." + Guid.NewGuid().ToString("N") + ".reading";
                    File.Move(file, taken);
                    batches.Add(taken);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the server is writing it just now: the next sync reads it
            if (batches.Count == 0) return;

            List<string> lines = [];
            List<string> unread = [];
            foreach (string batch in batches)
            {
                try
                {
                    // Beyond the cap the file is not read at all and is deleted with the other batches: its paths are lost, so those board files look like outside
                    // edits at the next sync (the worst case is old content replaced by the synced version, which the stale toast and the trash cover).
                    if (new FileInfo(batch).Length > MaxLogBytes) continue;
                    foreach (string raw in DataFile.ReadLines(batch))
                    {
                        if (raw.Trim() is not { Length: > 0 } text) continue;
                        try { lines.Add(Path.GetFullPath(text)); }
                        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }   // one bad line (a NUL, a device name) is skipped, never the batch
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unread.Add(batch); }
            }
            List<Link> all;
            lock (gate) all = [.. links.Values];
            List<string> unclaimed = [];
            foreach (string path in lines.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                bool claimed = false;
                foreach (Link l in all)
                {
                    string local = Path.GetFullPath(Path.Combine(l.Root, "openspec", "changes")) + Path.DirectorySeparatorChar;
                    if (!path.StartsWith(local, StringComparison.OrdinalIgnoreCase)) continue;
                    lock (l) AddEdited(l, [path]);
                    claimed = true;
                }
                if (!claimed && (File.Exists(path) || Directory.Exists(path))) unclaimed.Add(path);
            }
            foreach (Link l in all) SaveEdited(l);
            try { if (unclaimed.Count > 0) File.AppendAllLines(file, unclaimed); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unread.AddRange(batches); }   // keep the batches: nothing is lost, the next sync reads them again
            foreach (string batch in batches.Except(unread))
                try { File.Delete(batch); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ── what a report means ──

    /// <summary>
    /// One look at what a sync cycle did: the board's report and, when it ran, the attachments' (<paramref name="attachments"/>; <paramref name="attachmentsRan"/> says whether the
    /// cycle got that far, so a failed board sync leaves the last attachments report as it was). One state line and one toast per kind of news for both.
    /// </summary>
    private void Handle(Link l, SyncReport report, HashSet<string> sent, SyncReport? attachments = null, bool attachmentsRan = false)
    {
        string project = Path.GetFileName(l.Root.TrimEnd('\\', '/'));
        lock (l)
        {
            l.Last = report;
            l.LastAt = Now();
            if (attachmentsRan) l.LastAtt = attachments;
            if (report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo)
            {
                l.Edited.ExceptWith(sent);   // only what this sync saw: a write made while it ran stays for the next
                ScheduleSave(l);
                l.FailedInRow = false;
                l.BlockedToasted = null;
            }
        }
        if (report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo)
            lock (gate) signInToasted.Remove(SettingsStore.Key(l.Root));   // the session works: a later refusal prompts again, however the sign-in was made
        switch (report.Outcome)
        {
            case SyncOutcome.Failed:
                if (!SessionRefused(l.Root, report) && !l.FailedInRow) ui.Toast($"Sync failed for {project}: {report.Message}", ToastKind.Warning);   // once: not at every sync while offline
                l.FailedInRow = true;
                break;
            case SyncOutcome.Blocked:
                // One toast when a pause starts. A git pause is one pause however its message changes (one more conflicted file).
                string pause = report.Blocked == SyncBlock.GitBusy ? "git" : report.Message ?? "";
                if (l.BlockedToasted != pause)
                    ui.Toast(report.Blocked == SyncBlock.GitBusy ? $"Sync paused for {project}: {report.Message}" : $"Sync paused for {project}: {report.Message} See Settings, Board storage.", ToastKind.Warning);
                l.BlockedToasted = pause;
                break;
            default:
                int received = Received(report), receivedFiles = attachments is null ? 0 : Received(attachments);
                if (received + receivedFiles > 0)
                    ui.Toast(received == 0
                        ? $"Received {receivedFiles} attachment{(receivedFiles == 1 ? "" : "s")} from the storage"
                        : $"Received {received + receivedFiles} change{(received + receivedFiles == 1 ? "" : "s")} from the storage", ToastKind.Info);
                if (report.BackedUp.Count > 0)
                    ui.Toast($"First sync of {project}: {report.BackedUp.Count} file{(report.BackedUp.Count == 1 ? "" : "s")} here differed from the storage's and were replaced. Your copies are in the backup folder {report.BackupFolder ?? Path.GetDirectoryName(report.BackedUp[0])}", ToastKind.Warning);
                if (report.Stale.Count > 0)
                    ui.Toast(report.Stale.Count == 1
                        ? "1 board file was older than the synced version and was replaced by it"
                        : $"{report.Stale.Count} board files were older than the synced version and were replaced by it", ToastKind.Info);
                int trashed = report.Trashed.Count + (attachments?.Trashed.Count ?? 0);
                if (trashed > 0)
                    ui.Toast(trashed == 1
                        ? $"1 file the sync removed is kept in the trash for {TrashDays} days"
                        : $"{trashed} files the sync removed are kept in the trash for {TrashDays} days", ToastKind.Info);
                if (report.SkippedLinks.Count > 0)
                {
                    string set = string.Join('\n', report.SkippedLinks.Order(StringComparer.Ordinal));
                    if (l.SkippedToasted != set) ui.Toast(SkippedText(report.SkippedLinks), ToastKind.Warning);   // once for a set, not at every look
                    l.SkippedToasted = set;
                }
                else l.SkippedToasted = null;
                // report.Replaced (copies of files a download replaced) is not announced: nothing was removed, and the trash link shows as soon as the folder exists.
                if (report.Conflicts.Count > 0) Record(l, report.Conflicts);
                if (attachmentsRan) HandleAttachments(l, project, attachments);
                ToastTooLarge(l, project, report, attachments);
                break;
        }
        Changed?.Invoke();
    }

    private static int Received(SyncReport r) => r.Downloaded.Concat(r.Merged).Concat(r.DeletedHere).Distinct().Count();

    /// <summary>What only the attachments' sync has to say: it failed or paused, its first connection replaced files, it had a conflict. What it received and trashed is told with the board's.</summary>
    private void HandleAttachments(Link l, string project, SyncReport? report)
    {
        switch (report)
        {
            case { Outcome: SyncOutcome.Failed }:
                if (!SessionRefused(l.Root, report) && !l.AttFailedInRow) ui.Toast($"Attachments sync failed for {project}: {report.Message}", ToastKind.Warning);   // once: not at every sync while offline
                l.AttFailedInRow = true;
                return;
            case { Outcome: SyncOutcome.Blocked }:
                if (l.AttBlockedToasted != report.Message) ui.Toast($"Attachments sync paused for {project}: {report.Message} See Settings, Board storage.", ToastKind.Warning);
                l.AttBlockedToasted = report.Message;
                return;
        }
        l.AttFailedInRow = false;
        l.AttBlockedToasted = null;
        if (report is null) return;
        if (report.BackedUp.Count > 0)
            ui.Toast($"First sync of {project}'s attachments: {report.BackedUp.Count} file{(report.BackedUp.Count == 1 ? "" : "s")} here differed from the storage's and were replaced. Your copies are in the backup folder {report.BackupFolder ?? Path.GetDirectoryName(report.BackedUp[0])}", ToastKind.Warning);
        if (report.Conflicts.Count > 0) RecordAttachmentConflicts(l, report.Conflicts);
    }

    /// <summary>
    /// A file changed on both computers: the newer whole copy was kept and the other is in the trash. One toast for the sync naming the file (or how many); and when the path
    /// is <c>wi&lt;id&gt;/…</c> and that work item exists, one sync-conflict event on it. Never a note, and nothing at all on an item for a path that names none.
    /// </summary>
    private void RecordAttachmentConflicts(Link l, IReadOnlyList<SyncConflict> conflicts)
    {
        ui.Toast(conflicts.Count == 1
            ? $"Attachment {conflicts[0].Path} changed on both computers: the newer copy was kept, the other is in the trash"
            : $"{conflicts.Count} attachments changed on both computers: the newer copies were kept, the others are in the trash. {string.Join(", ", conflicts.Take(3).Select(c => c.Path))}{(conflicts.Count > 3 ? "…" : "")}", ToastKind.Warning);
        bool logged = false;
        CommandNow(l, "RecordConflicts", () =>
        {
            foreach (SyncConflict c in conflicts)
            {
                try { logged |= NotesApi.RecordAttachmentConflict(c.Path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        });
        if (logged)
        {
            Touched?.Invoke();
            lock (l) { if (!l.Dropped) Schedule(l); }   // the event is the app's write: it goes up on the next sync
        }
    }

    private const long BigMb = 64;

    /// <summary>Files over the size limit, from both syncs: one line while any exist (see <see cref="TooLargeText"/>) and one toast the first time a given set is seen.</summary>
    private void ToastTooLarge(Link l, string project, SyncReport board, SyncReport? attachments)
    {
        string? text = TooLargeText(board, attachments);
        string set = text is null ? "" : string.Join('\n', board.TooLarge.Concat(attachments?.TooLarge ?? []).Order(StringComparer.Ordinal));
        if (text is not null && l.TooLargeToasted != set) ui.Toast(text, ToastKind.Warning);
        l.TooLargeToasted = set.Length == 0 ? null : set;
    }

    private static string? TooLargeText(SyncReport board, SyncReport? attachments)
    {
        List<string> all = [.. board.TooLarge, .. attachments?.TooLarge ?? []];
        if (all.Count == 0) return null;
        return all.Count == 1 ? $"1 file is over {BigMb} MB and is not synced: {all[0]}" : $"{all.Count} files are over {BigMb} MB and are not synced: {all[0]}…";
    }

    /// <summary>The words for links the sync refused to follow: how many and the first one.</summary>
    private static string SkippedText(IReadOnlyList<string> links) =>
        links.Count == 1
            ? $"1 link inside the board was skipped: the sync never follows links. {links[0]}"
            : $"{links.Count} links inside the board were skipped: the sync never follows links. {links[0]}…";

    internal const int TrashDays = 30;   // how long the engine keeps its trash (BoardSync's SyncStateStore.TrashKeepDays); also how long the chats' trash is kept (ChatStore.Prune)

    // ── conflicts: the side that lost is never gone ──

    private void Record(Link l, IReadOnlyList<SyncConflict> conflicts)
    {
        string local = Path.Combine(l.Root, "openspec", "changes");
        List<(SyncConflict Conflict, string Why)> toFile = [];
        int recorded = 0;
        CommandNow(l, "RecordConflicts", () =>   // after the apply in the same writer: the store and the index already have what it wrote
        {
            foreach (SyncConflict c in conflicts)
            {
                try { if (OnItem(local, c)) { recorded++; continue; } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                toFile.Add((c, "the work item is gone or could not be written"));
            }
        });
        if (recorded > 0)
        {
            ui.Toast($"{recorded} sync conflict{(recorded == 1 ? "" : "s")}: what was dropped is kept in the worklog of the work item", ToastKind.Warning);
            Touched?.Invoke();
            lock (l) { if (!l.Dropped) Schedule(l); }   // the events and notes are the app's writes: they go up on the next sync
        }
        if (toFile.Count > 0) KeepInFiles(l, toFile);
    }

    private static string Clip(string text)
    {
        string one = string.Join(" / ", text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return one.Length <= 120 ? one : one[..117] + "...";
    }

    /// <summary>The work item whose folder holds the board-relative path (an archived one too) and the path inside that folder; null when there is none.</summary>
    internal static (WorkItem Item, string File)? ItemOf(string local, string path)
    {
        string[] segments = path.Split('/');
        int depth = segments[0] == "archive" && segments.Length > 2 ? 2 : 1;
        string folder = Path.GetFullPath(Path.Combine(local, string.Join('/', segments.Take(depth))));
        string file = string.Join('/', segments.Skip(depth));
        if (file.Length == 0) return null;
        WorkItem? item = ItemsCache.All(includeHidden: true).Concat(ItemsCache.Board().Archived).FirstOrDefault(w => string.Equals(Path.GetFullPath(w.Path).TrimEnd('\\', '/'), folder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        return item is null || !Directory.Exists(item.Path) ? null : (item, file);
    }

    /// <summary>Puts one conflict on its work item (an event for a changed field, a note for lost text); false when there is no such item.</summary>
    private static bool OnItem(string local, SyncConflict c)
    {
        if (ItemOf(local, c.Path) is not { } found) return false;
        (WorkItem item, string file) = found;
        return NotesApi.RecordSyncConflict(item.Id, file, c.Path, c.What, c.Kept, c.Dropped, c.DroppedHere);
    }

    /// <summary>Which side lost, from the point of view of the computer that synced.</summary>
    private static string Whose(SyncConflict c) => c.DroppedHere ? "this computer's change" : "another computer's change";

    private void KeepInFiles(Link l, List<(SyncConflict Conflict, string Why)> items)
    {
        string dir = Path.Combine(settings.ProjectFolder(l.Root), "conflicts");
        try { Directory.CreateDirectory(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the writes below say what failed
        foreach ((SyncConflict c, string why) in items)
        {
            string name = $"{Now():yyyyMMdd-HHmmss}-{new string([.. c.Path.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' ? ch : '_')])}.txt";
            try { DataFile.WriteAtomic(Path.Combine(dir, name), $"{c.Path}\n{c.What}; kept: {c.Kept}; dropped: {Whose(c)}\nThe text that was dropped ({why}):\n\n{c.Dropped}\n"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ui.Toast($"A sync conflict could not be kept ({e.Message}); this is what was dropped from {c.Path}: {Clip(c.Dropped)}", ToastKind.Warning);   // never gone: at least said
                continue;
            }
        }
        ui.Toast($"{items.Count} sync conflict{(items.Count == 1 ? "" : "s")} could not be put on a work item; what was dropped is kept in {dir}", ToastKind.Warning);
    }

    // ── what the page shows ──

    private int statusRuns;

    /// <summary>Test seam: how many times a status was worked out (not drawn): the page keeps the last one.</summary>
    internal int StatusRuns => Volatile.Read(ref statusRuns);

    /// <summary>
    /// Works the status out now from the link, the settings, the git folder and the board's files. Nothing is written (it is called when something changed, never to draw):
    /// the page keeps the answer until the next change.
    /// </summary>
    public SyncStatus Status(string root)
    {
        Interlocked.Increment(ref statusRuns);
        if (settings.Unreadable(root)) return new(false, settings.Problem(root) ?? "", false, 0);
        if (settings.Config(root) is null) return new(false, "This folder only", false, 0);
        if (settings.Proposal(root) is { } proposal) return new(true, proposal.Line, false, 0, null, proposal);   // asked, not allowed: nothing runs, whatever a link still remembers
        if (LinkOf(root) is not { } l) return new(true, settings.Problem(root) ?? "Not syncing", false, 0);
        string local = Path.Combine(root, "openspec", "changes");
        string? paused;
        try { paused = l.LastPause = BoardSyncApi.GitPause(local, GitFolder(root), settings.StateFolder(root)); }   // git in the middle of a merge: shown now, not only after the next sync
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { paused = l.LastPause; }   // a pass is saving the state right now: what the last render showed
        string boardTrash = Path.Combine(settings.StateFolder(root), "trash"), attachmentsTrash = Path.Combine(settings.AttachmentsStateFolder(root), "trash");
        // One link for both syncs' trash: the folder that is there, or the sync folder that holds both when both are.
        string? trash = Directory.Exists(boardTrash) ? Directory.Exists(attachmentsTrash) ? settings.ProjectFolder(root) : boardTrash : Directory.Exists(attachmentsTrash) ? attachmentsTrash : null;
        int unsent;
        lock (l)
        {
            unsent = Pending(l).Count;
            string line = Line(l, unsent, paused);
            return new(true, line, l.Running && l.Last is null, unsent, trash, null, l.Last is { SkippedLinks.Count: > 0 } last ? SkippedText(last.SkippedLinks) : null,
                l.Last is { } board ? TooLargeText(board, l.LastAtt) : null);
        }
    }

    /// <summary>The board-relative paths the next pass sends as the app's edits: the kept set and what the app wrote since the last look. Call it holding <paramref name="l"/>.</summary>
    private static HashSet<string> Pending(Link l)
    {
        string local = Path.Combine(l.Root, "openspec", "changes");
        HashSet<string> pending = new(l.Edited, StringComparer.Ordinal);
        foreach (string full in OpenSpecStoreApi.OwnChangesSince(l.Cursor).Paths)
            if (Path.GetRelativePath(local, full) is { } rel && !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel)) pending.Add(rel.Replace('\\', '/'));
        return pending;
    }

    /// <summary>What <see cref="Status"/> counts as not sent yet (a test reads the paths).</summary>
    internal IReadOnlySet<string> Unsent(string root)
    {
        if (LinkOf(root) is not { } l) return new HashSet<string>();
        lock (l) return Pending(l);
    }

    private string Line(Link l, int unsent, string? paused)
    {
        if (l.Problem is not null) return l.Problem;
        string more = unsent > 0 ? $" ({unsent} change{(unsent == 1 ? "" : "s")} not sent)" : "";
        if (paused is not null) return $"Paused: {paused}{more}";
        switch (l.Last)
        {
            case null: return l.Running ? "Syncing…" : l.QuietDue is { } due0 ? $"Waiting to sync at {Clock(due0)}" : "Waiting to sync";
            case { Outcome: SyncOutcome.Failed } r: return $"Failed: {r.Message}{more}";
            case { Outcome: SyncOutcome.Blocked } r: return $"Paused: {r.Message}{more}";
            case { Outcome: SyncOutcome.Synced or SyncOutcome.NothingToDo } when l.LastAtt is { Outcome: SyncOutcome.Failed or SyncOutcome.Blocked } a: return $"Attachments: {a.Message}{more}";   // the board was fine: the attachments' trouble is the state
            case { Outcome: SyncOutcome.Synced or SyncOutcome.NothingToDo } when SettlingOf(l) is { Count: > 0 } settling: return SettlingLine(settling) + more;   // not "Nothing new": files wait
            case { Outcome: SyncOutcome.NothingToDo } when l.QuietDue is null && l.LastAtt is { Outcome: SyncOutcome.Synced }: return SyncedLine(l.Last, l.LastAtt, l.LastAt);   // only attachments moved
            case { Outcome: SyncOutcome.Synced or SyncOutcome.NothingToDo } when l.QuietDue is { } due: return $"Waiting to sync at {Clock(due)}{more}";   // a change since the last sync: the wait is what is next
            case { Outcome: SyncOutcome.NothingToDo }: return $"Nothing new, checked at {l.LastAt:HH:mm}";
            default: return SyncedLine(l.Last, l.LastAtt, l.LastAt);
        }
    }

    private static string SettlingLine(List<(string Folder, string File)> settling)
    {
        List<string> folders = [.. settling.Select(s => s.Folder).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        string names = string.Join(", ", folders.Take(3)) + (folders.Count > 3 ? "…" : "");
        return $"Waiting for {settling.Count} file{(settling.Count == 1 ? "" : "s")} to settle ({(folders.Count == 1 ? "folder" : "folders")} {names})";
    }

    /// <summary>One line for both syncs: the board's files and the attachments are counted together; when only attachments moved, it says so.</summary>
    private string Clock(DateTime utc) => utc.ToLocalTime().ToString("HH:mm");

    private static string SyncedLine(SyncReport board, SyncReport? attachments, DateTime at)
    {
        (int boardReceived, int boardSent) = Counts(board);
        (int fileReceived, int fileSent) = attachments is null ? (0, 0) : Counts(attachments);
        List<string> parts = [];
        if (boardReceived + boardSent == 0 && fileReceived + fileSent > 0)
        {
            if (fileReceived > 0) parts.Add($"{fileReceived} attachment{(fileReceived == 1 ? "" : "s")} received");
            if (fileSent > 0) parts.Add($"{fileSent} attachment{(fileSent == 1 ? "" : "s")} sent");
        }
        else
        {
            if (boardReceived + fileReceived > 0) parts.Add($"{boardReceived + fileReceived} received");
            if (boardSent + fileSent > 0) parts.Add($"{boardSent + fileSent} sent");
        }
        return $"Synced at {at:HH:mm}" + (parts.Count > 0 ? ": " + string.Join(", ", parts) : "");
    }

    private static (int Received, int Sent) Counts(SyncReport r) => (Received(r), r.Uploaded.Concat(r.DeletedInStorage).Distinct().Count());

    /// <summary>Asks the storage whether it answers, with what is saved now.</summary>
    public async Task<(bool Success, string Message)> Test(string root)
    {
        (IBoardStorage? storage, string? problem) = settings.Open(root);
        if (storage is null) return (false, problem ?? "This project is not connected to a storage.");
        try { (bool ok, string message) = await BoardSyncApi.TestConnection(storage); return (ok, settings.Scrub(root, message)); }
        catch (Exception e) when (e is not OperationCanceledException) { return (false, settings.Scrub(root, $"Could not reach the storage: {e.Message}")); }
    }

    public void Dispose()
    {
        settings.Changed -= ConfigureAll;
        List<Link> all;
        lock (gate) { all = [.. links.Values]; links.Clear(); }
        foreach (Link l in all) Stop(l);
    }
}

/// <summary>
/// Legacy: until the app served agents itself, the board server wrote in a process of its own and appended the path of every file it wrote to this file in the data folder, which the sync reads and
/// clears (<c>DrainServerWrites</c>), so those writes counted as the app's edits and git's did not. Agents now write in the app's process, where every write is recorded in the store like the window's;
/// nothing writes this file any more, and it is still read once, for what an older server left behind.
/// </summary>
public static class ServerWrites
{
    public const string FileName = "server-writes.log";
}
