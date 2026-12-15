using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;

namespace Notes;

/// <summary>What a work item's history is made of (its events and its notes) and what repairs and records touch both: the feed, the changed period, duplicate numbers, sync conflicts.</summary>
internal static class Feed
{
    /// <summary>The item's events and notes as one feed, newest first; at one moment the later entry comes first, and a note after the events that were written with it.</summary>
    internal static IReadOnlyList<WorklogEntry> Worklog(int id)
    {
        IReadOnlyList<WorkItemEvent> events = WorkItemsApi.GetEvents(id);
        // a note's own add and edits are events for the replay; the worklog shows the note itself, once
        List<WorklogEntry> feed = [.. events.Select((e, i) => new WorklogEntry(e.At, e.By, e.Kind, e.Text, null, i, 0)).Where(e => e.Kind is not ("note-added" or "note-edited") && !IsDiscardedDraft(e))];
        // #wi215 1.37: a note whose text or title was edited on a later day than it was written shows at its last such edit; its writing stays on its own day as its note-added event
        Dictionary<int, DateTime> edited = [];
        Dictionary<int, int> added = [];
        for (int i = 0; i < events.Count; i++)
        {
            WorkItemEvent e = events[i];
            if (e.Kind is not ("note-added" or "note-edited") || NoteOf(e.Text) is not (int note, string what)) continue;
            if (e.Kind == "note-added") added[note] = i;
            else if ((what is "text edited" or "edited" || what.StartsWith("titled ", StringComparison.Ordinal)) && (!edited.TryGetValue(note, out DateTime last) || e.At > last)) edited[note] = e.At;
        }
        foreach (Note n in NotesApi.GetForWorkItem(id).OrderBy(n => n.Id))
        {
            if (edited.TryGetValue(n.Id, out DateTime at) && at.Date > n.Created.Date)
            {
                if (added.TryGetValue(n.Id, out int i)) feed.Add(new WorklogEntry(n.Created, events[i].By, "note-added", $"n{n.Id}: {n.Title}", null, i, 0));   // named by its title now
                feed.Add(new WorklogEntry(at, n.By, "note", n.Title, n, -1, 0));
            }
            else feed.Add(new WorklogEntry(n.Created, n.By, "note", n.Title, n, -1, 0));
        }
        return [.. feed.Select((f, i) => f with { Order = i }).OrderByDescending(f => f.At).ThenByDescending(f => f.Order)];
    }

    /// <summary>#wi283: a draft that was left with nothing written is deleted again (its tombstone stays in the log for the sync); it never shows in the feed. It is told by the default title it still has.</summary>
    private static bool IsDiscardedDraft(WorklogEntry e) => e.Kind == "note-deleted" && NoteOf(e.Text) is (_, string title) && Conversions.IsDefaultTitle(title);

    /// <summary>A note event's text, <c>n7: text edited</c>, as the note and what it says (<c>text edited</c>, <c>titled "…"</c>, <c>edited</c> for a file edited elsewhere, a link, a stamp...).</summary>
    private static (int Note, string What)? NoteOf(string say)
    {
        int colon = say.IndexOf(": ", StringComparison.Ordinal);
        return colon > 1 && say[0] == 'n' && int.TryParse(say.AsSpan(1, colon - 1), out int note) ? (note, say[(colon + 2)..]) : null;
    }

    /// <summary>The items that changed in the period: by their own files, their creation, or an event or note of their worklog.</summary>
    internal static IReadOnlySet<int> ChangedIn(IReadOnlyList<WorkItem> items, DateOnly from, DateOnly to, TimeOnly? fromTime, TimeOnly? toTime)
    {
        ILookup<int, DateTime> notes = Queries.CreatedByItem();   // the archived items' notes too (not held, #wi254 2.18)
        return WorkItemsApi.ChangedIn(items, i => WorkItemsApi.GetEvents(i.Id).Select(e => e.At).Concat(notes[i.Id]), from, to, fromTime, toTime,
            i => WorkItemsApi.GetEvents(i.Id).Any(e => e.Kind == "created"));
    }

    /// <summary>
    /// Settles numbers used twice, the way every caller does it: the later change is renumbered and gets a note saying so; then notes numbered twice (after the work items, whose numbers they belong to).
    /// <paramref name="items"/> false skips the work items (a caller that knows no change folder moved).
    /// </summary>
    internal static DuplicateRepairs RepairDuplicates(bool items, string by)
    {
        List<RenumberedItem> repaired = [];
        if (items)
            foreach ((int oldId, int newId, string folder) in WorkItemsApi.ResolveDuplicateIds())
            {
                (bool ok, string _, int noteId) = Commands.Create(newId, by, DateTime.Now);
                if (ok && Commands.SetTitle(noteId, $"Renumbered from #wi{oldId}").Success)
                    Commands.SaveBody(noteId, $"Two changes carried the number #wi{oldId}. This one ({folder}) was created later, so it is now #wi{newId}. Anything that refers to #wi{oldId} means the other change.\n");
                repaired.Add(new(oldId, newId, folder));
            }
        return new(repaired, [.. Queries.RepairDuplicateIds().Select(r => new RenumberedNote(r.OldId, r.NewId, r.Path))]);
    }

