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
