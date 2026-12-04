namespace WorkItems;

/// <summary>The module's state: the swappable steps and the counters tests read. It keeps no cache of the board: that lives in the host (see <see cref="WorkItemsModule.Board"/>).</summary>
internal sealed class WorkItemsState
{
    public Func<string, IReadOnlyList<string>, (bool Success, string Message, bool CouldRun)> Archive = Infrastructure.OpenSpecCli.Archive;
    public int GitEpoch;
    public Func<(string Token, Func<string, IReadOnlyList<string>> AuthorsOf)?>? Git;
    public Func<string?>? Actor;
    public Func<string, bool>? IsPerson;
    public Func<PublicDTOs.BoardRead?>? SeenOverride;
    public int FolderParses, DuplicateScans, ReplayVisits, ReplayFolderReads;
}

/// <summary>
/// Process-wide state. Only the archive step is swappable (tests replace the CLI call).
/// The app has one such state; a test runs against its own (<see cref="Isolated"/>), so tests that run at the same time never share a step or a counter.
/// </summary>
internal static class WorkItemsModule
{
    private static readonly WorkItemsState Shared = new();

    /// <summary>A test seam: the state of the code running from where it was set (one per test); null = the process-wide one, which is all the app ever uses.</summary>
    internal static readonly AsyncLocal<WorkItemsState?> Isolated = new();

    private static WorkItemsState S => Isolated.Value ?? Shared;

    /// <summary>Runs <c>openspec archive &lt;folder&gt; --yes</c> with the extra flags; CouldRun is false when the CLI never decided (see OpenSpecCli.Archive).</summary>
    internal static Func<string, IReadOnlyList<string>, (bool Success, string Message, bool CouldRun)> Archive { get => S.Archive; set => S.Archive = value; }

    /// <summary>The host's cached read of the board, and its look at the board without refreshing it (see WorkItemsApi.UseBoard); null = read afresh on every call. Not per test: the reads they point to find the test's own caches.</summary>
    internal static Func<PublicDTOs.BoardRead>? Board;
    internal static Func<PublicDTOs.BoardRead?>? LastSeen { get => S.SeenOverride ?? hostLastSeen; set => hostLastSeen = value; }
    private static Func<PublicDTOs.BoardRead?>? hostLastSeen;

    /// <summary>A test seam: what <see cref="LastSeen"/> answers for the code running from where it was set (one per test), whatever the host installed. The host's own is process-wide, so a test never replaces that: tests running at the same time would read each other's board.</summary>
    internal static Func<PublicDTOs.BoardRead?>? SeenOverride { get => S.SeenOverride; set => S.SeenOverride = value; }

    /// <summary>The host's read of an archived item whole from its head (#wi254 2.16: its index database), when it installed one; null = read its folder.</summary>
    internal static Func<PublicDTOs.WorkItem, PublicDTOs.WorkItem?>? Whole;

    /// <summary>The host's created times of a change folder's notes as its index holds them (see WorkItemsApi.UseNoteTimes); null = every note's head is read.</summary>
    internal static Func<string, IReadOnlyDictionary<string, string?>?>? NoteTimes;

    /// <summary>The host's cached read of an item's description (its proposal's body), when it installed one (see WorkItemsApi.UseDescriptions); null = read the proposal on every call.</summary>
    internal static Func<int, string>? Description;

    /// <summary>The host's cached read of an item's events (see WorkItemsApi.UseEvents); null = read events.log on every call.</summary>
    internal static Func<int, IReadOnlyList<PublicDTOs.WorkItemEvent>>? Events;

    /// <summary>Goes up when the contributor source is replaced, so every item takes its commit authors again (without parsing a folder).</summary>
    internal static int GitEpoch { get => S.GitEpoch; set => S.GitEpoch = value; }

    /// <summary>Git commit authors per change folder, with a token that changes on every commit; null outside git.</summary>
    internal static Func<(string Token, Func<string, IReadOnlyList<string>> AuthorsOf)?>? Git { get => S.Git; set => S.Git = value; }

    /// <summary>#wi217: whether a name is a person (the host: GitHistoryApi.IsPerson); an agent's name among the saved contributors is not shown. Null = all shown.</summary>
    internal static Func<string, bool>? IsPerson { get => S.IsPerson; set => S.IsPerson = value; }

    /// <summary>Who an event is recorded as (the host sets it); null = nobody configured.</summary>
    internal static Func<string?>? Actor { get => ScopedActor.Value ?? S.Actor; set => S.Actor = value; }

    /// <summary>The actor of one call (an agent's tool call), set for the code running from where it was set; null = the configured one, the app's.</summary>
    private static readonly AsyncLocal<Func<string?>?> ScopedActor = new();

    /// <summary>Signs what the code running from here writes as <paramref name="who"/> until the scope is disposed; the configured actor, and every other call's, stay as they are.</summary>
    internal static IDisposable ActingAs(string who)
    {
        Func<string?>? before = ScopedActor.Value;
        ScopedActor.Value = () => who;
        return new Undo(() => ScopedActor.Value = before);
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        private Action? undo = undo;
        public void Dispose() => Interlocked.Exchange(ref undo, null)?.Invoke();
    }

    /// <summary>How many change folders were parsed (tests use it to prove an edit re-parses only its own folder).</summary>
    internal static int FolderParses { get => S.FolderParses; set => S.FolderParses = value; }

    /// <summary>How many times the duplicate-id scan ran (the app only runs it when the set of change folders changed).</summary>
    internal static int DuplicateScans { get => S.DuplicateScans; set => S.DuplicateScans = value; }

    /// <summary>How many items a replay or an adoption of the board's logs looked at (#wi254 2.12: an adoption the reconcile asks looks at the folders it found changed only).</summary>
    internal static int ReplayVisits { get => S.ReplayVisits; set => S.ReplayVisits = value; }

    /// <summary>How many of those it had to list or read on disk: the folder's stamp was not the store's, or it moved since the last replay (a warm start on an unchanged board: none).</summary>
    internal static int ReplayFolderReads { get => S.ReplayFolderReads; set => S.ReplayFolderReads = value; }
}