    /// <summary>A project with a plans folder (<c>x-rtm.plansDir</c>, or &lt;old files folder&gt;/plans) keeps its plans there: a plan linked from anywhere else is linked, with a word about where plans go.</summary>
    internal static string? PlanFolderWarning(string plan)
    {
        if (OpenSpecStoreApi.RepoRoot is not string root) return null;
        string? configured = AttachmentsFolder.ProjectPlansDir(root) ?? (AttachmentsFolder.ProjectFilesDir(root) is string files ? files + "/plans" : null);
        if (configured is null) return null;
        string folder = configured + "/";
        return plan.Trim().Replace('\\', '/').StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"This project keeps its plans in {folder} (see openspec/REPO-TASKS.md): the plan was linked where you wrote it; write new plans there.";
    }

    // ── sync conflicts: the side that lost is never gone ──

    private static string Whose(bool droppedHere) => droppedHere ? "this computer's change" : "another computer's change";

    private static string Clip(string text)
    {
        string one = string.Join(" / ", text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return one.Length <= 120 ? one : one[..117] + "...";
    }

    private static int LongestRun(string text, char c)
    {
        int best = 0, run = 0;
        foreach (char x in text) { run = x == c ? run + 1 : 0; best = Math.Max(best, run); }
        return best;
    }

    /// <summary>
    /// Puts a conflict the sync settled on its item: an event for a changed field (.openspec.yaml, tasks.md), a note for lost text (any other file), carrying the dropped text in full.
    /// <paramref name="file"/> is the path inside the change folder, <paramref name="path"/> the board-relative path the conflict was found at, <paramref name="what"/> what changed.
    /// </summary>
    internal static bool RecordSyncConflict(int itemId, string file, string path, string what, string kept, string dropped, bool droppedHere)
    {
        bool field = file is ".openspec.yaml" or "tasks.md" && kept != "deleted";
        if (field)
            return WorkItemsApi.LogEvent(itemId, "sync-conflict", $"{(what == path ? file : what)}: kept \"{Clip(kept)}\", dropped \"{Clip(dropped)}\" ({Whose(droppedHere)})").Success;

        (bool ok, _, int noteId) = Commands.Create(itemId, "Sync", DateTime.Now);
        if (!ok) return false;
        string where = what == path ? "" : ", " + what;
        Commands.SetTitle(noteId, $"Sync conflict: {file}{where}");
        string fence = new('`', Math.Max(3, LongestRun(dropped, '`') + 1));
        string keptText = kept == "deleted" ? "the deletion" : $"the text now in `{file}`";
        bool saved = Commands.SaveBody(noteId, $"Two computers changed the same place in `{file}` ({what}). The sync kept {keptText} and dropped {Whose(droppedHere)}; the text it dropped is here in full.\n\n{fence}\n{dropped.Replace("\r\n", "\n").TrimEnd('\n')}\n{fence}\n").Success;
        Commands.StampAgent(noteId, "Sync");   // marked like an agent's note: it stands out until the user has looked at it
        return saved;
    }

    /// <summary>A conflict a git merge left as markers and the board's own merge settled: one event on the item saying what was kept and dropped, and how the winner was chosen.</summary>
    internal static void RecordRepairedConflict(int itemId, string file, string path, string what, string kept, string dropped, bool fromGit)
    {
        string how = fromGit ? "the commit that is newer won" : "git's sides were not available, so the first side won";
        WorkItemsApi.LogEvent(itemId, "sync-conflict", $"{(what == path ? file : what)}: kept \"{Clip(kept)}\", dropped \"{Clip(dropped)}\" (conflict markers from a git merge were repaired; {how})");
    }

    /// <summary>An attachment changed on both computers: one event on the item that owns it (the sync's path is wi&lt;id&gt;/name); false when the path names no work item that exists.</summary>
    internal static bool RecordAttachmentConflict(string attachmentPath)
    {
        string[] parts = attachmentPath.Split('/', 2);
        if (parts.Length != 2 || !parts[0].StartsWith("wi", StringComparison.Ordinal) || !int.TryParse(parts[0].AsSpan(2), out int id)) return false;
        if (WorkItemsApi.GetEverything().All(w => w.Id != id)) return false;
        return WorkItemsApi.LogEvent(id, "sync-conflict", $"attachment {parts[1]}: the newer copy was kept, the other is in the trash").Success;
    }
}
