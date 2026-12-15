using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WorkItems.Infrastructure;

/// <summary>Where an event came from: a line of the new JSON format, a status line of #244 read as one (<see cref="StatusLog"/>), or an older plain line that only the worklog shows.</summary>
internal enum EventSource { Json, StatusLine, Plain }

/// <summary>
/// One board event, as a line of an events.log holds it: <c>time | who | kind | {"id":..,"c":..,"t":..,"f":{..},"say":"..","v":1}</c>.
/// <see cref="Id"/> is the dedup key (origin and random), <see cref="Clock"/> the only thing that orders events, <see cref="Target"/> what it changes (<c>wi:246</c>, <c>proj</c>, ...),
/// <see cref="Fields"/> the fields it sets (one it does not name is untouched), <see cref="Say"/> the human line the worklog shows and <see cref="CausedBy"/> (<c>cb</c>, optional) the id of the event that caused this one
/// (a status rename causing each item's status event). Nothing depends on it yet; it is written when given and read back untouched.
/// <see cref="Via"/> (<c>via</c>, optional, #wi247) names the chat prompt whose agent wrote the event: <c>chat:&lt;chatId&gt;#p&lt;promptNo&gt;</c>. Not <c>cb</c>, which names an event: a prompt is not one.
/// Like <c>cb</c> it leaves the version at 1, so a reader that does not know it ignores it and folds the event as before.
/// A <see cref="EventSource.Plain"/> event has no id and is never replayed (<see cref="Replayable"/>).
/// </summary>
internal sealed record BoardEvent(DateTime At, string By, string Kind, string Say, string? Id, Hlc Clock, string? Target, JsonObject Fields, int Version, EventSource Source, int? From, string Line, string? CausedBy = null, string? Via = null)
{
    internal const int CurrentVersion = 1;

    internal bool Replayable => Source != EventSource.Plain;

    /// <summary>A JSON event of a newer schema, or of a kind this version does not know: kept in the log and passed on by the sync, skipped by the fold.</summary>
    internal bool Unknown => Source == EventSource.Json && (Version > CurrentVersion || !KnownKinds.Contains(Kind));

    /// <summary>The kinds of the plan's catalogue (board-from-event-log, section 3). A chunk that writes a new kind adds it here.</summary>
    internal static readonly HashSet<string> KnownKinds = new(StringComparer.Ordinal)
    {
        "created", "hidden", "shown", "resolution", "archived", "merged-from", "removed", "dependency-added", "dependency-removed", "subtask-moved", "made-from-subtask", "status", "title", "priority", "label",
        "description-edited", "dates", "contributor-added", "contributor-removed", "doc-added", "doc-removed", "test-added", "test-removed", "commit-added", "commit-removed", "feature", "plan-linked", "plan-unlinked",
        "doc-linked", "doc-unlinked", "test-linked", "test-unlinked", "commit-linked", "commit-unlinked",   // what the item commands write (C3); the -added/-removed spellings stay readable
        "lane-set", "lane-added", "lane-removed", "reviewed", "agent-stamped", "renumbered", "subtask-added", "subtask-edited", "subtask-done", "subtask-reopened", "subtask-removed", "converted",
        "note-added", "note-edited", "note-deleted", "bug-resolved", "bug-reopened", "attachment-added", "attachment-removed",
        "status-added", "status-renamed", "status-removed", "status-moved", "status-merged", "status-unmerged",
        "feature-added", "feature-renamed", "feature-removed", "spec-edited", "spec-removed", "spec-moved", "plans-dir-set", "plan-moved", "attachments-dir-set", "storage-address-proposed", "test-globs-set",
        "arrangement-saved", "arrangement-deleted", "imported",
        "sprints-set", "milestone",   // #wi274: the project's sprints (project log) and an item's milestone flag
        "moving", "moved",   // #wi254 C3, decision 7: a merge, archive or fold writes its intent before moving files, and its end after (project log; not folded)
    };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The JSON text of an event, the fourth part of its line.</summary>
    internal static string Serialize(string id, Hlc clock, string target, JsonObject fields, string say, string? causedBy = null, string? via = null)
    {
        JsonObject o = new() { ["id"] = id, ["c"] = clock.ToString(), ["t"] = target, ["f"] = fields.DeepClone(), ["say"] = say, ["v"] = CurrentVersion };
        if (!string.IsNullOrEmpty(causedBy)) o["cb"] = causedBy;
        if (!string.IsNullOrEmpty(via)) o["via"] = via;
        return o.ToJsonString(Compact);
    }

    /// <summary>The JSON object a text holds; null when it is not one (cut off, not JSON).</summary>
    internal static JsonObject? TryObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>The envelope of a JSON object: an <c>id</c> and a clock <c>c</c> are what make it an event. Null otherwise (a status line of #244 has no clock; see <see cref="StatusLog.Upcast"/>).</summary>
    internal static (string Id, Hlc Clock, string? Target, JsonObject Fields, string Say, int Version, string? CausedBy, string? Via)? ReadEnvelope(JsonObject o)
    {
        if (o["id"] is not JsonValue idValue || !idValue.TryGetValue(out string? id) || id.Length == 0) return null;
        if (o["c"] is not JsonValue cValue || !cValue.TryGetValue(out string? c) || !Hlc.TryParse(c, out Hlc clock)) return null;
        string? target = o["t"] is JsonValue t && t.TryGetValue(out string? ts) ? ts : null;
        JsonObject fields = o["f"] is JsonObject f ? (JsonObject)f.DeepClone() : [];
        string say = o["say"] is JsonValue s && s.TryGetValue(out string? ss) ? ss : "";
        int version = o["v"] is JsonValue v && v.TryGetValue(out int vi) ? vi : CurrentVersion;
        string? causedBy = o["cb"] is JsonValue cb && cb.TryGetValue(out string? cbs) && cbs.Length > 0 ? cbs : null;
        string? via = o["via"] is JsonValue vv && vv.TryGetValue(out string? vs) && vs.Length > 0 ? vs : null;
        return (id, clock, target, fields, say, version, causedBy, via);
    }
}

/// <summary>What a log holds, read: the events to replay or show in the clock's order, each id once; the events of an unknown kind or a newer version; and the count of lines that could not be read. Nothing here is ever written back.</summary>
internal sealed record BoardEventRead(IReadOnlyList<BoardEvent> Events, IReadOnlyList<BoardEvent> Unknown, int Unreadable);
