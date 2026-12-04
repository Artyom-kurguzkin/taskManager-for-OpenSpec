using System.Globalization;
using System.Text.Json.Nodes;
using Notes.BusinessRules;
using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;

namespace Notes;

/// <summary>
/// The note files as the board's replay (#wi246) reads and writes them: a note is its fields (kind, title, body, links, commits, attachments, resolvedAt, by, created, agentBy, agentAt, reviewedAt).
/// A note whose frontmatter does not read is reported as null and never written over. Writes go through the store (the app's own edits) and write no event: the replay mutes the logs.
/// </summary>
internal static class ReplayFiles
{
    internal static IReadOnlyDictionary<int, JsonObject?> Read(int itemId)
    {
        Dictionary<int, JsonObject?> notes = [];
        if (WorkItemsApi.Get(itemId) is not { } item) return notes;
        string dir = Path.Combine(item.Path, "notes");
        if (!Directory.Exists(dir)) return notes;
        foreach (string file in Directory.EnumerateFiles(dir, "n*.md"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file)[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int nid)) continue;
            (string front, string body) = NoteFile.Split(OpenSpecStoreApi.ReadText(file));
            NoteMeta meta = NoteFile.Meta(front);
            notes[nid] = meta.Problem is not null ? null : Fields(meta, body);
        }
        return notes;
    }

    private static JsonObject Fields(NoteMeta m, string body)
    {
        JsonObject f = new() { ["kind"] = Events.Noun(m.Kind), ["title"] = m.Title ?? "", ["body"] = body, ["by"] = m.By, ["created"] = m.Created };
        if (m.Links is { Count: > 0 }) f["links"] = Events.Array(m.Links);
        if (m.Commits is { Count: > 0 }) f["commits"] = Events.Array(m.Commits);
        if (m.Attachments is { Count: > 0 }) f["attachments"] = Events.Array(m.Attachments);
        if (m.ResolvedAt is not null) f["resolvedAt"] = m.ResolvedAt;
        if (m.AgentBy is not null) { f["agentBy"] = m.AgentBy; f["agentAt"] = m.AgentAt; }
        if (m.ReviewedAt is not null) f["reviewedAt"] = m.ReviewedAt;
        return f;
    }

    internal static bool Write(int itemId, int nid, JsonObject f)
    {
        if (WorkItemsApi.Get(itemId) is not { } item) return false;
        string path = Path.Combine(item.Path, "notes", $"n{nid}.md");
        NoteMeta meta = new() { Id = nid };
        if (File.Exists(path))
        {
            meta = NoteFile.Meta(NoteFile.Split(OpenSpecStoreApi.ReadText(path)).Frontmatter);
            if (meta.Problem is not null) return false;   // never written over
            if (meta.Id == 0) meta.Id = nid;
        }
        string? S(string key) => f[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        List<string>? L(string key) => f[key] is JsonArray a && a.Count > 0 ? [.. a.Select(x => x?.ToString()).OfType<string>()] : null;
        meta.Kind = S("kind") switch { "decision" => NoteKinds.Decision, "bug" => NoteKinds.Bug, _ => null };
        meta.Title = S("title") is { Length: > 0 } title ? title : null;
        meta.Links = L("links");
        meta.Commits = L("commits");
        meta.Attachments = L("attachments");
        meta.ResolvedAt = S("resolvedAt");
        if (f.ContainsKey("by")) meta.By = S("by");
        if (f.ContainsKey("created")) meta.Created = S("created");
        if (f.ContainsKey("agentBy")) { meta.AgentBy = S("agentBy"); meta.AgentAt = S("agentAt"); }
        if (f.ContainsKey("reviewedAt")) meta.ReviewedAt = S("reviewedAt");
        return OpenSpecStoreApi.WriteText(path, NoteFile.Compose(meta, S("body") ?? "")).Success;
    }

    internal static bool Delete(int itemId, int nid)
    {
        if (WorkItemsApi.Get(itemId) is not { } item) return false;
        string path = Path.Combine(item.Path, "notes", $"n{nid}.md");
        return !File.Exists(path) || OpenSpecStoreApi.DeleteFile(path).Warned($"Replaying #wi{itemId}: notes/n{nid}.md was not deleted").Success;
    }

    internal static ReplayHooks Hooks() => new(Read, Write, Delete);
}
