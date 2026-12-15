using Features.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.AppState;

/// <summary>
/// What the board draws from besides its items, per open repository: the features, config.yaml's lanes and statuses and what is wrong with them, and the status events of the board's log (#wi247 1.43).
/// The window's thread reads <see cref="Snapshot"/>: what was read last, with no file. When the store moved since (the app wrote, or something changed outside), it is read again on the pool by
/// <see cref="Current"/>, and <see cref="Caches.Landed"/> is raised when something differs, so the pages read again. A repository never read answers <see cref="Empty"/> and is read on the pool too
/// (#wi247 1.45: its first read, status events included, ran on the window's thread when the side menu asked before opening had read it).
/// </summary>
public static class BoardConfigCache
{
    /// <summary>One repository's board configuration as read at once.</summary>
    /// <param name="ProjectPlansDir">config.yaml's x-rtm.plansDir, tidied; null when it has none (#wi247 1.46: the Settings page draws the folders from here, not from the file).</param>
    /// <param name="ProjectFilesDir">The old one-folder key x-rtm.filesDir, tidied; null when it has none.</param>
    /// <param name="ProjectAttachmentsDir">x-rtm.attachmentsDir, tidied; null when it has none or it is not allowed.</param>
    public sealed record BoardConfig(IReadOnlyList<Feature> Features, IReadOnlyDictionary<string, IReadOnlyList<string>> Lanes, IReadOnlyList<string> Statuses, IReadOnlyList<StatusEvent> StatusEvents, IReadOnlyList<string> Problems,
        string? ProjectPlansDir = null, string? ProjectFilesDir = null, string? ProjectAttachmentsDir = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? ProjectColours = null, SprintSetting? ProjectSprints = null)
    {
        /// <summary>The project's sprints (x-rtm.sprints, #wi274); null when it has none.</summary>
        public SprintSetting? Sprints { get; } = ProjectSprints;

        /// <summary>The project's colour overrides (x-rtm.colours, #wi285): field to value to palette token.</summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Colours { get; } = ProjectColours ?? new Dictionary<string, IReadOnlyDictionary<string, string>>();

        /// <summary>Feature path to name.</summary>
        public IReadOnlyDictionary<string, string> FeatureNames { get; } = Features.ToDictionary(f => f.Path, f => f.Name);
    }

    internal sealed record Held(long Generation, long Version, long Outside, BoardConfig Value);

    internal sealed class State
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, Held> Published = new(StringComparer.OrdinalIgnoreCase);
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, ItemsCache.Updater> Updaters = new(StringComparer.OrdinalIgnoreCase);
        public int Reads;

