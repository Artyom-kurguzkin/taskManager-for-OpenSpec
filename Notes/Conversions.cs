using System.Text.RegularExpressions;
using Notes.BusinessRules;
using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;

namespace Notes;

/// <summary>
/// Entries of the worklog turned into one another: note, decision and bug into one another, a note to a subtask, a subtask to a note. Nothing is destroyed:
/// a note promoted to a subtask stays as it is, a subtask made a note stays too. Each conversion records one <c>converted</c> event on the work item
/// (<c>note #n12 -> subtask 2.3</c>).
/// </summary>
internal static partial class Conversions
{
    private const string NotFound = "That note no longer exists";
    private const int MaxSubtaskText = 200;

    [GeneratedRegex(@"^(#+|[-*+]|>|\[[ xX]\])\s*")]
    private static partial Regex MarkdownLead();

    /// <summary>Deletes the note's file, and the files copied for it under the attachments folder unless another note lists them too.</summary>
    internal static (bool Success, string Message) Delete(int id)
    {
        if (NotesApi.Get(id) is not Note note) return (false, NotFound);
        string? root = Commands.RootOf(note);
        HashSet<string> shared = Queries.AttachmentsBut(id);   // the archived items' notes too (not held, #wi254 2.18)
        (bool ok, string message) = OpenSpecStoreApi.DeleteFile(note.Path);
        if (ok) Events.Act(note.WorkItemId, "note-deleted", id, new(), $"n{id}: {note.Title}");   // a tombstone: the sync reads it as the reason the file is gone
        if (!ok || root is null) return (ok, message);
        Regex own = new($@"^[^:]+/wi{note.WorkItemId}/n{id}/[^/]+$");   // a copy made for this note: <any attachments folder>/wi<item>/n<note>/<name>
        foreach (string entry in note.Attachments.Where(a => !a.Contains("..") && !a.StartsWith('/') && own.IsMatch(a) && !shared.Contains(a)))
        {
            string file = Path.Combine(root, entry.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                File.Delete(file);
                if (Path.GetDirectoryName(file) is string dir && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return (true, "");
    }

    internal static (bool Success, string Message) ConvertKind(int id, string? kind)
    {
        if (NotesApi.Get(id) is not Note note) return (false, NotFound);
        if (note.Kind == kind) return (true, "");
        (bool ok, string message) = (true, "");
        using (Events.Quiet()) (ok, message) = Commands.SetKind(id, kind);   // the converted event says it
        if (ok) Events.Act(note.WorkItemId, "converted", id, new() { ["from"] = Noun(note.Kind), ["to"] = Noun(kind), ["nid"] = id }, $"{Noun(note.Kind)} #n{id} -> {Noun(kind)}");
        return (ok, message);
    }

    private static string Noun(string? kind) => Events.Noun(kind);

    [GeneratedRegex(@"^(?:note|decision|bug) #n(?<id>\d+) -> subtask (?<number>\S+)$")]
    private static partial Regex PromotedEvent();

    [GeneratedRegex(@"^(?<text>.*?)\s+#n(?<id>\d+)$")]
    private static partial Regex EndsInNoteReference();

    /// <summary>A subtask line made from a note ends in <c>#nN</c>: the text without it, and the note's id (null when the line has no such ending).</summary>
    internal static (string Text, int? Note) SubtaskReference(string text) =>
        EndsInNoteReference().Match(text.TrimEnd()) is { Success: true } m && int.TryParse(m.Groups["id"].Value, out int id) ? (m.Groups["text"].Value, id) : (text, null);

    /// <summary>
    /// The notes of the work item that were promoted to a subtask which still exists: the subtask lines that end in the note's <c>#nN</c> (they survive renumbering),
    /// and, for lines made before that, the last <c>converted</c> event of each note, which names the subtask's number then.
    /// </summary>
    internal static IReadOnlyList<int> PromotedNotes(int workItemId)
    {
        if (WorkItemsApi.Get(workItemId) is not WorkItem item) return [];
        HashSet<string> numbers = [.. item.Subtasks.Select(s => s.Number)];
        Dictionary<int, string> last = [];
        foreach (WorkItemEvent e in WorkItemsApi.GetEvents(workItemId))
            if (e.Kind == "converted" && PromotedEvent().Match(e.Text) is { Success: true } m) last[int.Parse(m.Groups["id"].Value)] = m.Groups["number"].Value;
        HashSet<int> own = [.. NotesApi.GetForWorkItem(workItemId).Select(n => n.Id)];
        IEnumerable<int> referred = item.Subtasks.Select(s => SubtaskReference(s.Text).Note).OfType<int>().Where(own.Contains);
        return [.. last.Where(p => numbers.Contains(p.Value)).Select(p => p.Key).Concat(referred).Distinct().Order()];
    }

    /// <summary>The title a note is made with and keeps until someone writes another ("New note", "Decision", "Bug").</summary>
    internal static bool IsDefaultTitle(string title) => title.Trim() is var t && (t.Equals("New note", StringComparison.OrdinalIgnoreCase) || t.Equals("Decision", StringComparison.OrdinalIgnoreCase) || t.Equals("Bug", StringComparison.OrdinalIgnoreCase));

    /// <summary>The subtask's text: the note's title, or when that is still the default the first line of its text without its markdown lead.</summary>
    internal static string? SubtaskText(Note note)
    {
        string title = note.Title.Trim();
        if (title.Length > 0 && !IsDefaultTitle(title)) return title;
        foreach (string raw in note.Body.Split('\n'))
        {
            string line = raw.Trim();
            for (string next = MarkdownLead().Replace(line, "").Trim(); next != line; next = MarkdownLead().Replace(line, "").Trim()) line = next;
            if (line.Length > 0) return line.Length > MaxSubtaskText ? line[..MaxSubtaskText].TrimEnd() : line;
        }
        return null;
    }

    internal static (bool Success, string Message, string Number) ConvertToSubtask(int id) => NotesApi.Get(id) is Note note ? ConvertToSubtask(note) : (false, NotFound, "");

    internal static (bool Success, string Message, string Number) SaveAsSubtask(int id, string? body, string? title)
    {
        if (NotesApi.Get(id) is not Note note) return (false, NotFound, "");
        // what is being saved: never a plain note (#wi215 1.27). With no title the text's first line is the subtask's title (the text stays, as its description);
        // with nothing written the draft goes, unless it holds an attachment (#wi283): a pasted image is something written, so the draft stays as a plain note.
        Note saved = note with { Title = title?.Trim() is { Length: > 0 } t ? t : note.Title, Body = body?.Replace("\r\n", "\n") ?? note.Body };
        if (SubtaskText(saved) is not string text)
        {
            if (saved.Attachments.Count > 0) { (bool kept, string why, _) = Commands.SaveEdit(id, body, title); return (kept, why, ""); }
            (bool gone, string whyNot) = Delete(id);
            return (gone, whyNot, "");
        }
        if (title?.Trim() is not { Length: > 0 } && text != saved.Title) (title, saved) = (text, saved with { Title = text });
        (bool ok, string message, _) = Commands.SaveEdit(id, body, title);
        if (!ok) return (false, message, "");
        // promoted from what was just written: the notes held may not have read the file yet
        return ConvertToSubtask(saved);
    }

    private static (bool Success, string Message, string Number) ConvertToSubtask(Note note)
    {
        int id = note.Id;
        if (PromotedNotes(note.WorkItemId).Contains(id)) return (false, "That note is already a subtask", "");
        if (SubtaskText(note) is not string text) return (false, "Write something in the note first: its title or first line becomes the subtask", "");
        HashSet<string> had = [.. WorkItemsApi.Get(note.WorkItemId)?.Subtasks.Select(s => s.Number) ?? []];
        (bool ok, string message) = WorkItemsApi.AddSubtask(note.WorkItemId, $"{text} #n{id}");   // the line refers to the note, which keeps the rest of what was written
        if (!ok) return (false, message, "");
        string number = WorkItemsApi.Get(note.WorkItemId)?.Subtasks.LastOrDefault(s => !had.Contains(s.Number))?.Number ?? "";
        Events.Act(note.WorkItemId, "converted", id, new() { ["from"] = Noun(note.Kind), ["to"] = "subtask", ["subtask"] = number, ["nid"] = id }, $"{Noun(note.Kind)} #n{id} -> subtask {number}");   // the subtask line ends in #n<id>: one id on both sides
        return (true, "", number);
    }

    internal static (bool Success, string Message, int Id) ConvertSubtask(int workItemId, string number, string? kind, string by)
    {
        if (WorkItemsApi.Get(workItemId) is not WorkItem item) return (false, "That work item no longer exists", 0);
        if (item.Subtasks.FirstOrDefault(s => s.Number == number && !s.Number.StartsWith('#')) is not Subtask subtask) return (false, "That subtask no longer exists", 0);
        bool ok;
        string message;
        int id;
        using (Events.Quiet())   // one note-added and one converted below, not a created note and a title edit besides
        {
            (ok, message, id) = Commands.Create(workItemId, by, DateTime.Now, kind);
            if (!ok) return (false, message, 0);
            (ok, message) = Commands.SetTitle(id, subtask.Text);
            if (!ok) { Delete(id); return (false, message, 0); }   // no half a conversion: the new note goes
        }
        if (NotesApi.Get(id) is Note made) Events.Added(workItemId, id, made.Path, by);
        Events.Act(workItemId, "converted", id, new() { ["from"] = "subtask", ["to"] = Noun(kind), ["subtask"] = number, ["nid"] = id }, $"subtask {number} -> {Noun(kind)} #n{id}");
        return (true, "", id);
    }

    // ── #wi215 1.32: an entry leaves its work item ──

    /// <summary>
    /// A bug or a note made a subtask becomes a work item of its own: a Backlog item titled with the entry's line, with the note's text and "from #wi&lt;old&gt; #n&lt;id&gt;" as its description, in the
    /// item's features, labelled bug for a bug; the subtask is ticked (the bug resolved) in the old item. The note itself stays where it is. One <c>note-promoted</c> event on the old item
    /// (<c>bug #n12 -> #wi130</c>) and one <c>made-from-note</c> on the new (<c>#n12 of #wi123</c>).
    /// </summary>
    internal static (bool Success, string Message, int NewId) PromoteToWorkItem(int id, string by)
    {
        if (NotesApi.Get(id) is not Note note) return (false, NotFound, 0);
        if (WorkItemsApi.Get(note.WorkItemId) is not WorkItem item) return (false, "That work item no longer exists", 0);
        Subtask? subtask = PromotedNotes(note.WorkItemId).Contains(id) ? item.Subtasks.FirstOrDefault(s => SubtaskReference(s.Text).Note == id) : null;
        if (subtask is null && !note.IsBug) return (false, "Only a bug or a subtask is promoted to a work item", 0);
        if (SubtaskText(note) is not string title) return (false, "Write something in the entry first: its title or first line becomes the work item's title", 0);
        (bool ok, string message, int newId) = WorkItemsApi.CreateNew("Backlog", item.Features.Select(f => f.Path), [by], title: title);
        if (!ok) return (false, message, 0);
        string from = $"from #wi{note.WorkItemId} #n{id}";
        (ok, message) = WorkItemsApi.SetDescription(newId, (note.Body.Trim().Length > 0 ? note.Body.Trim() + "\n\n" : "") + from + "\n");
        if (ok && note.IsBug) (ok, message) = WorkItemsApi.SetLabel(newId, "bug");
        if (ok && subtask is { Done: false }) (ok, message) = WorkItemsApi.SetSubtaskDone(note.WorkItemId, subtask.Number, true);
        if (ok && subtask is null && note.ResolvedAt is null) (ok, message) = Commands.SetResolved(id, true);
        if (!ok) return (false, $"Work item #wi{newId} was created but finishing the promotion failed: {message}", newId);
        string noun = subtask is not null ? "subtask" : Noun(note.Kind);
        Events.Act(note.WorkItemId, "note-promoted", id, new() { ["to"] = newId, ["nid"] = id }, $"{noun} #n{id} -> #wi{newId}");
        Events.Act(newId, "made-from-note", id, new() { ["from"] = note.WorkItemId, ["nid"] = id }, $"#n{id} of #wi{note.WorkItemId}");
        return (true, "", newId);
    }

    /// <summary>
    /// Moves the note to another open work item: its file goes to that item's notes/ folder under the same number, and the files copied for it (&lt;attachments&gt;/wi&lt;old&gt;/n&lt;id&gt;/) go under
    /// the new item's number, renamed in its list. A <c>note-moved</c> event on the old item (<c>#n12 -> #wi130</c>), a <c>note-moved-in</c> on the new (<c>#n12 from #wi123</c>).
    /// A note made a subtask stays with its subtask. ponytail: another computer's sync reads the move as note-deleted + note-added (the files say so), which is right enough.
    /// </summary>
    internal static (bool Success, string Message) MoveToWorkItem(int id, int toItemId)
    {
        if (NotesApi.Get(id) is not Note note) return (false, NotFound);
        if (WorkItemsApi.Get(toItemId) is not WorkItem to) return (false, "That work item no longer exists");
        if (to.Archived) return (false, "Completed work items are archived: nothing moves into them");
        if (toItemId == note.WorkItemId) return (false, "The note is already in that work item");
        if (PromotedNotes(note.WorkItemId).Contains(id)) return (false, "A note made a subtask stays with its subtask");
        (string front, string body) = NoteFile.Split(OpenSpecStoreApi.ReadText(note.Path));
        NoteMeta meta = NoteFile.Meta(front);
        if (meta.Problem is not null) return (false, $"This note's {meta.Problem}; fix the file and try again");
        meta.Id = id;
        Regex own = new($@"^[^:]+/wi{note.WorkItemId}/n{id}/[^/]+$");   // a copy made for this note: <any attachments folder>/wi<item>/n<note>/<name>
        string Moved(string entry) => own.IsMatch(entry) ? entry.Replace($"/wi{note.WorkItemId}/n{id}/", $"/wi{toItemId}/n{id}/") : entry;
        if (meta.Attachments is { Count: > 0 } atts) meta.Attachments = [.. atts.Select(Moved)];
        (bool ok, string message) = OpenSpecStoreApi.WriteText(Path.Combine(to.Path, "notes", $"n{id}.md"), NoteFile.Compose(meta, body));
        if (ok) (ok, message) = OpenSpecStoreApi.DeleteFile(note.Path);
        if (!ok) return (ok, message);
        if (Commands.RootOf(note) is string root)
            foreach (string entry in note.Attachments.Where(a => !a.Contains("..") && !a.StartsWith('/') && own.IsMatch(a)))
            {
                string file = Path.Combine(root, entry.Replace('/', Path.DirectorySeparatorChar)), target = Path.Combine(root, Moved(entry).Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    if (!File.Exists(file)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(file, target, overwrite: false);
                    if (Path.GetDirectoryName(file) is string dir && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the note is moved; a copy left behind is found again by its old path at worst
            }
        Events.Act(note.WorkItemId, "note-moved", id, new() { ["to"] = toItemId, ["nid"] = id }, $"#n{id} -> #wi{toItemId}");
        Events.Act(toItemId, "note-moved-in", id, new() { ["from"] = note.WorkItemId, ["nid"] = id }, $"#n{id} from #wi{note.WorkItemId}");
        return (true, "");
    }
}
