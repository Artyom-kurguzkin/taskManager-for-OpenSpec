using System.Text.Json.Nodes;
using WorkItems.Infrastructure;

namespace WorkItems.Projection;

/// <summary>An event the fold left out, and why (<c>after-removal</c>, <c>second-create</c>, <c>after-archive</c>, <c>not-folded</c>): the sync report counts these once.</summary>
internal sealed record SkippedEvent(string Id, string Kind, string Target, string Reason);

/// <summary>One subtask: a stable id (<see cref="Sid"/>, the id its add event gave it), where it sits (<see cref="After"/>: the sid it follows, null = first) and its fields (text, done, agent stamp, review).</summary>
internal sealed class SubtaskState(string sid)
{
    internal string Sid { get; } = sid;
    internal bool Added { get; set; }
    internal bool Removed { get; set; }
    /// <summary>Set when the subtask was moved to another work item (<c>subtask-moved</c> with <c>to</c>): it is gone from this one.</summary>
    internal string? MovedTo { get; set; }
    internal string? After { get; set; }
    internal Hlc? PlaceClock { get; set; }
    internal Dictionary<string, Stamped> Fields { get; } = new(StringComparer.Ordinal);

    internal string Text => Fields.TryGetValue("text", out Stamped t) && t.Value is JsonValue tv && tv.TryGetValue(out string? ts) ? ts : "";
    internal bool Done => Fields.TryGetValue("done", out Stamped d) && d.Value is JsonValue v && v.TryGetValue(out bool b) && b;
    internal string? AgentBy => Fields.TryGetValue("agentBy", out Stamped d) && d.Value is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>The place: the latest event that named an anchor wins.</summary>
    internal void Place(string? after, Hlc clock)
    {
        if (PlaceClock is { } old && old.CompareTo(clock) > 0) return;
        After = after;
        PlaceClock = clock;
    }
}

/// <summary>One note: its fields by name (kind, title, body, links, commits, review, resolvedAt, agent stamp...), highest clock per field, and its attachments as a set.</summary>
internal sealed class NoteState(string nid)
{
    internal string Nid { get; } = nid;
    internal bool Created { get; set; }
    internal bool Deleted { get; set; }
    internal string? ConvertedTo { get; set; }
    internal Dictionary<string, Stamped> Fields { get; } = new(StringComparer.Ordinal);
    internal SetState Attachments { get; } = new();

    internal string? Text(string name) => Fields.TryGetValue(name, out Stamped s) && s.Value is JsonValue v && v.TryGetValue(out string? t) ? t : null;
}

/// <summary>
/// The state of one work item folded from its log (<see cref="Fold.Item"/>): scalar fields by name, the sets, the subtasks in order, the notes, the delta specs, and what was left out.
/// Scalar field names (all in <see cref="Fields"/>): title, status, moved, started, priority, label, due, features, unlinked, plan, description, folder, hidden, hiddenReason, resolution, resolutionReason,
/// reviewedAt, reviewedBy, agentBy, agentAt, <c>lane:&lt;column&gt;</c>, plus whatever a <c>created</c> or <c>imported</c> event carried.
/// </summary>
internal sealed class ItemState
{
    internal string? Id { get; set; }
    internal bool Created => CreatedAt is not null;
    internal Hlc? CreatedAt { get; set; }
    /// <summary>A <c>created</c> event was folded (not only a seed): a second one is the renumber's business and is left out.</summary>
    internal bool CreateSeen { get; set; }
    /// <summary>A removed item (a merged source) is final: every event after the removal is skipped.</summary>
    internal bool Removed { get; set; }
    internal string? RemovedInto { get; set; }
    internal Hlc? ArchivedAt { get; set; }

    internal Dictionary<string, Stamped> Fields { get; } = new(StringComparer.Ordinal);
    internal SetState Contributors { get; } = new();
    internal SetState Dependencies { get; } = new();
    internal SetState Docs { get; } = new();
    internal SetState Tests { get; } = new();
    internal SetState Commits { get; } = new();

    /// <summary>Every subtask seen, in the order <see cref="Fold"/> gave them (removed ones included: they still anchor others).</summary>
    internal IReadOnlyList<SubtaskState> AllSubtasks { get; set; } = [];
    internal Dictionary<string, SubtaskState> SubtaskById { get; } = new(StringComparer.Ordinal);
    /// <summary>The subtasks that show, in order.</summary>
    internal IReadOnlyList<SubtaskState> Subtasks => [.. AllSubtasks.Where(s => s.Added && !s.Removed && s.MovedTo is null)];

    internal Dictionary<string, NoteState> NoteById { get; } = new(StringComparer.Ordinal);
    /// <summary>The notes that show (not deleted), by id.</summary>
    internal IReadOnlyList<NoteState> Notes => [.. NoteById.Values.Where(n => n.Created && !n.Deleted).OrderBy(n => n.Nid, StringComparer.Ordinal)];

    /// <summary>The delta specs by capability path: the text, or null where a <c>spec-removed</c> is the latest word.</summary>
    internal Dictionary<string, Stamped> SpecEntries { get; } = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, string> Specs => SpecEntries.Where(p => p.Value.Value is JsonValue).ToDictionary(p => p.Key, p => p.Value.Value!.GetValue<string>());

    /// <summary>The latest fields of the informational kinds (renumbered, merged-from, made-from-subtask, converted): kept for the replay, not folded into fields.</summary>
    internal Dictionary<string, JsonObject> Marks { get; } = new(StringComparer.Ordinal);
    internal List<(string From, string To)> Renumbered { get; } = [];
    internal List<SkippedEvent> Skipped { get; } = [];

    internal JsonNode? Field(string name) => Fields.TryGetValue(name, out Stamped s) ? s.Value : null;
    internal string? Text(string name) => Field(name) is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    internal string? Title => Text("title");
    internal string? Description => Text("description");
    internal string? Status => Text("status");
    internal string? Priority => Text("priority");
    internal string? Label => Text("label");
    internal string? Plan => Text("plan");
    internal bool Hidden => Field("hidden") is JsonValue v && v.TryGetValue(out bool b) && b;

    /// <summary>A canonical JSON of everything the state holds, clocks included: two states are equal when their texts are. It is also the projection cache's snapshot.</summary>
    internal JsonObject Describe()
    {
        JsonObject o = new()
        {
            ["created"] = CreatedAt?.ToString(),
            ["removed"] = Removed ? RemovedInto ?? "" : null,
            ["fields"] = Rules.Describe(Fields),
            ["contributors"] = Contributors.ToJson(),
            ["dependencies"] = Dependencies.ToJson(),
            ["docs"] = Docs.ToJson(),
            ["tests"] = Tests.ToJson(),
            ["commits"] = Commits.ToJson(),
        };
        JsonArray subtasks = [];
        foreach (SubtaskState s in Subtasks) subtasks.Add(new JsonObject { ["sid"] = s.Sid, ["after"] = s.After, ["fields"] = Rules.Describe(s.Fields) });
        o["subtasks"] = subtasks;
        JsonObject notes = [];
        foreach (NoteState n in Notes) notes[n.Nid] = new JsonObject { ["fields"] = Rules.Describe(n.Fields), ["attachments"] = n.Attachments.ToJson() };
        o["notes"] = notes;
        JsonObject specs = [];
        foreach (KeyValuePair<string, string> p in Specs.OrderBy(p => p.Key, StringComparer.Ordinal)) specs[p.Key] = p.Value;
        o["specs"] = specs;
        return o;
    }
}
