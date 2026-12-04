using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using OpenSpecStore;
using WorkItems.Infrastructure;

namespace WorkItems;

/// <summary>
/// The project's own settings as events (#wi246): features, lanes, the plans and attachments folders and the storage address, one line each in the project's log (openspec/changes/events.log, where the status events go).
/// The files they change (config.yaml, the spec folders) are written as before; the event is written after the change succeeded and a log that cannot be written never fails it.
/// </summary>
internal static class ProjectLog
{
    /// <summary>The features module cannot write events (the log is this module's): it asks through a hook, set once when this assembly loads.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255", Justification = "The hook must be set when this assembly loads, whichever API is called first: no entry point of this library runs before every other.")]
    [ModuleInitializer]
    internal static void ListenToFeatures() => Features.FeaturesApi.UseEvents(FeatureEvent);

    /// <summary>The changes folder of <paramref name="repo"/> (default: the open project), when it exists.</summary>
    internal static string? Folder(string? repo = null)
    {
        string? folder = repo is null ? StatusLog.Folder : Path.Combine(repo, "openspec", "changes");
        return folder is not null && Directory.Exists(folder) ? folder : null;
    }

    /// <summary>Who an event is recorded as: the configured actor, trimmed, else "someone".</summary>
    internal static string Actor()
    {
        try { return WorkItemsModule.Actor?.Invoke()?.Trim() is { Length: > 0 } name ? name : "someone"; }
        catch (Exception) { return "someone"; }   // a host callback must not fail a command
    }

    /// <summary>Appends one event to the project's log and answers its id; null when there is no log to write (an editing session replaces the same computer's latest event for the same fields).</summary>
    internal static string? Append(string kind, string target, JsonObject fields, string say, string? repo = null, bool session = false)
    {
        if (Folder(repo) is not string folder) return null;
        string? origin = repo is null ? null : OriginOf(repo);
        var written = session ? EventLog.AppendSessionEvent(folder, Actor(), kind, target, fields, say, origin: origin) : EventLog.AppendEvent(folder, Actor(), kind, target, fields, say, origin: origin);
        return written.Event?.Id;
    }