        /// <summary>The repositories <see cref="Snapshot"/> answered <see cref="Empty"/> for: their first read tells the pages when it lands (a first read nobody waited for, as opening's, redraws nothing).</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> ServedEmpty = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where the read again runs: the thread pool. A test can queue it instead.</summary>
        public Func<Action, Task> Background = work => Task.Run(work);
    }

    /// <summary>How many times the configuration was read (a test counts them).</summary>
    public static int Reads => Volatile.Read(ref Caches.S.Config.Reads);

    /// <summary>What a repository never read answers until its first read lands: no features, lanes, statuses, events or problems.</summary>
    public static readonly BoardConfig Empty = new([], new Dictionary<string, IReadOnlyList<string>>(), [], [], []);   // and no folders: the pages show the defaults until the first read lands

    /// <summary>
    /// The configuration of the repository in scope for the window's thread: what was read last (no file); a moved store version or outside version asks for <see cref="Current"/> on the pool.
    /// A repository never read answers <see cref="Empty"/> and asks for its first read on the pool (<see cref="Caches.Landed"/> follows).
    /// </summary>
    public static BoardConfig Snapshot()
    {
        State s = Caches.S.Config;
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        bool known = s.Published.TryGetValue(root, out Held? held) && held!.Generation == OpenSpecStoreApi.RepoGeneration;
        if (known) { if (held!.Version != OpenSpecStoreApi.Version || held.Outside != OpenSpecStoreApi.OutsideVersion) Schedule(s, root); return held.Value; }
        s.ServedEmpty[root] = 0;
        Schedule(s, root);
        return Empty;
    }

    /// <summary>The configuration of the repository in scope as the files are now (on the pool): published for <see cref="Snapshot"/>; <see cref="Caches.Landed"/> is raised when it differs from what was.</summary>
    public static BoardConfig Current() => Read(Caches.S.Config, tell: true);

    private static BoardConfig Read(State s, bool tell)
    {
        string root = OpenSpecStoreApi.RepoRoot ?? "";
        long generation = OpenSpecStoreApi.RepoGeneration;
        long outside = OpenSpecStoreApi.OutsideVersion;   // before the version and before reading: a change that lands meanwhile shows as a mismatch next time, never as a match
        long version = OpenSpecStoreApi.Version;
        (string? plans, string? files, string? attachments) = root.Length == 0 ? (null, null, null) : SettingsStore.ReadProjectFolders(root);
        BoardConfig read = new(FeaturesCache.Get(), WorkItemsApi.GetLanes(), WorkItemsApi.GetStatuses(), WorkItemsApi.GetStatusEvents(), WorkItemsApi.GetConfigProblems(), plans, files, attachments, WorkItemsApi.GetColours(), WorkItemsApi.GetSprints());
        Interlocked.Increment(ref s.Reads);
        Held? before = s.Published.TryGetValue(root, out Held? h) && h.Generation == generation ? h : null;
        if (before is not null && Same(before.Value, read)) read = before.Value;   // nothing that shows changed: the same instance, so nothing redraws
        s.Published[root] = new Held(generation, version, outside, read);
        bool waited = s.ServedEmpty.TryRemove(root, out _);
        if (tell && (waited || (before is not null && !ReferenceEquals(read, before.Value)))) Caches.RaiseLanded();   // pages that drew the snapshot from before (or the empty one) read again
        return read;
    }

    private static bool Same(BoardConfig a, BoardConfig b) =>
        (ReferenceEquals(a.Features, b.Features) || a.Features.SequenceEqual(b.Features))
        && a.Lanes.Count == b.Lanes.Count && a.Lanes.All(l => b.Lanes.TryGetValue(l.Key, out IReadOnlyList<string>? o) && l.Value.SequenceEqual(o))
        && a.Statuses.SequenceEqual(b.Statuses)
        && (ReferenceEquals(a.StatusEvents, b.StatusEvents) || a.StatusEvents.SequenceEqual(b.StatusEvents))
        && a.Problems.SequenceEqual(b.Problems)
        && a.Colours.Count == b.Colours.Count && a.Colours.All(f => b.Colours.TryGetValue(f.Key, out IReadOnlyDictionary<string, string>? o) && f.Value.Count == o.Count && f.Value.All(c => o.TryGetValue(c.Key, out string? t) && t == c.Value))
        && a.Sprints == b.Sprints
        && a.ProjectPlansDir == b.ProjectPlansDir && a.ProjectFilesDir == b.ProjectFilesDir && a.ProjectAttachmentsDir == b.ProjectAttachmentsDir;

    /// <summary>The override of the project in scope for a value of a colour field (status, label, priority, feature, contributor): its palette token, or null (#wi285). Nothing is read for a window with no project.</summary>
    public static string? ColourOverride(string field, string value) => ColoursOf(field).TryGetValue(value, out string? token) ? token : null;

    /// <summary>The overrides of one colour field in the project in scope, value to palette token; none for a window with no project.</summary>
    public static IReadOnlyDictionary<string, string> ColoursOf(string field) =>
        (OpenSpecStoreApi.RepoRoot ?? "").Length > 0 && Snapshot().Colours.TryGetValue(field, out IReadOnlyDictionary<string, string>? own) ? own : NoColours;

    private static readonly IReadOnlyDictionary<string, string> NoColours = new Dictionary<string, string>();

    /// <summary>Asks for <see cref="Current"/> on the pool, once: a request while it runs makes it run once more after.</summary>
    private static void Schedule(State s, string root)
    {
        ItemsCache.Updater u = s.Updaters.GetOrAdd(root, _ => new ItemsCache.Updater());
        Interlocked.Exchange(ref u.Again, 1);
        if (Interlocked.CompareExchange(ref u.Running, 1, 0) != 0) return;
        _ = s.Background(() => RunUpdates(s, root, u));   // carries the asker's ambient state: its repository scope, a test's caches
    }

    private static void RunUpdates(State s, string root, ItemsCache.Updater u)
    {
        try
        {
            while (Interlocked.Exchange(ref u.Again, 0) == 1) Current();
        }
        catch (Exception e)   // a file held open, a folder moving: the next change asks again; a pool thread must not throw
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(TaskManager.Helpers.AppLog.Logger(nameof(BoardConfigCache)), e, "Reading the board configuration of {Root} in the background failed; the last snapshot stays", root);
        }
        finally
        {
            Volatile.Write(ref u.Running, 0);
        }
        if (Volatile.Read(ref u.Again) == 1 && Interlocked.CompareExchange(ref u.Running, 1, 0) == 0) _ = s.Background(() => RunUpdates(s, root, u));   // asked for between the last read and the end
    }

    /// <summary>Forgets what was read of a repository (all of them without a root): the next read goes to the files.</summary>
    public static void Invalidate(string? root = null)
    {
        State s = Caches.S.Config;
        if (root is null) s.Published.Clear(); else s.Published.TryRemove(root, out _);
    }
}
