using System.Text.Json.Nodes;

namespace WorkItems;

// The doors through which the other modules and the host write board events (#wi246): the log, the clock and the actor stay in this module.
public static partial class WorkItemsApi
{
    /// <summary>
    /// Appends one JSON event of kind <paramref name="kind"/> for <paramref name="target"/> (<c>n:&lt;id&gt;</c>) to the item's log (the Notes module writes its note events here). <paramref name="session"/>: one editing session is one event;
    /// otherwise a one-shot act that always appends. <paramref name="by"/> is the actor (default: the configured one). <paramref name="now"/> is for tests. Never throws: a log that cannot be written is a message.
    /// </summary>
    public static (bool Success, string Message) WriteNoteEvent(int workItemId, string kind, string target, JsonObject fields, string say, bool session = false, string? by = null, DateTimeOffset? now = null) =>
        NoteEvents.Write(workItemId, kind, target, fields, say, session, by, now);

    /// <summary>The plans folder changed from <paramref name="from"/> to <paramref name="to"/> (repository-relative, forward slashes). Nothing when they are the same. Answers the event's id, or null.</summary>
    public static string? PlansDirSet(string repo, string from, string to) => ProjectEvents.PlansDirSet(repo, from, to);

    /// <summary>The attachments folder changed. Like <see cref="PlansDirSet"/>.</summary>
    public static string? AttachmentsDirSet(string repo, string from, string to) => ProjectEvents.AttachmentsDirSet(repo, from, to);

    /// <summary>The storage address the repository's config.yaml now holds, as a proposal (the other computers must still approve it; the caller passes the address values only). One editing session is one event.</summary>
    public static string? StorageAddressProposed(string repo, IReadOnlyDictionary<string, string> address) => ProjectEvents.StorageAddressProposed(repo, address);

    /// <summary>A saved arrangement (<c>arrangement-saved</c>, target <c>arr:&lt;name&gt;</c>); the options are the host's JSON, passed on as they are. Answers the event's id, or null when the project has no log (or the options are not JSON).</summary>
    public static string? ArrangementSaved(string repo, string name, string optionsJson) => ProjectEvents.ArrangementSaved(repo, name, optionsJson);

    /// <summary>A saved arrangement deleted (<c>arrangement-deleted</c>, target <c>arr:&lt;name&gt;</c>).</summary>
    public static string? ArrangementDeleted(string repo, string name) => ProjectEvents.ArrangementDeleted(repo, name);

    /// <summary>The arrangements the project's log holds, by name, each as the options' JSON. Empty when the project has no log.</summary>
    public static IReadOnlyDictionary<string, string> Arrangements(string repo) => ProjectEvents.Arrangements(repo);

    /// <summary>The arrangements this computer's settings held before they were events (name to options' JSON), written as events except a name the log already knows. Answers how many were written.</summary>
    public static int MigrateArrangements(string repo, IReadOnlyDictionary<string, string> legacy) => ProjectEvents.MigrateArrangements(repo, legacy);

    /// <summary>The human line (<c>say</c>) of the JSON event <paramref name="eventId"/> in the item's events.log as it is now; null when the item or the event is not on this computer (not synced yet). What a stored chat shows for an event it names.</summary>
    public static string? EventSay(int id, string eventId) => Queries.PathOf(id) is { } dir ? Infrastructure.EventLog.ReadEvents(dir).Events.FirstOrDefault(e => e.Id == eventId)?.Say : null;

    /// <summary>The JSON events in the item's events.log that carry <paramref name="via"/> (one chat prompt, #wi247), oldest first: what a chat records as its <c>event</c> lines. Empty for an unknown item.</summary>
    public static IReadOnlyList<(string Id, string Kind, string Say)> EventsVia(int id, string via) =>
        Queries.PathOf(id) is { } dir ? [.. Infrastructure.EventLog.ReadEvents(dir).Events.Where(e => e.Via == via && e.Id is not null).Select(e => (e.Id!, e.Kind, e.Say))] : [];
}
