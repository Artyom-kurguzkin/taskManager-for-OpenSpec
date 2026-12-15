using Features;
using GitHistory;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using TaskManager.BackgroundJobs;
using TaskManager.Helpers;

namespace TaskManager.AppState;

/// <summary>
/// Composition-root glue for the UI: opens a repository (configuring every module), and tells pages to
/// re-read when files change on disk or after the app's own edits.
/// </summary>
public sealed partial class Workspace : IDisposable
{
    private readonly SettingsStore settings;
    private readonly UiService ui;   // the first window's: where a dialog asked for without a window goes
    private readonly List<UiService> windows = [];   // every open window's dialogs and toasts: a notice goes to all of them
    private readonly BoardSyncService? sync;   // null where no storage can be connected (tests that do not register it)
    private readonly object guidesGate = new();   // the guides check and a project's configuring, one at a time (the watcher's thread, the pool and an opening at once)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> shapesSeen = new(StringComparer.OrdinalIgnoreCase);   // each open project's ShapeVersion when last looked at
    private string? guideNotice;
    private readonly object noticeGate = new();   // the notice is added to on the pool (an opening's guide and worklog tracking) while the window takes it

    /// <summary>What to tell the user about agent guides the app just created or refreshed (once), or null.</summary>
    public string? TakeGuideNotice()
    {
        lock (noticeGate)
        {
            string? notice = guideNotice;
            guideNotice = null;
            return notice;
        }
    }

    private void AddNotice(string line)
    {
        lock (noticeGate) guideNotice = guideNotice is null ? line : guideNotice + " " + line;
    }

    private void NoteGuide(string root, GuideChange change)
    {
        string line = change switch
        {
            GuideChange.Created => $"Created openspec/{AgentGuide.FileName} in {Path.GetFileName(root)}: the conventions agents should follow here. Add a line pointing to it in your CLAUDE.md / AGENTS.md.",
            GuideChange.Updated => $"Updated openspec/{AgentGuide.FileName} in {Path.GetFileName(root)} to the app's newer conventions.",
            _ => "",
        };
        if (line.Length > 0) AddNotice(line);
    }

    public Workspace(SettingsStore settings, UiService ui, BoardSyncService? sync = null, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        this.settings = settings;
        this.ui = ui;
        windows.Add(ui);
        this.sync = sync;
        if (sync is not null) { sync.InProject = In; sync.InWriter = InSyncWriter; sync.Touched += OnSyncTouched; }
        OpenSpecStoreApi.Changed += OnOutsideChange;
        OpenSpecStoreApi.Reconciler = QueueReconcile;   // the watcher's paths (or "everything", when it lost track) become a Reconcile command of the project's writer (#wi254 C5)
        Caches.RepairAsked += QueueRepair;   // a read found notes to settle: queued on the project's writer (#wi254 C4)
        Caches.AdoptAsked += QueueAdopt;     // a reconcile found item files edited with no event: the sync adopts those folders (#wi254 2.12)
        Caches.Repaired += OnRepaired;
        GitHistoryApi.Changed += OnGitChanged;
        Caches.LandedIn += OnCacheLanded;
        Caches.Written += OnWritten;   // a board writer's command wrote: the pages after the quiet time, then the sync
        settings.Changed += OnSettingsChanged;
    }

    /// <summary>
    /// What each configured project's guide and Notes folder were configured from (full path to <see cref="Folders"/>): the projects <see cref="ConfigureProject"/> has been through (a project is configured
    /// when it opens, not when its folder is first read). Read and written under <see cref="guidesGate"/> only (#wi247 1.45: an opening set it for every project at once, unlocked, and could take another
    /// project's moved plans folder as seen before the check had rewritten its guide).
    /// </summary>
    private readonly Dictionary<string, (string Plans, string Attachments)> plansSeen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A project's plans folder and attachments (images) folder: the project's own (which a pull can change), the old one-folder key, or the old per-computer values. Reads its config.yaml (the store keeps it).</summary>
    private (string Plans, string Attachments) Folders(string root) => (settings.PlansDir(root), settings.AttachmentsDir(root));

    /// <summary>Configures a project that opens (or opens again): under <see cref="guidesGate"/>, from its folders as they are now.</summary>
    internal void ConfigureProject(string root)
    {
        lock (guidesGate) ConfigureProject(root, Folders(root));
    }

    /// <summary>Gives the Notes module the project's attachments folder and brings the project's agent guide up to date with its plans and attachments folders, read once by the caller. Under <see cref="guidesGate"/>.</summary>
    private void ConfigureProject(string root, (string Plans, string Attachments) folders)
    {
        plansSeen[Path.GetFullPath(root)] = folders;
        NotesApi.SetAttachmentsDir(root, folders.Attachments);
        if (WriterLock.Refused(root)) return;   // decision 3: a board another app instance owns gets no guide rewrite or migration from here (the lock's return configures it again)
        NoteGuide(root, AgentGuide.Ensure(root, folders.Plans, folders.Attachments));
        try { Scoped(root, () => settings.MigrateToEvents(root)); }   // what this computer hid or saved before it followed the owner becomes events, once (#wi246)
        catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Writing the hidden items and arrangements of {Project} as events failed", ProjectName(root)); }
    }

    /// <summary>Makes sure git does not ignore the project's events.log files (GitHistory is pointed at <paramref name="root"/>); says so once when it had to add an exception.</summary>
    private void TrackWorklog(string root)
    {
        if (WriterLock.Refused(root)) return;   // decision 3: the owner of the board does it
        if (WorklogTracking.Ensure(root) is string line) AddNotice(line);
    }

    private int guidesQueued;   // 1 while a guides check waits for the pool: a settings change meanwhile is seen by that check

    /// <summary>
    /// A settings change: whether the plans or attachments folder moved is checked on the pool, in <see cref="OpenLater"/>'s queue (#wi247 1.44: the caller, usually the window, read every open project's
    /// config.yaml here and, when a folder moved, rewrote every guide). The pages hear the settings' own <see cref="SettingsStore.Changed"/> at once and <see cref="Changed"/> when the guides land.
    /// </summary>
    private void OnSettingsChanged() => QueueGuidesCheck();

    /// <summary>The guides check on the pool, once while one waits.</summary>
    private void QueueGuidesCheck()
    {
        if (Interlocked.Exchange(ref guidesQueued, 1) == 1) return;
        Later("guides", () =>
        {
            Volatile.Write(ref guidesQueued, 0);   // before reading: a change from now on queues another check
            if (RefreshGuides()) RaiseChanged();
        });
    }

    /// <summary>
    /// The guide carries the plans folder, so moving it rewrites the guide of the project it moved in (and says so). Other settings changes are ignored. True when a folder had moved. Runs on the pool,
    /// under <see cref="guidesGate"/> (one at a time); each configured project's folders are read once per check.
    /// </summary>
    internal bool RefreshGuides()
    {
        lock (guidesGate)
        {
            List<(string Root, (string Plans, string Attachments) Folders)> moved = [];
            foreach (string root in OpenSpecStoreApi.OpenRoots)
                if (plansSeen.TryGetValue(Path.GetFullPath(root), out (string Plans, string Attachments) seen))
                    try { if (Folders(root) is var now && now != seen) moved.Add((root, now)); }
                    catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Reading the folders of {Project} failed", ProjectName(root)); }   // a pool thread must not throw; the next change looks again
            foreach ((string root, (string Plans, string Attachments) folders) in moved)
                try { ConfigureProject(root, folders); }
                catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Bringing the guide of {Project} up to date failed", ProjectName(root)); }   // a pool thread must not throw; the next change looks again
            if (moved.Count == 0) return false;
            if (TakeGuideNotice() is string notice) Say(notice);
            return true;
        }
    }

