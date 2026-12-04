using System.Text.RegularExpressions;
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

    /// <summary>The subtask's text: the note's title, or when that is still the default the first line of its text without its markdown lead.</summary>
    internal static string? SubtaskText(Note note)
    {
        string title = note.Title.Trim();
        if (title.Length > 0 && !title.Equals("New note", StringComparison.OrdinalIgnoreCase) && !title.Equals("Decision", StringComparison.OrdinalIgnoreCase) && !title.Equals("Bug", StringComparison.OrdinalIgnoreCase)) return title;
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
        (bool ok, string message, _) = Commands.SaveEdit(id, body, title);
        if (!ok) return (false, message, "");
        // promoted from what was just written: the notes held may not have read the file yet
        return ConvertToSubtask(note with { Title = title?.Trim() is { Length: > 0 } t ? t : note.Title, Body = body?.Replace("\r\n", "\n") ?? note.Body });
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
}
