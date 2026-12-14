using System.Globalization;
using System.Text.Json.Nodes;
using TaskManager.Agents.Acp;

namespace TaskManager.Agents;

/// <summary>
/// A stored chat as the column draws it (#wi247 C6, plan 2.5): its lines rebuilt into turns with the parts the live column showed, so <c>ChatStream</c> draws it the same way.
/// Each event shows its current <c>say</c> (or its copy, marked not synced); bookkeeping events are left out and, within a prompt, an item that was made shows only its created bubble;
/// a tool call written when first seen and again when it finished is one bubble, in the first line's place; a permission shows the answer given. Thoughts and the plan are not stored.
/// A prompt keeps its attachments (by reference) and a reply turned into a note its "→ #nN", unless a later <c>undone</c> line took it back.
/// </summary>
public static class StoredTurns
{
    /// <summary>What a stored prompt with no end line says: the file was written up to its prompt (kept when it was sent), and the turn never ended there.</summary>
    public const string NoReply = "No reply kept: the app closed before this turn ended, or it is still running.";

    /// <param name="isDecisionNote">Whether a note (its number) is a decision: an event line does not say, so it is looked up on this computer.</param>
    public static IReadOnlyList<ChatSession.Turn> From(StoredChat chat, Func<int, bool> isDecisionNote)
    {
        List<ChatSession.Turn> turns = [];
        List<ChatPart> parts = [];
        ChatSession.Turn? turn = null;
        int replies = 0;
        HashSet<(int, int)> made = [];   // (prompt, item): its created bubble is shown
        Dictionary<int, int> notes = [];   // reply number -> the note it was turned into (C7's note lines)
        bool ended = true;   // the turn read has its end line
        (string Text, DateTime? At)? hint = null;   // an injected line read, for the prompt that follows it
        void Close()
        {
            if (turn is null) return;
            turn.Parts = [.. parts.Select(p => p is RunPart ? p : p with { At = turn.At })];   // #wi255 n991: a stored line has no time of its own but its prompt's
            parts.Clear();
            if (!ended && turn.Error is null) turn.Error = NoReply;   // only its prompt was kept: the turn never ended in this file
        }

        StoredLine[] lines = [.. chat.Lines];
        for (int i = 0; i < lines.Length; i++)
        {
            StoredLine line = lines[i];
            JsonObject o = line.Json;
            if (line.Kind == "prompt" && ChatStore.Injected(o))
            {   // #wi280 C: the feed hint the app put before the next prompt: shown with that prompt's turn, as a muted bubble
                hint = ((string?)o["text"] ?? "", DateTime.TryParse((string?)o["at"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime hintAt) ? (hintAt.Kind == DateTimeKind.Utc ? hintAt.ToLocalTime() : hintAt) : null);
                continue;
            }
            if (line.Kind == "prompt")
            {
                Close();
                ended = false;
                turn = new ChatSession.Turn((string?)o["text"] ?? "")
                {   // its attachments by reference (#wi247 C7): name, type, size, sha256
                    Attachments = [.. (o["att"] as JsonArray ?? []).OfType<JsonObject>().Select(a => new ChatAttachment((string?)a["name"] ?? "", (string?)a["type"] ?? "",
                        a["size"] is JsonValue s && s.TryGetValue(out long size) ? size : 0, (string?)a["sha256"] ?? ""))],
                };
                if (DateTime.TryParse((string?)o["at"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime at)) turn.At = at.Kind == DateTimeKind.Utc ? at.ToLocalTime() : at;
                if (hint is { } injected) (turn.Injected, turn.InjectedAt, hint) = (injected.Text, injected.At, null);
                turns.Add(turn);
                continue;
            }
            if (line.Kind == "run")
            {   // #wi280 H: a command the owner ran from the feed (no prompt of its own, n 0): a part of the turn it came after; before any prompt, a turn of runs alone
                if (turn is null)
                {
                    turn = new ChatSession.Turn("") { RunsOnly = true };
                    ended = true;
                    turns.Add(turn);
                    if (DateTime.TryParse((string?)o["at"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime firstRun)) turn.At = firstRun.Kind == DateTimeKind.Utc ? firstRun.ToLocalTime() : firstRun;
                }
                parts.Add(new RunPart((string?)o["id"] ?? "", (string?)o["cmd"] ?? "", (string?)o["where"] ?? "", o["exit"] is JsonValue ev && ev.TryGetValue(out int exit) ? exit : null, (string?)o["out"])
                    { At = DateTime.TryParse((string?)o["at"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime ranAt) ? (ranAt.Kind == DateTimeKind.Utc ? ranAt.ToLocalTime() : ranAt) : turn.At });
                continue;
            }
            if (turn is null) continue;   // the chat line, or anything before the first prompt
            switch (line.Kind)
            {
                case "reply":
                    parts.Add(new ReplyPart((string?)o["text"] ?? "", Index: ++replies));
                    break;
                case "tool":
                    string id = (string?)o["id"] ?? "";
                    ToolPart tool = new(id, (string?)o["title"], (string?)o["kind"], (string?)o["status"], [.. (o["paths"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>()], [], (string?)o["out"]);
                    int at = id.Length == 0 ? -1 : parts.FindIndex(p => p is ToolPart t && t.Id == id);
                    if (at < 0) parts.Add(tool);
                    else { ToolPart was = (ToolPart)parts[at]; parts[at] = was with { Status = tool.Status ?? was.Status, Paths = tool.Paths.Count > 0 ? tool.Paths : was.Paths, Title = tool.Title ?? was.Title, Output = tool.Output ?? was.Output }; }
                    break;
                case "event":
                    if (o["item"] is not JsonValue iv || !iv.TryGetValue(out int item)) break;
                    string kind = (string?)o["kind"] ?? "", say = line.Say ?? (string?)o["say"] ?? "";
                    if (EventPart.Bookkeeping(kind, say)) break;
                    string bubble = EventPart.BubbleOf(kind);
                    if (bubble == EventPart.Created ? !made.Add((line.N, item)) : MadeInPrompt(lines, i, item)) break;   // making an item: one bubble, "created a task"
                    int? note = EventPart.NoteOf(kind, say);
                    if (note is int n && isDecisionNote(n)) bubble = EventPart.Decision;
                    parts.Add(new EventPart(item, (string?)o["eventId"] is { Length: > 0 } eventId ? eventId : null, kind, say, bubble, note, line.NotSynced));
                    break;
                case "perm":
                    PermissionOption[] options = [.. (o["options"] as JsonArray ?? []).Select(x => (string?)x).OfType<string>().Select(name => new PermissionOption(name, name, ""))];
                    parts.Add(new PermissionPart("stored-" + i, (string?)o["title"], null, null, options, (string?)o["answer"] ?? PermissionPart.Cancelled));
                    break;
                case "end":
                    ended = true;
                    if ((string?)o["error"] is { Length: > 0 } error) turn.Error = error;
                    break;
                case "note":   // #wi247 C7: a reply turned into a note, by its number among the replies; a later line with "undone" takes it back
                    if (o["reply"] is not JsonValue rv || !rv.TryGetValue(out int reply) || !int.TryParse(((string?)o["noteId"])?.TrimStart('n'), out int noteId)) break;
                    if (o["undone"] is JsonValue u && u.TryGetValue(out bool isUndone) && isUndone) { if (notes.GetValueOrDefault(reply) == noteId) notes.Remove(reply); }
                    else notes[reply] = noteId;
                    break;
            }
        }
        Close();
        if (notes.Count > 0)   // a note line comes under the prompt that was running when it was made, so the replies are marked once all are read
            foreach (ChatSession.Turn t in turns)
                t.Parts = [.. t.Parts.Select(p => p is ReplyPart { Index: int r } reply && notes.TryGetValue(r, out int n) ? reply with { Note = n } : p)];
        return turns;
    }

    /// <summary>Whether the prompt of line <paramref name="at"/> made <paramref name="item"/> (it has a created event for it).</summary>
    private static bool MadeInPrompt(StoredLine[] lines, int at, int item)
    {
        int n = lines[at].N;
        return lines.Any(l => l.Kind == "event" && l.N == n && l.Json["item"] is JsonValue v && v.TryGetValue(out int i) && i == item
            && EventPart.BubbleOf((string?)l.Json["kind"] ?? "") == EventPart.Created);
    }
}
