using System.Text.Json.Nodes;
using WorkItems.Infrastructure;

namespace WorkItems;

/// <summary>
/// The door through which the Notes module writes its board events (#wi246) into the item's events.log: the log, the clock and the actor stay in this module.
/// Never throws and never changes what the caller did: a log that cannot be written is a message.
/// </summary>
internal static class NoteEvents
{
    /// <summary>
    /// Appends one JSON event of kind <paramref name="kind"/> for <paramref name="target"/> (<c>n:&lt;id&gt;</c>) to the item's log. <paramref name="session"/>: one editing session is one event (the same computer's earlier event for the same
    /// target and fields, within five minutes, is replaced); otherwise a one-shot act that always appends. <paramref name="by"/> is the actor (default: the configured one). <paramref name="now"/> is for tests.
    /// </summary>
    public static (bool Success, string Message) Write(int workItemId, string kind, string target, JsonObject fields, string say, bool session = false, string? by = null, DateTimeOffset? now = null)
    {
        if (Queries.PathOf(workItemId) is not string dir) return (false, "That work item no longer exists");
        string who = by?.Trim() is { Length: > 0 } b ? b : Actor();
        (bool ok, string message, BoardEvent? _) = session ? EventLog.AppendSessionEvent(dir, who, kind, target, fields, say, now) : EventLog.AppendEvent(dir, who, kind, target, fields, say, now);
        return (ok, message);
    }

    private static string Actor()
    {
        try { return WorkItemsModule.Actor?.Invoke()?.Trim() is { Length: > 0 } name ? name : "someone"; }
        catch (Exception) { return "someone"; }
    }
}