    /// <summary>The origin of the events this computer writes for <paramref name="repo"/> (the same as <see cref="StatusLog.Origin"/> gives while that repository is the open one): the setting is saved for a repository that need not be the open one.</summary>
    private static string OriginOf(string repo) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Environment.MachineName + "|" + Path.GetFullPath(repo))))[..6].ToLowerInvariant();

    /// <summary>One event in a work item's own log, optionally caused by a project event.</summary>
    internal static void ItemEvent(string itemDir, int id, string kind, JsonObject fields, string say, string? causedBy = null)
    {
        if (Directory.Exists(itemDir)) EventLog.AppendEvent(itemDir, Actor(), kind, "wi:" + id, fields, say, causedBy: causedBy);
    }

    /// <summary>The hook of the features module: <c>feature-added</c>, <c>feature-renamed</c> (to = the new path) and <c>feature-removed</c>, target <c>feat:&lt;path&gt;</c>.</summary>
    internal static string? FeatureEvent(string kind, string path, string? to)
    {
        JsonObject fields = new() { ["path"] = path };
        if (to is not null) fields["to"] = to;
        return Append(kind, "feat:" + path, fields, to is null ? path : $"{path} -> {to}");
    }

    internal static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);

    // ── Decision 7 (#wi254 C3): merge, archive and fold write their event before they move a file ──

    /// <summary>The kinds of the write-ahead events: <c>moving</c> before the first file of a merge, archive or fold moves, <c>moved</c> (caused by it) when the command ended, done or refused.</summary>
    internal const string MovingKind = "moving", MovedKind = "moved";

    /// <summary>
    /// Writes ahead, in the project's log, that a command (<paramref name="op"/>: merge, archive or fold) is about to move the folders <paramref name="from"/> of the items <paramref name="items"/> into
    /// <paramref name="to"/> (<paramref name="from"/> are the folders' paths, kept relative to the changes folder; <paramref name="into"/>: the item a merge keeps). A crash or a kill half-way leaves it
    /// with no <c>moved</c> after it, which the next command on one of those items warns of and the board writer's reconcile completes (<see cref="Commands.CompleteMoves"/>, #wi254 C5).
    /// Answers the event's id (null with no log, or a muted one), or a refusal: nothing is to be moved when the intent cannot be written.
    /// </summary>
    internal static (bool Success, string Message, string? Id) MoveBegun(string op, IEnumerable<int> items, IEnumerable<string> from, string to, int? into = null)
    {
        if (Folder() is not string folder) return (true, "", null);
        string[] folders = [.. from.Select(p => Path.GetRelativePath(folder, p).Replace('\\', '/'))];   // the item folders, relative to the changes folder
        JsonObject fields = new() { ["op"] = op, ["items"] = new JsonArray([.. items.Select(i => (JsonNode?)JsonValue.Create(i))]), ["from"] = Array(folders), ["to"] = to };
        if (into is int keep) fields["into"] = keep;
        (bool ok, string message, BoardEvent? e) = EventLog.AppendEvent(folder, Actor(), MovingKind, "proj", fields, $"{op}: {string.Join(", ", folders)} -> {to}");
        return (ok, message, e?.Id);
    }

    /// <summary>
    /// Closes a <see cref="MoveBegun"/> intent: <c>moved</c>, caused by it, saying whether the command was done or refused (and why); <paramref name="completed"/>: by the reconcile that found it
    /// unfinished (#wi254 C5), not by the command that began it. A log that cannot be written is only warned of.
    /// </summary>
    internal static void MoveEnded(string? begun, string op, bool done, string why, bool completed = false)
    {
        if (begun is null || Folder() is not string folder) return;
        JsonObject fields = new() { ["op"] = op, ["outcome"] = done ? "done" : "refused" };
        if (!done && why.Length > 0) fields["why"] = why;
        if (completed) fields["completed"] = true;
        string say = (done ? $"{op} done" : $"{op} refused: {why}") + (completed ? " (completed after it was interrupted)" : "");
        (bool ok, string message, _) = EventLog.AppendEvent(folder, Actor(), MovedKind, "proj", fields, say, causedBy: begun);
        (ok, message).Warned($"The end of a {op} could not be written to the project's {EventLog.FileName}");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Stamp, IReadOnlyList<BoardEvent> Open)> OpenMoves = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> WarnedMoves = new(StringComparer.Ordinal);

    /// <summary>
    /// Before a command on item <paramref name="item"/>: a merge, archive or fold of it that wrote its intent but never its end, and whose source folders are still there (its files do not match the event),
    /// is warned of once, naming it (a crash or a kill half-way; the start-up reconcile completes it, C5). The project's log is read again only when its size or time changed.
    /// </summary>
    internal static void WarnUnfinishedMoves(int item)
    {
        try
        {
            if (Folder() is not string folder) return;
            foreach (BoardEvent open in Unfinished(folder))
            {
                if (!(open.Fields["items"] as JsonArray ?? []).Any(n => n is JsonValue v && v.TryGetValue(out int i) && i == item)) continue;
                string[] from = [.. (open.Fields["from"] as JsonArray ?? []).Select(n => n?.ToString() ?? "")];
                if (!from.Any(f => f.Length > 0 && Directory.Exists(Path.Combine(folder, f)))) continue;   // the sources are gone: the move got through, only its end was not written
                if (!WarnedMoves.TryAdd(open.Id!, 0)) continue;
                (false, $"the {open.Fields["op"]} written at {open.At:yyyy-MM-dd HH:mm} ({open.Say}, event {open.Id}) never finished: its files do not match it. The app completes it at its next reconcile (at start, or a minute after it began)")
                    .Warned($"#wi{item}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException) { }   // a check only: the command goes on
    }

    /// <summary>The merges, archives and folds of the project's log (in <paramref name="folder"/>) that wrote their intent and never their end; the log is read again only when its size or time changed.</summary>
    internal static IReadOnlyList<BoardEvent> Unfinished(string folder)
    {
        FileInfo log = new(EventLog.PathIn(folder));
        if (!log.Exists) return [];
        string stamp = log.Length + "|" + log.LastWriteTimeUtc.Ticks;
        if (!OpenMoves.TryGetValue(log.FullName, out (string Stamp, IReadOnlyList<BoardEvent> Open) held) || held.Stamp != stamp)
        {
            IReadOnlyList<BoardEvent> events = EventLog.ReadEvents(folder).Events;
            HashSet<string> ended = [.. events.Where(e => e.Kind == MovedKind && e.CausedBy is not null).Select(e => e.CausedBy!)];
            held = (stamp, [.. events.Where(e => e.Kind == MovingKind && e.Id is not null && !ended.Contains(e.Id))]);
            OpenMoves[log.FullName] = held;
        }
        return held.Open;
    }

    /// <summary>An unfinished move that is being completed now: the commands it runs again do not warn of it.</summary>
    internal static void Completing(string id) => WarnedMoves.TryAdd(id, 0);

    /// <summary>The numbers of an event's <c>items</c> field.</summary>
    internal static int[] Items(BoardEvent e) => [.. (e.Fields["items"] as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue(out int i) ? i : 0).Where(i => i > 0)];

    /// <summary>The folders of an event's <c>from</c> field, relative to the changes folder.</summary>
    internal static string[] From(BoardEvent e) => [.. (e.Fields["from"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").Where(f => f.Length > 0)];
}

/// <summary>The settings the host saves itself (the plans and attachments folders, the storage address) as events of the project's log.</summary>
internal static class ProjectEvents
{
    /// <summary>The plans folder changed from <paramref name="from"/> to <paramref name="to"/> (repository-relative, forward slashes). Nothing when they are the same. Answers the event's id, or null.</summary>
    public static string? PlansDirSet(string repo, string from, string to) => Dir("plans-dir-set", repo, from, to);

    /// <summary>The attachments folder changed. Like <see cref="PlansDirSet"/>.</summary>
    public static string? AttachmentsDirSet(string repo, string from, string to) => Dir("attachments-dir-set", repo, from, to);

    private static string? Dir(string kind, string repo, string from, string to) =>
        from == to ? null : ProjectLog.Append(kind, "proj", new JsonObject { ["from"] = from, ["to"] = to }, $"{from} -> {to}", repo);

    /// <summary>
    /// The storage address the repository's config.yaml now holds, as a proposal: the other computers must still approve it, and no key, secret or approval is ever written (the caller passes the address values only).
    /// Typing an address field by field is one editing session, so it is one event.
    /// </summary>
    public static string? StorageAddressProposed(string repo, IReadOnlyDictionary<string, string> address) =>
        ProjectLog.Append("storage-address-proposed", "proj", new JsonObject(address.Select(a => KeyValuePair.Create<string, JsonNode?>(a.Key, a.Value))),
            string.Join(" ", address.Values.Where(v => v.Length > 0)), repo, session: true);

    /// <summary>
    /// A saved arrangement (<c>arrangement-saved</c>, target <c>arr:&lt;name&gt;</c>, fields <c>name</c> and <c>options</c>): the options are the host's JSON, passed on as they are. Saving the same arrangement again within a session is one event.
    /// Answers the event's id, or null when the project has no log (or the options are not JSON).
    /// </summary>
    public static string? ArrangementSaved(string repo, string name, string optionsJson)
    {
        System.Text.Json.Nodes.JsonNode? options;
        try { options = System.Text.Json.Nodes.JsonNode.Parse(optionsJson); }
        catch (System.Text.Json.JsonException) { return null; }
        return options is null ? null : ProjectLog.Append("arrangement-saved", "arr:" + name, new JsonObject { ["name"] = name, ["options"] = options }, name, repo, session: true);
    }

    /// <summary>A saved arrangement deleted (<c>arrangement-deleted</c>, target <c>arr:&lt;name&gt;</c>).</summary>
    public static string? ArrangementDeleted(string repo, string name) =>
        ProjectLog.Append("arrangement-deleted", "arr:" + name, new JsonObject { ["name"] = name }, name, repo);

    /// <summary>The arrangements the project's log holds (the fold of its events), by name, each as the options' JSON. Empty when the project has no log. Read again only when the log's file changed.</summary>
    public static IReadOnlyDictionary<string, string> Arrangements(string repo) => State(repo)?.Arrangements.ToDictionary(p => p.Key, p => p.Value.ToJsonString()) ?? [];

    /// <summary>
    /// The arrangements this computer's settings held before they were events (<paramref name="legacy"/>: name to options' JSON): each is written as <c>arrangement-saved</c>, except a name the log already knows (saved, or deleted, by any computer),
    /// which the log's word decides. Answers how many were written.
    /// </summary>
    public static int MigrateArrangements(string repo, IReadOnlyDictionary<string, string> legacy)
    {
        Projection.ProjectState? known = State(repo);
        int written = 0;
        foreach ((string name, string json) in legacy)
            if (known is null || !known.ArrangementEntries.ContainsKey(name))
                if (ArrangementSaved(repo, name, json) is not null) written++;
        return written;
    }

    private static readonly Dictionary<string, (long Length, DateTime Stamp, Projection.ProjectState State)> states = new(StringComparer.OrdinalIgnoreCase);

    private static Projection.ProjectState? State(string repo)
    {
        if (ProjectLog.Folder(repo) is not string folder) return null;
        FileInfo file = new(EventLog.PathIn(folder));
        (long, DateTime) stamp = file.Exists ? (file.Length, file.LastWriteTimeUtc) : (0, default);
        lock (states)
            if (states.TryGetValue(folder, out var cached) && (cached.Length, cached.Stamp) == stamp) return cached.State;
        Projection.ProjectState fresh = Projection.Fold.Project(EventLog.ReadEvents(folder).Events);
        lock (states) states[folder] = (stamp.Item1, stamp.Item2, fresh);
        return fresh;
    }
}