    /// <summary>A separate window's dialogs and toasts join the main window's: a notice of the workspace (not of one action) is shown in every window until the returned handle is disposed (the window closed).</summary>
    public IDisposable AttachWindow(UiService window)
    {
        lock (windows) windows.Add(window);
        return new Detach(() => { lock (windows) windows.Remove(window); });
    }

    /// <summary>Tells the user something that concerns the whole workspace (a duplicate number renumbered, a guide rewritten) in every open window. An action's own result is a toast of the window that did it.</summary>
    public void Say(string text, ToastKind kind = ToastKind.Info)
    {
        UiService[] all;
        lock (windows) all = [.. windows];
        if (ItemsCache.InWriter)   // a board writer's command (a repair, a merge resolved): the toast's window dispatch is posted, the writer never waits for a draw (#wi254 2.18)
        {
            _ = Task.Run(() =>
            {
                try { foreach (UiService window in all) window.Toast(text, kind); }
                catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Showing a toast from a board writer's command failed"); }
            });
            return;
        }
        foreach (UiService window in all) window.Toast(text, kind);
    }

    private sealed class Detach(Action undo) : IDisposable
    {
        private Action? undo = undo;
        public void Dispose() => Interlocked.Exchange(ref undo, null)?.Invoke();
    }

    /// <summary>Raised on any change; components re-read through the module Apis and re-render.</summary>
    public event Action? Changed;

    /// <summary>The active repository: the one pages read and write, and the side menu names.</summary>
    public string? Root => OpenSpecStoreApi.RepoRoot;

    private string? viewRoot;

    /// <summary>
    /// The project whose saved view (<see cref="SettingsStore.Board"/>) the board and the side menu show and change. It is the project the user switched to by its tab;
    /// opening a card or adding an item in another project makes that one the active <see cref="Root"/> (its page reads it) but does not swap the arrangement the user made
    /// on the board. Unlike <see cref="Root"/> it does not move while another project is read in passing (<see cref="In{T}"/>).
    /// </summary>
    public string? ViewRoot => viewRoot is string v && OpenRepos.Any(r => SettingsStore.Key(r) == SettingsStore.Key(v)) ? viewRoot : Root;

