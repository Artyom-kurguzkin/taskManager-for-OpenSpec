using System.Text.Json.Nodes;
using Notes.BusinessRules;
using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;

namespace Notes;

/// <summary>
/// The board events of the notes (#wi246): each note action writes one JSON event, target <c>n:&lt;id&gt;</c>, into its work item's events.log (the door is <see cref="WorkItemsApi.WriteNoteEvent"/>).
/// A command made of other commands (writing a whole note, converting a subtask) is <see cref="Quiet"/> for its steps and writes one event of its own at the end.
/// </summary>
internal static class Events
{
    private static readonly AsyncLocal<int> Muted = new();

    private sealed class Scope : IDisposable
    {
        private int open = 1;
        public void Dispose() { if (Interlocked.Exchange(ref open, 0) == 1) Muted.Value--; }
    }

    /// <summary>Until the scope is disposed the events of the commands called from here are not written (the caller writes its own).</summary>
    internal static IDisposable Quiet() { Muted.Value++; return new Scope(); }

    internal static string Noun(string? kind) => kind switch { NoteKinds.Decision => "decision", NoteKinds.Bug => "bug", _ => "note" };

    /// <summary>One-shot acts: always a new event.</summary>
    internal static void Act(int itemId, string kind, int noteId, JsonObject fields, string say)
    {
        if (Muted.Value == 0) WorkItemsApi.WriteNoteEvent(itemId, kind, $"n:{noteId}", fields, say);
    }

    /// <summary>An edit: the same computer's repeated edit of the same fields is one event (an editing session).</summary>
    internal static void Edit(int itemId, int noteId, JsonObject fields, string say)
    {
        if (Muted.Value == 0) WorkItemsApi.WriteNoteEvent(itemId, "note-edited", $"n:{noteId}", fields, say, session: true);
    }

    /// <summary>The note as it is on disk now, as the one <c>note-added</c> event that makes it: id, kind, title, text, author and time, and whatever links, commits, attachments and stamp it already has.</summary>
    internal static void Added(int itemId, int noteId, string path, string? by = null)
    {
        if (Muted.Value != 0) return;
        (string front, string body) = NoteFile.Split(OpenSpecStoreApi.ReadText(path));
        NoteMeta meta = NoteFile.Meta(front);
        if (meta.Problem is not null) return;
        JsonObject f = new() { ["nid"] = noteId, ["kind"] = Noun(meta.Kind), ["title"] = meta.Title ?? "", ["body"] = body, ["by"] = meta.By, ["created"] = meta.Created };
        if (meta.Links is { Count: > 0 }) f["links"] = Array(meta.Links);
        if (meta.Commits is { Count: > 0 }) f["commits"] = Array(meta.Commits);
        if (meta.Attachments is { Count: > 0 }) f["attachments"] = Array(meta.Attachments);
        if (meta.AgentBy is not null) { f["agentBy"] = meta.AgentBy; f["agentAt"] = meta.AgentAt; }
        WorkItemsApi.WriteNoteEvent(itemId, "note-added", $"n:{noteId}", f, $"n{noteId}: {meta.Title}", by: by);
    }

    internal static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode?)JsonValue.Create(i))]);
}