    /// <summary>The repositories open as tabs that exist on disk, in display order: what the board and list show together.</summary>
    public IReadOnlyList<string> Projects
    {
        get
        {
            IReadOnlyList<string> open = OpenSpecStoreApi.OpenRoots;
            return OpenRepos.Where(r => open.Any(o => SettingsStore.Key(o) == SettingsStore.Key(r))).ToList();
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> worktreeHints = new();   // base project's key -> the worktree the owner opened it through (this session only)

    /// <summary>
    /// The name of the git worktree the owner opened this project through, for the tab's small "(worktree X)" hint; null when it was opened by its own path (or was already open).
    /// A worktree opened as a project is the base checkout's board, the same one the tools write (#wi254 C7 follow-up, decision #n971): there is one tab, one writer, one index per repository.
    /// </summary>
    public string? WorktreeHint(string root) => worktreeHints.TryGetValue(SettingsStore.Key(root), out string? tree) ? tree : null;

    /// <summary>The project a path opens: the base checkout's when the path is a linked git worktree of a repository whose base has a board (the worktree is remembered for the tab's hint unless the project is already open), else the path itself.</summary>
    private string BaseOf(string root)
    {
        if (OpenSpecStoreApi.BaseOfWorktree(root) is not { } found) return root;
        string key = SettingsStore.Key(found.Root);
        if (!OpenRepos.Any(r => SettingsStore.Key(r) == key) && !OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == key)) worktreeHints[key] = found.Worktree;
        return found.Root;
    }

    /// <summary>Settings an older version wrote may name a worktree as the last repository or a tab: they become the base checkout's path, once (a base named twice stays one tab).</summary>
    private void MigrateWorktreePaths()
    {
        AppSettings now = settings.Current;
        List<string> tabs = [];
        bool changed = false;
        foreach (string tab in now.OpenRepos ?? [])
        {
            string root = tab;
            if (OpenSpecStoreApi.BaseOfWorktree(tab) is { } found) { worktreeHints[SettingsStore.Key(found.Root)] = found.Worktree; root = found.Root; changed = true; }
            if (tabs.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) changed = true; else tabs.Add(root);
        }
        string? last = now.LastRepo;
        if (last is not null && OpenSpecStoreApi.BaseOfWorktree(last) is { } lastFound) { worktreeHints[SettingsStore.Key(lastFound.Root)] = lastFound.Worktree; last = lastFound.Root; changed = true; }
        if (changed) settings.UpdateSoon(s => s with { OpenRepos = now.OpenRepos is null ? null : tabs, LastRepo = last });
    }

    public (bool Success, string Message) Open(string root)
    {
        root = BaseOf(root);
        if (LoadOf(root) is { Done.IsCompleted: false })   // the start's own load is still reading this project: choosing it only makes it the one shown; the load goes on and tells the pages as it finishes steps
        {
            (bool started, string text) = Register(root);
            if (started) RaiseChanged();
            return (started, text);
        }
        using System.Diagnostics.Activity? call = AppLog.Start("open", ProjectName(root));   // its stop line says how long the window's thread spent here
        bool fresh = !OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root));
        (bool ok, string message) = OpenSpecStoreApi.Open(root, keepOthers: true);
        if (!ok) return (ok, message);
        if (viewRoot is null || !OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(viewRoot))) viewRoot = root;   // the first project, or the one the view was on being gone
        if (message.Length > 0) AddNotice(message);   // openspec/ was just set up here: said together with the guide notice
        Writer(root);   // the project's board writer (decision 6): made when it opens
        ItemsCache.Rescan(Path.GetFullPath(root));   // a project being opened is scanned for duplicate numbers once
        GitHistoryApi.Configure(root, reset: fresh);
        GitHistoryApi.Watch(root);
        WorkItemsApi.ConfigureContributors(() => GitHistoryApi.IsRepository() ? (GitHistoryApi.HeadToken(), GitHistoryApi.AuthorsOfChange) : null, GitHistoryApi.IsPerson);
        WorkItemsApi.ConfigureActor(() => Me);   // the worklog's events say the user did it
        if (settings.Current.LastRepo != OpenSpecStoreApi.RepoRoot) settings.UpdateSoon(s => s with { LastRepo = OpenSpecStoreApi.RepoRoot });   // the file is written on the pool (#wi247 1.43)
        sync?.Attach(root);
        List<string> added = OpenTabs(root);
        KeepTabs();
        ResolveGitNames();   // on the pool: the window never waits for git (#wi247 1.40)
        // A project whose board was never assembled shows as loading (the skeleton) until the pool has read it: the window never runs a first pass (#wi247 1.43).
        List<string> unread = [.. new[] { root }.Concat(Projects).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => In(p, ItemsCache.LastSeen) is null)];
        lock (loads)
            foreach (string project in unread)
                if (!loads.TryGetValue(project, out ProjectLoad? l) || l.Done.IsCompleted) loads[project] = new ProjectLoad();
        OpenLater(root, [root, .. added], unread);
        foreach (string project in new[] { root }.Concat(added)) QueueRepair(project, BoardWriter.RepairDuplicates);   // the duplicate numbers are repaired by the project's writer, queued (#wi254 C4; #wi247 1.42: the window waited for every notes folder here); a renumbering tells the pages again
        Notify();
        return (true, "");
    }

    private readonly object openingGate = new();
    private Task opening = Task.CompletedTask;

    /// <summary>What the <see cref="Open"/> calls so far left for the pool, finished or not: what a test awaits (the app never does).</summary>
    public Task Opened { get { lock (openingGate) return opening; } }

    /// <summary>
    /// The rest of <see cref="Open"/>, on the pool (#wi247 1.43: the window's thread ran git check-ignore, git's unmerged files, the guide and the migration writes and a new project's first pass): the store's first look at
    /// each project not looked at yet, the agent guide, the migration to events and worklog tracking of the projects just opened, a merge left open, and the board, features and config of the projects
    /// never read. Each result lands through <see cref="Changed"/> (a guide or tracking notice is said in every window).
    /// </summary>
    private void OpenLater(string root, IReadOnlyList<string> configure, IReadOnlyList<string> unread)
    {
        List<string> projects = [.. Projects];
        Task work = Task.Run(() =>   // carries the caller's ambient state (a test's module state)
        {
            void Safely(string project, string what, Action step)
            {
                try { Scoped(project, step); }
                catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Opening {Project}: {Step} failed", ProjectName(project), what); }   // a pool thread must not throw; the next change looks again
            }
            try
            {
                using System.Diagnostics.Activity? a = AppLog.Start("open-later", ProjectName(root));
                // The first reconcile of each project, queued in its writer (#wi254 C5: the one way outside edits enter): the store's first look (the stamps the watcher, the timer and the tool calls compare
                // with) and, for a project never read, the board assembled from that same walk. Waited for here, on the pool: the board is in before the pages are told.
                foreach (string project in projects.Concat(unread).Distinct(StringComparer.OrdinalIgnoreCase))
                    Safely(project, "first reconcile", () => Writer(project).Reconcile().Wait(TimeSpan.FromSeconds(30)));
                foreach (string project in unread)
                    Safely(project, "first read", () => { _ = ItemsCache.Current(); _ = BoardConfigCache.Current(); });   // the board's configuration; the board itself the reconcile assembled
                foreach (string project in unread)
                    if (LoadOf(project) is { } l) { l.HeadersIn.TrySetResult(); l.GitIn.TrySetResult(); l.DoneIn.TrySetResult(); }
                if (unread.Count > 0) RaiseChanged();   // the board is in: the pages draw it
                foreach (string project in configure.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
                    Safely(project, "guide and tracking", () => { ConfigureProject(project); TrackWorklog(project); });
                ResolveMerge(root);   // a merge left open before the app started (no MERGE_HEAD: no git)
                if (TakeGuideNotice() is string notice) Say(notice);
                // what the opening wrote (the first reconcile takes the board in) is told now, not a quiet time after Opened ended: a page drawn once the opening is done is not drawn again for it (#wi254 2.20)
                try { BoardWriter.Idle().Wait(TimeSpan.FromSeconds(30)); }   // the commands the opening queued (the duplicate repair, a merge) have run: their writes are in the bursts told below
                catch (AggregateException) { }   // a command's failure is its caller's; the pages are told regardless
                foreach (string project in projects.Concat(unread).Concat(configure).Distinct(StringComparer.OrdinalIgnoreCase)) TellNow(project);
            }
            finally
            {
                foreach (string project in unread)
                    if (LoadOf(project) is { } l) { l.HeadersIn.TrySetResult(); l.GitIn.TrySetResult(); l.DoneIn.TrySetResult(); }   // however it ended, nothing waits for ever
            }
        });
        lock (openingGate) opening = opening.IsCompleted ? work : Task.WhenAll(opening, work);
    }

    /// <summary>Runs <paramref name="work"/> on the pool in <see cref="OpenLater"/>'s queue (<see cref="Opened"/> waits for it too); an error is logged, never thrown on the pool.</summary>
    private void Later(string what, Action work)
    {
        Task task = Task.Run(() =>
        {
            try
            {
                using System.Diagnostics.Activity? a = AppLog.Start(what, level: Microsoft.Extensions.Logging.LogLevel.Debug);
                work();
            }
            catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "{Step} failed on the pool", what); }
        });
        lock (openingGate) opening = opening.IsCompleted ? task : Task.WhenAll(opening, task);
    }

    // ── Starting: the window first, the files after ──

    /// <summary>Where a project's load is: each step that has happened. Created by <see cref="Register"/>, finished by <see cref="LoadAsync"/> (a step that fails still completes: nothing waits for ever).</summary>
    private sealed class ProjectLoad
    {
        public readonly TaskCompletionSource HeadersIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource GitIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource DoneIn = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The board was painted from the saved index at <see cref="Register"/>: pages draw it at once, though the headers are not verified yet (<see cref="Headers"/> still says when they are).</summary>
        public volatile bool Painted;

        public Task Headers => HeadersIn.Task;
        public Task Git => GitIn.Task;
        public Task Done => DoneIn.Task;
    }

    private readonly Dictionary<string, ProjectLoad> loads = new(StringComparer.OrdinalIgnoreCase);

    private ProjectLoad? LoadOf(string root) { lock (loads) return loads.TryGetValue(Path.GetFullPath(root), out ProjectLoad? l) ? l : null; }

    /// <summary>A test seam: called on the loading thread before each step of <see cref="LoadAsync"/> ("headers", "repo", "git", "scan") with the project's root; a test holds the step here until it opens its gate.</summary>
    public Action<string, string>? BeforeLoadStep { get; set; }

    /// <summary>True from <see cref="Register"/> until the project's headers (what the board is drawn from) are in: pages draw a skeleton and read nothing meanwhile. False for a project that is not being loaded.</summary>
    public bool IsLoading(string root) => LoadOf(root) is { } l && !l.Headers.IsCompleted && !l.Painted;

    /// <summary>True while any project's headers are not in yet (a project painted from its saved index has its headers: they are being verified).</summary>
    public bool Loading { get { lock (loads) return loads.Values.Any(l => !l.Headers.IsCompleted && !l.Painted); } }

    /// <summary>False from <see cref="Register"/> until git has been configured and read for the project (the contributor and commit filters say "loading" meanwhile). True for a project that is not being loaded.</summary>
    public bool IsGitReady(string root) => LoadOf(root) is not { } l || l.Git.IsCompleted;

    /// <summary>Waits until the headers of every project being loaded are in, at most <paramref name="limit"/>; false when the limit passed first. What an agent's call waits on, so it never answers from an empty board.</summary>
    public async Task<bool> WaitLoaded(TimeSpan limit)
    {
        Task all;
        lock (loads) all = Task.WhenAll(loads.Values.Select(l => l.Headers));
        try { await all.WaitAsync(limit).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    /// <summary>Waits until every step of every load has finished (git, the duplicate scan, worklog tracking too), at most <paramref name="limit"/>.</summary>
    public async Task<bool> WaitSettled(TimeSpan limit)
    {
        Task all;
        lock (loads) all = Task.WhenAll(loads.Values.Select(l => l.Done));
        try { await all.WaitAsync(limit).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    /// <summary>
    /// The cheap half of opening a repository, for the app's start: the project is open (<see cref="Projects"/>, <see cref="ViewRoot"/>, the last repository and the tabs are right at once), and it counts as loading,
    /// but not one change folder, git or note is read. <see cref="LoadAsync"/> reads them. <see cref="Open"/> does both in one call.
    /// </summary>
    public (bool Success, string Message) Register(string root)
    {
        MigrateWorktreePaths();
        root = BaseOf(root);
        bool fresh = !OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root));
        (bool ok, string message) = OpenSpecStoreApi.Open(root, keepOthers: true);
        if (!ok) return (ok, message);
        if (viewRoot is null || !OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(viewRoot))) viewRoot = root;
        if (message.Length > 0) AddNotice(message);
        GitHistoryApi.Configure(root, reset: fresh);   // what git will say is read later; this only makes the project known to it
        WorkItemsApi.ConfigureActor(() => Me);
        if (settings.Current.LastRepo != OpenSpecStoreApi.RepoRoot) settings.UpdateSoon(s => s with { LastRepo = OpenSpecStoreApi.RepoRoot });   // the file is written on the pool: the start's window never waits for it (#wi247 1.44)
        foreach (string tab in OpenRepos.Where(t => !OpenSpecStoreApi.OpenRoots.Any(o => SettingsStore.Key(o) == SettingsStore.Key(t))))
            if (OpenSpecStoreApi.Open(tab, keepOthers: true).Success) GitHistoryApi.Configure(tab);
        foreach (string project in OpenSpecStoreApi.OpenRoots) Writer(project);
        OpenSpecStoreApi.Use(root);
        GitHistoryApi.Configure(root);
        KeepTabs();
        ResolveGitNames();   // on the pool: the window never waits for git (#wi247 1.40)
        lock (loads)
            foreach (string project in new[] { root }.Concat(Projects))
                if (!loads.TryGetValue(Path.GetFullPath(project), out ProjectLoad? l) || l.Done.IsCompleted) loads[Path.GetFullPath(project)] = new ProjectLoad();
        if (PaintFromIndex(root)) RaiseChanged();
        return (true, "");
    }

    /// <summary>
    /// Paints every open project that has a saved index (<see cref="ItemsCache.TryLoadIndex"/>): its board is what it was at the last save, read from one file, with no change folder listed or opened. The load that follows
    /// (<see cref="LoadAsync"/>) verifies it against the disk. True when any project was painted.
    /// </summary>
    private bool PaintFromIndex(string root)
    {
        bool any = false;
        foreach (string project in new[] { root }.Concat(Projects).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (LoadOf(project) is not { } load || load.Painted) continue;
            bool painted = false;
            try { Scoped(project, () => painted = ItemsCache.TryLoadIndex(project)); }
            catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Painting {Project} from its saved index failed; it is read as usual", ProjectName(project)); }   // the index is a cache: never a reason not to start
            if (!painted) continue;
            load.Painted = true;
            AppLog.Mark($"index-painted {ProjectName(project)}");
            any = true;
        }
        return any;
    }

    private static string ProjectName(string project) => Path.GetFileName(project.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    /// <summary>Saves the index of every open project that read or changed anything since its last save: what the app calls when it closes, so the next start paints from it. A repository only painted and never verified is left as it is.</summary>
    public void SaveIndexes()
    {
        foreach (string project in OpenSpecStoreApi.OpenRoots)
            try { Scoped(project, () => ItemsCache.SaveIndex(project)); }
            catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Saving the index of {Project} failed", ProjectName(project)); }   // a cache: the next start reads the repository as usual
    }

    /// <summary>"Rebuild index", the safety valve: drops the saved index of the project, reads every change folder again, saves a fresh index and tells the pages.</summary>
    public void RebuildIndex(string root)
    {
        In(root, () => ItemsCache.RebuildIndex(root));
        RaiseChanged();
    }

    /// <summary>
    /// The other half, on the thread pool: for every open project in turn, its headers (the items and features the board is drawn from), then the rest of what the project needs (notes folder, agent guide,
    /// sync), then git (configured, watched, read), then worklog tracking and the duplicate-number scan. Each step ends with <see cref="Changed"/> so the pages draw what arrived, and with an
    /// <see cref="AppLog.Mark"/>. A step that fails is told in a toast and the load goes on.
    /// </summary>
    public Task LoadAsync(string root) => Task.Run(() => LoadCore(root));

    private void LoadCore(string root)
    {
        List<string> projects = [.. new[] { Path.GetFullPath(root) }.Concat(Projects.Select(Path.GetFullPath)).Distinct(StringComparer.OrdinalIgnoreCase)];
        string Name(string p) => Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        void Told()
        {
            if (TakeGuideNotice() is string notice) Say(notice);
            RaiseChanged();
        }
        void Step(string step, string? mark, Action<string> work, Action<ProjectLoad>? finished = null, bool changed = true)
        {
            foreach (string p in projects)
            {
                BeforeLoadStep?.Invoke(step, p);
                try { Scoped(p, () => work(p)); }
                catch (Exception e)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Loading {Step} of {Project} failed", step, Name(p));
                    Say($"Couldn't read {Name(p)} just now ({e.Message}); it refreshes on the next change.", ToastKind.Warning);
                }
                if (mark is not null) AppLog.Mark($"{mark} {Name(p)}");
                if (LoadOf(p) is { } l) finished?.Invoke(l);
                if (changed) Told();
            }
        }
        try
        {
            using System.Diagnostics.Activity? load = AppLog.Start("load", Name(root));
            // The start's reconcile, a command of each project's writer (#wi254 C5): the store's first look (the stamps the watcher, the timer and the tool calls compare with), a board painted from the
            // saved index checked against that one walk (only a changed folder is read), and the merges, archives and folds a crash left half-done completed. The board's configuration (features, lanes,
            // statuses, status log) is read here too, so the first board draw has it and the window never reads it (#wi247 1.45).
            Step("headers", "headers-read", p => { Writer(p).Reconcile().Wait(TimeSpan.FromSeconds(60)); _ = ItemsCache.Current(); _ = BoardConfigCache.Current(); }, l => l.HeadersIn.TrySetResult());
            Step("repo", "repo-loaded", p => { ConfigureProject(p); sync?.Attach(p); });
            WorkItemsApi.ConfigureContributors(() => GitHistoryApi.IsRepository() ? (GitHistoryApi.HeadToken(), GitHistoryApi.AuthorsOfChange) : null, GitHistoryApi.IsPerson);   // every item takes its commit authors again, from here
            Step("git", "git-ready", p =>
            {
                GitHistoryApi.Watch(p);
                ResolveMerge(p);   // a merge left open before the app started
                _ = GitHistoryApi.IsRepository();
                _ = ItemsCache.Current();   // the items with their authors
                _ = GitCache.Uncommitted();   // what the first board draw and the commit filter ask
                _ = GitCache.Recent(30);
            }, l => l.GitIn.TrySetResult());
            Step("scan", null, p => { TrackWorklog(p); ItemsCache.Rescan(p); }, null, changed: false);
            // the duplicate numbers are repaired, once, for every project: queued on each project's writer (#wi254 C4), and waited for here on the pool so the index saved below has the final numbers
            Task[] repairs = [.. projects.Select(p => (Task)Writer(p).Repair(BoardWriter.RepairDuplicates))];
            try { Task.WaitAll(repairs, TimeSpan.FromSeconds(30)); }
            catch (AggregateException e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "The start's duplicate repair failed; the next outside change repairs"); }
            Notify();
            foreach (string p in projects)   // every step is done, the numbers are final: what the load read is saved for the next start (not in the middle of it, and before scan-done, which a script or a kill may act on)
                try { Scoped(p, () => ItemsCache.SaveIndex(p)); }
                catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Saving the index of {Project} failed", Name(p)); }
            foreach (string p in projects)
            {
                AppLog.Mark($"scan-done {Name(p)}");
                if (LoadOf(p) is { } l) l.DoneIn.TrySetResult();
            }
            Told();
            _ = Task.Delay(TimeSpan.FromSeconds(3)).ContinueWith(_ => Caches.TrimMemory("the start's load"), TaskScheduler.Default);   // the load's listings leave the heap fragmented (#wi254 2.18); once what it told has landed (2.19)
        }
        finally
        {
            lock (loads) foreach (ProjectLoad l in loads.Values) { l.HeadersIn.TrySetResult(); l.GitIn.TrySetResult(); l.DoneIn.TrySetResult(); }   // however it ended, nothing waits for ever
        }
    }

    /// <summary>Runs <paramref name="work"/> with the store and git reading the project of the call, whatever tab the window is on.</summary>
    private static void Scoped(string root, Action work)
    {
        using (OpenSpecStoreApi.InRepo(root))
        using (GitHistoryApi.InRepo(root))
            work();
    }

    /// <summary>Makes an open project the active one and the one whose arrangement the board shows, keeping the tabs in their order ("Make it the active project").</summary>
    public (bool Success, string Message) Switch(string root)
    {
        string? viewBefore = viewRoot;
        viewRoot = root;
        (bool ok, string message) = Open(root);
        if (!ok) viewRoot = viewBefore;
        return (ok, message);
    }

    /// <summary>The other tabs open in the store too (the board shows them all); one whose folder is gone is skipped. Returns the tabs it opened: their guide and worklog tracking follow on the pool (<see cref="OpenLater"/>).</summary>
    private List<string> OpenTabs(string active)
    {
        List<string> added = [];
        foreach (string tab in OpenRepos.Where(t => !OpenSpecStoreApi.OpenRoots.Any(o => SettingsStore.Key(o) == SettingsStore.Key(t))))
            if (OpenSpecStoreApi.Open(tab, keepOthers: true).Success) { GitHistoryApi.Configure(tab); GitHistoryApi.Watch(tab); sync?.Attach(tab); Writer(tab); added.Add(tab); }
        OpenSpecStoreApi.Use(active);
        GitHistoryApi.Configure(active);
        return added;
    }

    /// <summary>Closes what is neither a tab nor the active repository.</summary>
    private void KeepTabs()
    {
        List<string> keep = [.. OpenRepos, .. Root is string r ? [r] : Array.Empty<string>()];
        OpenSpecStoreApi.Keep(keep);
        GitHistoryApi.Keep(keep);
        sync?.Prune(keep);
        lock (writerRoots)
            foreach (string closed in writerRoots.Where(w => !keep.Any(k => SettingsStore.Key(k) == SettingsStore.Key(w))).ToList())
            {
                writerRoots.Remove(closed);
                BoardWriter.Close(closed);   // a project closed with its tab: its writer goes (what it has queued still runs)
                WriterLock.Release(closed);  // and its writer lock: another instance may take the board (decision 3)
            }
    }

    private readonly HashSet<string> writerRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Decision 3 (#wi254): the banner of a project another Repo Tasks instance owns ("… owns this board; opened read-only", naming it), or null while this app may write it.</summary>
    public string? ReadOnly(string root) => WriterLock.Banner(root);

    /// <summary>
    /// The board writer of a project (plan single-writer-index §3.1, #wi254 C3): every page writes through it, <c>await Workspace.Writer(root).Do(...)</c>, one command at a time per project, off the
    /// window's thread; projects write in parallel. Made when the project opens (or here, the first time), closed with its tab.
    /// </summary>
    public BoardWriter Writer(string root)
    {
        string full = Path.GetFullPath(root);
        bool opened;
        lock (writerRoots) opened = writerRoots.Add(full);
        if (opened) TakeWriterLock(full);
        return BoardWriter.For(root);
    }

    /// <summary>
    /// Decision 3 (#wi254, #n973): a project that opens takes its board's writer lock (<see cref="WriterLock"/>), held until its tab closes or the app exits. Another app instance holding it opens
    /// the project read-only: said in every window (and the banner, <see cref="ReadOnly"/>), every write refused naming the holder, the reconcile going on; the 5 s timer tries again.
    /// </summary>
    private void TakeWriterLock(string root)
    {
        if (WriterLock.Take(root)) return;
        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), "{Project} opened read-only: {Banner}", ProjectName(root), WriterLock.Banner(root));
        Say($"{ProjectName(root)}: {WriterLock.Banner(root)}.", ToastKind.Warning);
        RaiseChanged();
    }

    /// <summary>The 5 s timer's look at the boards opened read-only: one whose lock the other instance let go of is this app's to write again (said, reconciled, its guide brought up to date).</summary>
    private void RetryWriterLocks()
    {
        List<string> mine;
        lock (writerRoots) mine = [.. writerRoots];
        if (!mine.Any(WriterLock.Refused)) return;
        foreach (string root in WriterLock.Retry().Where(r => mine.Contains(r, StringComparer.OrdinalIgnoreCase)))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(AppLog.For<Workspace>(), "{Project}: took the writer lock; writes are on", ProjectName(root));
            Say($"{ProjectName(root)}: the other Repo Tasks instance let go of this board; it can be changed here again.", ToastKind.Success);
            QueueReconcile(root, null);   // the first reconcile as the holder: it completes what the other left half-done
            Later("configure", () => Scoped(root, () => { ConfigureProject(root); TrackWorklog(root); if (TakeGuideNotice() is string notice) Say(notice); }));
            RaiseChanged();
        }
    }


    /// <summary>Reads or writes another open repository. The repository is the one of this call only (a scope), so the active one never moves: the watcher's timer, a sync pass and the page being drawn each read their own.</summary>
    public T In<T>(string root, Func<T> work)
    {
        string? active = Root;
        if (active is not null && SettingsStore.Key(active) == SettingsStore.Key(root)) return work();
        if (!OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) throw new InvalidOperationException($"{root} is not open");
        using (OpenSpecStoreApi.InRepo(root))
        using (GitHistoryApi.InRepo(root))
            return work();
    }

    /// <summary>The scope of one window that keeps to its own project (a separate window): everything read or written from here until it is disposed is that project's, whatever tab the main window switched to. Null when the project is not open.</summary>
    public IDisposable? Scope(string root)
    {
        if (!OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) return null;
        IDisposable store = OpenSpecStoreApi.InRepo(root), git = GitHistoryApi.InRepo(root);
        return new Detach(() => { git.Dispose(); store.Dispose(); });
    }

    public void In(string root, Action work) => In(root, () => { work(); return 0; });

    /// <summary>Repositories open as tabs; falls back to just the active one once settings have any value at all.</summary>
    public IReadOnlyList<string> OpenRepos =>
        settings.Current.OpenRepos is { Count: > 0 } list ? list : (Root is string r ? [r] : []);

    /// <summary>Opens a repository as a new tab (or switches to it if already open) and makes it active.</summary>
    public (bool Success, string Message) OpenTab(string root)
    {
        root = BaseOf(root);   // a worktree's path is its base checkout's tab: switched to when open, else added once
        List<string> before = OpenRepos.ToList();   // snapshot before Open() switches Root, which OpenRepos falls back on
        string? viewBefore = viewRoot;
        bool alreadyOpen = before.Any(p => SettingsStore.Key(p) == SettingsStore.Key(root));
        if (alreadyOpen) viewRoot = root;   // choosing a project's tab is choosing its view (set first, so the board that settings.Update tells reads the right project's); adding a project leaves the user's arrangement where it is
        settings.UpdateSoon(s => s with { OpenRepos = [.. before.Where(p => SettingsStore.Key(p) != SettingsStore.Key(root)), root] });   // first, so Open keeps every tab; the file is written on the pool (#wi247 1.43)
        (bool ok, string message) = Open(root);
        if (!ok) { viewRoot = viewBefore; settings.UpdateSoon(s => s with { OpenRepos = before }); }
        return (ok, message);
    }

    /// <summary>
    /// Moves the given tabs one place up (dir -1) or down (+1), each past the next tab that is not moving, as the arrow keys move
    /// selected cards; a scattered selection closes up as it goes. False when nothing could move.
    /// </summary>
    public bool MoveTabs(IReadOnlyCollection<string> roots, int dir)
    {
        List<string> tabs = OpenRepos.ToList();
        bool Moving(int i) => roots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(tabs[i]));
        bool moved = false;
        IEnumerable<int> order = dir < 0 ? Enumerable.Range(1, Math.Max(0, tabs.Count - 1)) : Enumerable.Range(0, Math.Max(0, tabs.Count - 1)).Reverse();
        foreach (int i in order)
        {
            int j = i + Math.Sign(dir);
            if (Moving(i) && !Moving(j)) { (tabs[i], tabs[j]) = (tabs[j], tabs[i]); moved = true; }
        }
        if (moved) settings.Update(s => s with { OpenRepos = tabs });
        return moved;
    }

    /// <summary>Closes a tab; the last remaining one can't be closed. Switches to another tab if the active one closes.</summary>
    public void CloseTab(string repo)
    {
        if (OpenRepos.Count <= 1) return;
        worktreeHints.TryRemove(SettingsStore.Key(repo), out _);
        List<string> remaining = OpenRepos.Where(p => SettingsStore.Key(p) != SettingsStore.Key(repo)).ToList();
        if (viewRoot is string v && SettingsStore.Key(v) == SettingsStore.Key(repo)) viewRoot = null;   // Open below (or the fallback to Root) picks the next
        settings.Update(s => s with { OpenRepos = remaining });
        if (Root is string r && SettingsStore.Key(r) == SettingsStore.Key(repo)) Open(remaining[^1]);
        else KeepTabs();
        Notify();
    }

    /// <summary>
    /// Who the app writes as: the name in Settings, else git user.name, else the OS user. git's name is asked on the pool when a project opens or its git config moves (<see cref="ResolveGitName"/>)
    /// and kept: this only reads what was kept, so no thread (the window's above all) waits for a git process. Until git has answered, the OS user stands in.
    /// </summary>
    public string Me => settings.Current.Name ?? GitNameOf(OpenSpecStoreApi.RepoRoot) ?? Environment.UserName;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> gitNames = new(StringComparer.OrdinalIgnoreCase);   // project key -> git's user.name there (null = none)
    private readonly HashSet<string> nameAsked = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> configSeen = new(StringComparer.OrdinalIgnoreCase);   // project key -> git's config stamp when its user.name was last asked
    private readonly object nameGate = new();
    private Task nameResolved = Task.CompletedTask;

    /// <summary>The lookups of git's user.name started so far, finished or not: what a test awaits before it reads <see cref="Me"/> (the app never does).</summary>
    public Task NameResolved { get { lock (nameGate) return nameResolved; } }

    private string? GitNameOf(string? root) => root is not null && gitNames.TryGetValue(SettingsStore.Key(root), out string? name) ? name : null;

    /// <summary>Asks git for user.name of a project on the pool, once (again when <paramref name="again"/>: git's config moved) and keeps the answer for <see cref="Me"/>.</summary>
    private void ResolveGitName(string root, bool again = false)
    {
        string key = SettingsStore.Key(root);
        lock (nameGate)
        {
            if (!nameAsked.Add(key) && !again) return;
            Task lookup = Task.Run(() =>   // carries the caller's ambient state (a test's module state)
            {
                try
                {
                    using (OpenSpecStoreApi.InRepo(root))
                    using (GitHistoryApi.InRepo(root))
                    {
                        configSeen[key] = GitHistoryApi.ConfigStamp();   // before asking: a change after it shows as a change next time
                        gitNames[key] = GitHistoryApi.UserName();
                    }
                }
                catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Asking git for user.name in {Project} failed", Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))); }
            });
            nameResolved = nameResolved.IsCompleted ? lookup : Task.WhenAll(nameResolved, lookup);
        }
    }

    private void ResolveGitNames()
    {
        foreach (string root in OpenSpecStoreApi.OpenRoots) ResolveGitName(root);
    }

    /// <summary>Feature path to name in the project in scope, from the board configuration's snapshot (<see cref="BoardConfigCache"/>): no file on the window's thread, one dictionary per read of the files (#wi247 1.43).</summary>
    public IReadOnlyDictionary<string, string> FeatureNames => BoardConfigCache.Snapshot().FeatureNames;

    /// <summary>The commands the board writers have queued so far, the repairs among them, finished or not: what a test awaits (the app never does).</summary>
    public Task Resolved => BoardWriter.Idle();

    /// <summary>
    /// Waits for the commands the board writers have queued or are running to write (not for the refresh that follows each), up to <paramref name="limit"/> (on <paramref name="time"/>, the system clock by default);
    /// false when the limit passed first. The app calls it when the last window closes, so a status or tick asked just before closing is written. A command is never cancelled.
    /// </summary>
    public async Task<bool> DrainAsync(TimeSpan limit, TimeProvider? time = null)
    {
        Task all = BoardWriter.Idle();
        try { await all.WaitAsync(limit, time ?? TimeProvider.System).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
        catch (Exception) { return true; }   // a command that failed reached its own caller; it is not left waiting
    }

    /// <summary>
    /// Any change (an edit here, a file from outside, a folder copied in) tells the pages at once and the sync. It repairs nothing and writes nothing (#wi254 C4): numbers used twice are
    /// repaired by a command of the project's board writer, queued only when the store's verification found the board's shape changed from outside (<see cref="OnOutsideChange"/>), when a
    /// read found notes to settle, when a project opens, after the sync's apply wrote an item's file or a merge was resolved, and by an agent's reconcile.
    /// </summary>
    public void Notify()
    {
        sync?.BoardChanged();   // the one place the board's content is reported changing: connected projects sync two quiet minutes after
        RaiseChanged();
    }

    /// <summary>
    /// Queues a repair command (<see cref="BoardWriter.RepairDuplicates"/>, <see cref="BoardWriter.SettleNotes"/>) on an open project's writer, once while one waits (<see cref="BoardWriter.Repair"/>).
    /// Nothing waits for it: the window's thread, a read, the watcher's timer only queue. A repository the app has not open is not repaired here (an agent's reconcile repairs it).
    /// </summary>
    internal void QueueRepair(string root, string command)
    {
        if (!OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) return;
        if (command == BoardWriter.AdoptEdits) { _ = sync?.AdoptEdits(root); return; }   // #wi254 C6: the sync keeps what the events said last, and queues the adoption on this writer
        _ = Writer(root).Repair(command);
    }

    /// <summary>The adoption of hand edits in these change folders of an open project, queued by the sync on the project's writer (#wi254 C6, 2.12: only the folders the reconcile found changed).</summary>
    private void QueueAdopt(string root, IReadOnlyCollection<string> folders)
    {
        if (!OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) return;
        _ = sync?.AdoptEdits(root, folders);
    }

    /// <summary>
    /// The board sync's writes as quiet commands of the project's writer (#wi254 C6): the pass's apply, the replay, the adoption, the marker repair and what it records run in the queue with
    /// every other write. A project that is not open is refused as <see cref="In{T}"/> refuses it.
    /// </summary>
    private async Task InSyncWriter(string root, string name, Action work)
    {
        if (!OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) throw new InvalidOperationException($"{root} is not open");
        CommandResult done = await Writer(root).Do(new BoardCommand(name, () => { work(); return (true, ""); }, Quiet: true)).ConfigureAwait(false);
        if (!done.Success && WriterLock.Refusal(root) is string refused) throw new InvalidOperationException(refused);   // decision 3: the sync's pass fails as for a closed project, nothing is recorded as applied
    }

    /// <summary>
    /// Queues a Reconcile command (<see cref="BoardWriter.Reconcile"/>) on an open project's writer: of <paramref name="paths"/>' folders, or of everything (null). What every trigger of the reconcile
    /// loop asks (#wi254 C5): the watcher's quiet time, its error, the timer, a git change (the sync's writes are writer commands since C6 and need none). Nothing waits for it. A project that
    /// is not open is not reconciled here.
    /// </summary>
    internal void QueueReconcile(string root, IReadOnlyCollection<string>? paths)
    {
        if (!OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) return;
        _ = Writer(root).Reconcile(paths);
    }

    /// <summary>
    /// The store's verification found an outside change (the watcher's signal, the focused-window timer, a tool call's reconcile): the pages are told; a project whose board changed shape (a file
    /// added or removed, an item's .openspec.yaml or a note changed: a folder copied in, a pull) gets the duplicate repair queued, and the guides check follows on the pool (config.yaml may have moved a folder).
    /// </summary>
    private void OnOutsideChange()
    {
        Notify();
        foreach (string project in OpenSpecStoreApi.OpenRoots)
        {
            long shape;
            try { shape = In(project, () => OpenSpecStoreApi.ShapeVersion); }
            catch (InvalidOperationException) { continue; }   // closed meanwhile
            string key = SettingsStore.Key(project);
            long seen = shapesSeen.GetOrAdd(key, 0);
            if (shape != seen && shapesSeen.TryUpdate(key, shape, seen)) QueueRepair(project, BoardWriter.RepairDuplicates);   // two looks in one burst: the writer joins them into one command
        }
        QueueGuidesCheck();
    }

    /// <summary>
    /// The sync wrote board files or settings: the pages read again. Its board writes are commands of the project's writer (#wi254 C6), which took their stamps as the app's own, patched the
    /// index and told the pages and the sync already: no reconcile is needed for them.
    /// </summary>
    private void OnSyncTouched() => RaiseChanged();

    /// <summary>A repair renumbered: said in every window, as the scan said it.</summary>
    private void OnRepaired(string root, DuplicateRepairs repaired)
    {
        foreach (RenumberedItem item in repaired.Items)
            Say($"#wi{item.OldId} was used twice: {item.Folder} is now #wi{item.NewId}", ToastKind.Warning);
        foreach (RenumberedNote note in repaired.Notes)
            Say($"#n{note.OldId} was used twice: {Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(note.Path)))} has a note that is now #n{note.NewId}", ToastKind.Warning);
    }

    /// <summary>
    /// "Show all hidden" as one action: the settings give back every hidden item, column and project and reset the filters (<see cref="SettingsStore.ShowAllHidden"/>), and an x-rtm.hidden an older
    /// version wrote, on an item with no resolution note, is cleared (the one write the app makes for it, as the eye did). An item an agent's resolution hid stays hidden: it is board state.
    /// The notes (which item a resolution hid) are read and the flags cleared on the pool, after the settings show everything (#wi247 1.41: the window's thread read every notes folder here).
    /// </summary>
    public async Task ShowAllHidden()
    {
        List<string> roots = [.. Projects];
        settings.ShowAllHidden(roots, ViewRoot);
        Notify();
        foreach ((bool ok, string message) in await Task.WhenAll(roots.Select(root => Writer(root).Do("ShowAllHidden", () =>
        {
            IReadOnlyDictionary<int, string> resolutions = TaskManager.Components.Pages.BoardModel.Resolutions(NotesCache.Get().Notes);
            foreach (WorkItems.PublicDTOs.WorkItem item in ItemsCache.Current().Items.Where(i => i.Hidden && !resolutions.ContainsKey(i.Id))) WorkItemsApi.Unhide(item.Id);
            return (true, "");
        }))))
            if (!ok) Say(message, ToastKind.Warning);
    }

    /// <summary>A cache's pass found something new (<see cref="Caches.LandedIn"/>) in a project open here: the pages read again (from the pool when raised on a board writer's thread, see <see cref="RaiseChanged"/>).</summary>
    private void OnCacheLanded(string root) { if (Holds(root)) RaiseChanged(); }

    /// <summary>A board writer's command wrote (<see cref="Caches.Written"/>) in a project open here: the pages after the quiet time (<see cref="NotifyWritten(string)"/>).</summary>
    private void OnWritten(string root) { if (Holds(root)) NotifyWritten(root); }

    /// <summary>
    /// Whether news of <paramref name="root"/> concerns this workspace's pages: a project it has open (a tab or the active one), or no repository at all. A repository an agent's call or a tool reached
    /// in passing (a guest of the store, never a tab) has its own writer and caches, and its writes and landings drew every page again for nothing (#wi254 2.20).
    /// </summary>
    private static bool Holds(string root) =>
        root.Length == 0 || OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root));

    private int changedPosted;

    /// <summary>
    /// Tells the pages (<see cref="Changed"/>). On a board writer's thread it is posted to the pool, once while one is waiting, and the writer goes on (#wi254 2.18): a page's handler dispatches to
    /// its window, and Photino's dispatch (<c>InvokeAsync</c>) blocks its caller until the window's thread is free, so a window busy drawing a 50x board held every command that told it something.
    /// </summary>
    private void RaiseChanged()
    {
        if (!ItemsCache.InWriter) { Changed?.Invoke(); return; }
        if (Interlocked.Exchange(ref changedPosted, 1) == 1) return;   // one already waits for the pool: it reads what this one would
        _ = Task.Run(() =>
        {
            Volatile.Write(ref changedPosted, 0);   // before telling: news from now on posts again
            try { Changed?.Invoke(); }
            catch (Exception e) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(AppLog.For<Workspace>(), e, "Telling the pages about a board writer's command failed"); }
        });
    }

    /// <summary>
    /// A commit, checkout, pull, stash or staging made outside the app (git's HEAD, index or refs moved): pages re-read what git says (dots, last commit, contributors), and the project is reconciled
    /// (#wi254 C5): a checkout or a stash rewrites board files, which a dropped watcher event would otherwise leave unseen until the timer.
    /// </summary>
    private void OnGitChanged()
    {
        if (GitHistoryApi.RepoRoot is string root)   // the watcher runs this in the repository whose git files changed
        {
            QueueReconcile(root, null);
            ResolveMerge(root);
            string stamp = GitHistoryApi.ConfigStamp();   // git's config files (the repository's and the global ones): a new user.name moves them
            if (configSeen.TryGetValue(SettingsStore.Key(root), out string? seen) && seen != stamp) ResolveGitName(root, again: true);   // not on every commit or stage, nor on the uncommitted set's own refresh (#wi247 1.42)
            configSeen[SettingsStore.Key(root)] = stamp;
        }
        RaiseChanged();
    }

    /// <summary>
    /// A merge started outside the app (VS Code, git pull) that left board files unmerged: they are merged and staged here (see <see cref="MergeResolver"/>), with or without a connected storage; the user finishes
    /// the merge. Runs when a project opens and whenever git's files change, and costs nothing while no merge is open.
    /// </summary>
    private void ResolveMerge(string root)
    {
        try
        {
            if (!OpenSpecStoreApi.OpenRoots.Any(r => SettingsStore.Key(r) == SettingsStore.Key(root))) return;
            if (!In(root, GitHistoryApi.MergeOpen)) return;   // no MERGE_HEAD: no merge to look at, and no git process on every commit or stage (#wi247 1.43); one file check, on the caller's thread
            (string plans, string attachments) = Folders(root);
            // #wi254 C6: the merge is resolved by a command of the project's writer, never on git's watcher: queued once while one waits, and nothing here waits for it
            _ = Writer(root).Once(BoardWriter.ResolveMerge, () =>
            {
                MergeResolution result;
                try { result = MergeResolver.Run(root, plans, attachments); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (true, ""); }   // files moving under it: the next change looks again
                if (result.Resolved.Count == 0) return (true, "");
                string shown = string.Join(", ", result.Resolved.Take(3).Select(p => p.Split('/')[^1])) + (result.Resolved.Count > 3 ? "…" : "");
                Say($"Resolved {result.Resolved.Count} board file{(result.Resolved.Count == 1 ? "" : "s")} of the merge in {Path.GetFileName(root)} ({shown}) and staged {(result.Resolved.Count == 1 ? "it" : "them")}: the newer side won what both changed. Finish the merge when you are ready"
                    + (result.Left.Count > 0 ? $"; {result.Left.Count} other file{(result.Left.Count == 1 ? " is" : "s are")} still yours to resolve." : "."));
                QueueRepair(root, BoardWriter.RepairDuplicates);   // both sides of the merge may have made a change with one number: queued after this command
                return (true, "");
            });
        }
        // Runs on git's watcher timer and inside Open: files moving under it are the usual cause of an error and the next change looks again.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>An attachment file was saved or removed by the app: the connected storage's sync follows after the quiet wait, even when no board file changed.</summary>
    public void AttachmentsChanged() => sync?.AttachmentsChanged();

    /// <summary>The settings page is about to save another attachments folder (<paramref name="moved"/>: it moved the files itself): the sync service must not follow it as if a pull had changed it.</summary>
    public void AttachmentsFolderChangingHere(string repo, string dir, bool moved) => sync?.AttachmentsFolderChangingHere(repo, dir, moved);

    /// <summary>The project a new work item goes to: the only one, or the one the user picks (null when cancelled).</summary>
    public async Task<string?> PickProject(string title, UiService? on = null)
    {
        IReadOnlyList<string> projects = Projects;
        if (projects.Count <= 1) return Root;
        return await (on ?? ui).Choose(title, "", projects.Select(r => (r, Path.GetFileName(r))).ToList());
    }

    /// <summary>
    /// Creates "New work item" (assigned to me unless <paramref name="who"/> says otherwise) and refreshes every view. The number is handed out by the project's board writer, on the pool:
    /// it waits for the id lock other processes share, which the window's thread must not (#wi247 1.39).
    /// </summary>
    public async Task<(bool Ok, string Message, int Id)> CreateItem(string status = "Backlog", string[]? features = null, string[]? who = null, string? project = null, DateOnly? milestoneOn = null)
    {
        string[] people = who ?? [Me];
        int id = 0;
        if ((project ?? Root) is not string root) return (false, "No project is open.", 0);
        (bool ok, string message) = await Writer(root).Do("CreateNew", () =>
        {
            (bool made, string why, int madeId) = WorkItemsApi.CreateNew(status, features, people);
            id = madeId;
            if (!made || milestoneOn is not DateOnly day) return (made, why);
            // #wi274: a milestone marks one day (a sprint's boundary): due that day, no start, flagged, in the same command as the item's creation
            (bool dated, string datedWhy) = WorkItemsApi.SetDates(madeId, null, day);
            return dated ? WorkItemsApi.SetMilestone(madeId, true) is { Success: true } ? (true, "") : (false, $"#wi{madeId} was created but could not be made a milestone") : (false, $"#wi{madeId} was created but could not be dated: {datedWhy}");
        });
        if (ok) Notify();
        return (ok, message, id);
    }

    private ITimer? verifying;
    private long timerReconciled = long.MinValue;   // the timer's clock (UTC ticks) when it last queued the reconciles

    /// <summary>
    /// Starts the timer of the reconcile loop, for edits the file watcher dropped or reports late (#wi254 C5): every <paramref name="every"/> (5 seconds by default) while <paramref name="focused"/> says a
    /// window has focus, and every <paramref name="unfocused"/> (60 seconds by default) while none has, each open project gets a Reconcile command of everything (one listing, no file read while nothing
    /// changed). A change found tells the pages as the watcher's signal does. Only the app host starts it.
    /// </summary>
    public void StartVerifying(TimeProvider time, Func<bool> focused, TimeSpan? every = null, TimeSpan? unfocused = null)
    {
        verifying?.Dispose();
        TimeSpan period = every ?? TimeSpan.FromSeconds(5), idle = unfocused ?? TimeSpan.FromSeconds(60);
        Interlocked.Exchange(ref timerReconciled, time.GetUtcNow().UtcTicks);
        verifying = time.CreateTimer(_ => ReconcileOpenProjects(time, focused, idle), null, period, period);
    }

    private void ReconcileOpenProjects(TimeProvider time, Func<bool> focused, TimeSpan idle)
    {
        try { RetryWriterLocks(); }   // every 5 s, focused or not (decision 3)
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        long now = time.GetUtcNow().UtcTicks;
        // a timer callback that throws ends the process: a focus check or a closing project is retried at the next tick
        try { if (!focused() && now - Interlocked.Read(ref timerReconciled) < idle.Ticks - TimeSpan.TicksPerMillisecond) return; }   // no window to show a change in: once a minute
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { return; }
        Interlocked.Exchange(ref timerReconciled, now);
        foreach (string project in OpenSpecStoreApi.OpenRoots)
            try { QueueReconcile(project, null); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    public void Dispose()
    {
        DisposeBursts();
        verifying?.Dispose();
        List<string> held;
        lock (writerRoots) held = [.. writerRoots];
        foreach (string root in held) WriterLock.Release(root);   // decision 3: the boards' writer locks go with the workspace
        OpenSpecStoreApi.Changed -= OnOutsideChange;
        if (OpenSpecStoreApi.Reconciler == (Action<string, IReadOnlyCollection<string>?>)QueueReconcile) OpenSpecStoreApi.Reconciler = null;
        Caches.RepairAsked -= QueueRepair;
        Caches.AdoptAsked -= QueueAdopt;
        Caches.Repaired -= OnRepaired;
        GitHistoryApi.Changed -= OnGitChanged;
        Caches.LandedIn -= OnCacheLanded;
        Caches.Written -= OnWritten;
        if (sync is not null) sync.Touched -= OnSyncTouched;
    }
}
