using WorkItems.PublicDTOs;
using Notes.PublicDTOs;

namespace Notes;

/// <summary>
/// The only public type in this assembly. Notes live next to their work item in the change folder
/// (so they move with it when archived); ids are unique across the whole repository.
/// </summary>
public static class NotesApi
{
    // ── The notes as the host's cache reads them (the module keeps no cache of its own) ──
    /// <summary>
    /// Hands the module the host's cached read of the notes (<paramref name="current"/>) and the folders that read was assembled from (<paramref name="folders"/>, what the notes repair settles),
    /// for <see cref="GetAll"/> and the module's own rules. Null = read every notes folder afresh on every call.
    /// </summary>
    public static void UseNotes(Func<NotesRead>? current, Func<IReadOnlyList<NotesFolderRead>>? folders, Func<int, IReadOnlyList<Note>>? forWorkItem = null)
    {
        NotesModule.Reader = current;
        NotesModule.Folders = folders;
        NotesModule.ForItem = forWorkItem;
    }

    /// <summary>
    /// One change's notes/ folder read from disk now (nothing is kept). <paramref name="known"/> (by file name): what the host's persisted index holds of a note with its content hash; a note whose
    /// look moved and whose text hashes the same is taken from it, not parsed (#wi254 2.19: a checkout).
    /// </summary>
    public static NotesFolderRead ReadFolder(string notesDir, int workItemId, NotesFolderRead? before = null, Func<string, (SavedNote Saved, long Hash)?>? known = null) => Queries.ReadFolder(notesDir, workItemId, before, known);

    /// <summary>The content hash of the note file at <paramref name="path"/> as it is now: what the host's persisted index keeps of each note (#wi254 2.19).</summary>
    public static long HashOf(string path) => Queries.HashOf(path);

    /// <summary>
    /// Hands the module the host's reader of a note's body (#wi254 C8b: notes hold headers only): it answers from the persisted index or the bodies read last, or null to have the file read.
    /// Null = every <see cref="Note.Body"/> reads the note's file.
    /// </summary>
    public static void UseBodies(Func<Note, string?>? bodies) => NotesModule.Bodies = bodies;

    /// <summary>The body of the note file at <paramref name="path"/> as it is now (the text after the frontmatter); "" when there is no such file.</summary>
    public static string ReadBody(string path) => Queries.BodyFromFile(path);

    /// <summary>
    /// One change's notes/ folder read from disk for the host's persisted index, a file at a time (#wi254 C8b: file to row, nothing kept): for each note file, what the index keeps of it, the note's
    /// header, its body and its content hash (<see cref="HashOf"/>), handed to <paramref name="row"/> and let go. Returns how many files were read.
    /// </summary>
    public static int Stream(string notesDir, int workItemId, Action<SavedNote, Note, string, long> row, Func<string, bool>? only = null) => Queries.Stream(notesDir, workItemId, row, only);

    /// <summary>A folder read made again from what the persisted index kept (<see cref="Saved"/>), with no file opened: the same notes, owned by <paramref name="workItemId"/>.</summary>
    public static NotesFolderRead Restore(IReadOnlyList<SavedNote> saved, int workItemId) => Queries.Restore(saved, workItemId);

    /// <summary>The work item's number moved (a provisional one): the folder read stays, its notes now belong to the new number.</summary>
    public static bool Rebind(NotesFolderRead folder, int workItemId) => Queries.Rebind(folder, workItemId);

    /// <summary>
    /// The folders read as one set of notes, as the files are, and the highest number seen. Writes nothing (#wi254 C4: readers never write): <see cref="NotesRead.Unsettled"/> names the files
    /// the repair (<see cref="RepairDuplicateIds"/>, a command of the host's board writer) would change.
    /// </summary>
    public static NotesRead Settle(IReadOnlyList<NotesFolderRead> folders) => Queries.Settle(folders);

    public static IReadOnlyList<Note> GetAll() => Queries.GetAll();
    /// <summary>One item's notes: from the host's cache of that item's folder when it installed one (nothing of the other items is read), else from all the notes.</summary>
    public static IReadOnlyList<Note> GetForWorkItem(int workItemId) => NotesModule.ForItem?.Invoke(workItemId) ?? Queries.GetAll().Where(n => n.WorkItemId == workItemId).ToList();
    /// <summary>
    /// Settles note ids used twice (two branches or computers each made a note offline, then merged): the note created first keeps its id, every other
    /// one takes a number from the shared counter with its frontmatter and its own #nN references rewritten, and a <c>renumbered</c> event is recorded on its work item; a frontmatter id that
    /// disagrees with its file name takes the file name's number. A command: the host runs it in its board writer, a read never does (#wi254 C4). Returns the renumberings made (empty: nothing to do, nothing written).
    /// </summary>
    public static IReadOnlyList<(int OldId, int NewId, string Path)> RepairDuplicateIds() => Queries.RepairDuplicateIds();
    /// <summary>The note of this number: a held one, else an archived item's, read from the host's index database when asked (#wi254 2.18, see <see cref="UseArchived"/>).</summary>
    public static Note? Get(int id) => Queries.GetAll().FirstOrDefault(n => n.Id == id) ?? NotesModule.Archived?.Invoke(id);

    /// <summary>Hands the module the host's reader of a note no read holds (an archived item's, #wi254 2.18); null = the notes held are all there is.</summary>
    public static void UseArchived(Func<int, Note?>? archived) => NotesModule.Archived = archived;

    /// <summary>The folder read made thin (#wi254 2.18): an archived item's notes folder keeps only what the numbering needs; its notes are read when asked.</summary>
    public static NotesFolderRead Thin(NotesFolderRead folder) => Queries.Thin(folder);

    /// <summary>The thin folders the notes repair must have read whole (they hold a number used twice, or a misnamed note); the others stay thin.</summary>
    public static IReadOnlyList<NotesFolderRead> ToExpand(IReadOnlyList<NotesFolderRead> folders) => Queries.ToExpand(folders);

    /// <summary>Finds [[doc]], #wiN and #nN references in the text, in order, each once.</summary>
    public static IReadOnlyList<NoteLink> ResolveLinks(string text) => Queries.ResolveLinks(text);

    /// <summary>The references of the text, each once, resolved by the caller's lookups (a host's index): nothing is read here.</summary>
    public static IReadOnlyList<NoteLink> ResolveLinks(string text, Func<int, bool> noteExists, Func<int, bool> itemExists, Func<string, bool> docExists) =>
        Queries.ResolveLinks(text, noteExists, itemExists, docExists);

    /// <summary>The files a [[doc]] reference may name, relative to the repository's root: the path and path.md, in the root and under docs/.</summary>
    public static IReadOnlyList<string> DocCandidates(string path) => Queries.DocCandidates(path);

    public static (bool Success, string Message, int Id) Create(int workItemId, string by) => Commands.Create(workItemId, by, DateTime.Now);

    /// <summary>Like the two-argument form, but the note's created time (frontmatter <c>created</c>) is <paramref name="created"/>.</summary>
    public static (bool Success, string Message, int Id) Create(int workItemId, string by, DateTime created) => Commands.Create(workItemId, by, created);
    /// <summary>Like the three-argument form, with a kind: <see cref="NoteKinds.Decision"/> for a decision (titled "Decision"), null for an ordinary note.</summary>
    public static (bool Success, string Message, int Id) Create(int workItemId, string by, DateTime created, string? kind) => Commands.Create(workItemId, by, created, kind);
    /// <summary>Makes the note a decision (<see cref="NoteKinds.Decision"/>) or an ordinary note again (null); only the frontmatter <c>kind</c> changes.</summary>
    public static (bool Success, string Message) SetKind(int id, string? kind) => Commands.SetKind(id, kind);
    /// <summary>Marks a bug resolved (frontmatter <c>resolvedAt</c> = now) or open again; only that key changes.</summary>
    public static (bool Success, string Message) SetResolved(int id, bool resolved) => Commands.SetResolved(id, resolved);
    public static (bool Success, string Message) SaveBody(int id, string body) => Commands.SaveBody(id, body);

    /// <summary>Deletes the note's file, and the attachment files copied for it unless another note lists them too.</summary>
    public static (bool Success, string Message) Delete(int id) => Conversions.Delete(id);
    /// <summary>Makes the note a decision, a bug or an ordinary note (null) like <see cref="SetKind"/>, and records a <c>converted</c> event (nothing when the kind is already that).</summary>
    public static (bool Success, string Message) ConvertKind(int id, string? kind) => Conversions.ConvertKind(id, kind);
    /// <summary>
    /// Adds a subtask to the note's work item from the note's title (when the title is still the default, "New note" or "Decision": the first line of its text),
    /// and records a <c>converted</c> event; the note stays exactly as it is. Number is the new subtask's. A note with neither, or one already promoted
    /// (see <see cref="PromotedNotes"/>), is refused.
    /// </summary>
    public static (bool Success, string Message, string Number) ConvertToSubtask(int id) => Conversions.ConvertToSubtask(id);
    /// <summary>
    /// What Add entry's Subtask saves (#wi215 n995): the note's text and title as <see cref="SaveEdit"/> writes them, then the note promoted to a subtask from that text, in one command.
    /// </summary>
    public static (bool Success, string Message, string Number) SaveAsSubtask(int id, string? body, string? title) => Conversions.SaveAsSubtask(id, body, title);
    /// <summary>The subtask line a note makes: its title, or while that is still the default its text's first line without its markdown lead; null when nothing is written.</summary>
    public static string? SubtaskText(Note note) => Conversions.SubtaskText(note);
    /// <summary>
    /// Makes a note (a decision for <see cref="NoteKinds.Decision"/>) of the work item's subtask: titled with its text, dated now, by <paramref name="by"/>;
    /// the subtask stays, and a <c>converted</c> event is recorded. Id is the new note's.
    /// </summary>
    public static (bool Success, string Message, int Id) ConvertSubtask(int workItemId, string number, string? kind, string by) => Conversions.ConvertSubtask(workItemId, number, kind, by);
    /// <summary>A subtask line made from a note ends in its <c>#nN</c>: the text without it, and the note's id (null when the line has no such ending).</summary>
    public static (string Text, int? Note) SubtaskReference(string subtaskText) => Conversions.SubtaskReference(subtaskText);
    /// <summary>The notes of the work item that were promoted to a subtask which still exists (a subtask line ending in the note's <c>#nN</c>, or a <c>converted</c> event naming it).</summary>
    public static IReadOnlyList<int> PromotedNotes(int workItemId) => Conversions.PromotedNotes(workItemId);
    /// <summary>
    /// #wi215 1.32: a bug or a note made a subtask becomes a work item of its own (Backlog, the entry's line as title, the note's text and "from #wi&lt;old&gt; #n&lt;id&gt;" as description, the item's
    /// features, label bug for a bug), and is ticked or resolved in the old item; the note stays. Events <c>note-promoted</c> (old item) and <c>made-from-note</c> (new). NewId is the new item's.
    /// </summary>
    public static (bool Success, string Message, int NewId) PromoteToWorkItem(int id, string by) => Conversions.PromoteToWorkItem(id, by);
    /// <summary>#wi215 1.32: moves the note (file and the files copied for it) to another open work item, keeping its number; events <c>note-moved</c> (old item) and <c>note-moved-in</c> (new). A note made a subtask is refused.</summary>
    public static (bool Success, string Message) MoveToWorkItem(int id, int toWorkItemId) => Conversions.MoveToWorkItem(id, toWorkItemId);
    /// <summary>
    /// Turns the note's unticked checkboxes (<c>- [ ] text</c>, outside code blocks) into subtasks of its work item, each once: the line stays in the
    /// note with " (created subtask)" appended. Created lists the new subtask numbers; nothing is written when nothing qualified.
    /// </summary>
    public static (bool Success, string Message, IReadOnlyList<string> Created) PromoteSubtasks(int noteId) => Commands.PromoteSubtasks(noteId);
    /// <summary>
    /// What the note editor saves, as one command: the text and the title (each null when unchanged) written once, then <see cref="PromoteSubtasks"/> on the text.
    /// The note is read once. Created lists the subtasks made from its checkboxes.
    /// </summary>
    public static (bool Success, string Message, IReadOnlyList<string> Created) SaveEdit(int id, string? body, string? title) => Commands.SaveEdit(id, body, title);

    public static (bool Success, string Message) AddManualLink(int id, string link) => Commands.AddManualLink(id, link);
    public static (bool Success, string Message) SetLinkedCommits(int id, IEnumerable<string> hashes) => Commands.SetLinkedCommits(id, hashes);

    /// <summary>Copies the file under local/task-tracking/wi&lt;item&gt;/n&lt;note&gt;/, git-ignores local/, and lists it in the note's attachments.</summary>
    public static (bool Success, string Message) AttachFile(int id, string sourcePath) => Commands.AttachFile(id, sourcePath);
    /// <summary>
    /// Sets the repository-relative folder this project's attachments are copied to (the host calls it for every open project; null or empty =
    /// local/task-tracking). Files still go under wi&lt;item&gt;/n&lt;note&gt;/ in it, and the folder is git-ignored.
    /// </summary>
    public static void SetAttachmentsDir(string repoRoot, string? dir) => Commands.SetAttachmentsDir(repoRoot, dir);

    /// <summary>The absolute folder the repository's attachments go to right now (what <see cref="SetAttachmentsDir"/> last set, else local/task-tracking under the repository).</summary>
    public static string AttachmentsRoot(string repoRoot) => Commands.AttachmentsRoot(repoRoot);

    /// <summary>
    /// Whether a folder may be the attachments folder: Dir is it tidied (forward slashes, no trailing slash; empty gives local/task-tracking), Message says why not.
    /// Refused: outside the repository (rooted, a drive, "..") , the repository itself, inside openspec/, names a folder cannot have.
    /// </summary>
    public static (bool Ok, string Dir, string Message) CheckAttachmentsDir(string? dir) => AttachmentsFolder.Check(dir);

    /// <summary>How many files the repository-relative folder holds, below it too, not counting what a link (junction, symlink) leads to; 0 when it does not exist or is not allowed.</summary>
    public static int CountAttachmentFiles(string repoRoot, string dir) => AttachmentsFolder.Count(repoRoot, dir);

    /// <summary>
    /// Moves every file under <paramref name="fromDir"/> to the same place under <paramref name="toDir"/> (both repository-relative), then points the notes' attachments entries
    /// and the link targets in note bodies and descriptions (open and archived items) to the new place. Never overwrites: a file with the same bytes is dropped, another with the
    /// same name is kept beside it as name-2. Links (junctions, symlinks) are not followed. Refused, changing nothing, when the folders are the same or one holds the other, when a
    /// folder is not allowed (<see cref="CheckAttachmentsDir"/>) or is, or lies below, a link. A missing <paramref name="fromDir"/> is a success with nothing done. Safe to run
    /// again after an interruption. Records no worklog event. Run it with the repository current (the app calls it inside <c>Workspace.In</c>); the caller then sets the new folder
    /// (<see cref="SetAttachmentsDir"/>). Git-ignores <paramref name="toDir"/> like attaching does.
    /// </summary>
    public static AttachmentsMoveResult MoveAttachments(string repoRoot, string fromDir, string toDir) => AttachmentsFolder.Move(repoRoot, fromDir, toDir);

    /// <summary>The project's old one-folder key as openspec/config.yaml names it (<c>x-rtm.filesDir</c>, tidied; plans and images were inside it), or null when the project has none or the value is not allowed. Still read, never written.</summary>
    public static string? ProjectFilesDir(string repoRoot) => AttachmentsFolder.ProjectFilesDir(repoRoot);

    /// <summary>The project's plans folder as openspec/config.yaml names it (<c>x-rtm.plansDir</c>, tidied), or null when the project has none or the value is not allowed.</summary>
    public static string? ProjectPlansDir(string repoRoot) => AttachmentsFolder.ProjectPlansDir(repoRoot);

    /// <summary>
    /// Moves a folder of plans like <see cref="MoveAttachments"/> moves the attachments (same rules: nothing overwritten, a file with the same bytes dropped, another kept as name-2,
    /// links not followed, refused for a folder that is or lies below a link, safe to repeat), and rewrites the references: every work item's plan (and linked documents), open or archived,
    /// and the <c>[[doc]]</c> links and markdown link targets in note bodies and descriptions that name the old folder. Links inside a moved plan are not touched (what it links to beside
    /// it moved with it). Nothing is git-ignored and git is not run: the files are moved as plain files.
    /// </summary>
    public static AttachmentsMoveResult MovePlans(string repoRoot, string fromDir, string toDir) => AttachmentsFolder.Move(repoRoot, fromDir, toDir, plans: true);

    /// <summary>#wi260: every attachment the work item names, in order: each note's attachments entries (files or http(s) links) with the note's id, then the description's links into the attachments folder's wi&lt;item&gt;/ (note null).</summary>
    public static IReadOnlyList<(string Entry, int? Note)> AttachmentsOf(string repoRoot, int workItemId) => ItemAttachments.Of(repoRoot, workItemId);

    /// <summary>
    /// #wi260: the file of one of the item's attachments, for serving it: <paramref name="path"/> (repository-relative, absolute, or a file name the item's attachments name once) must be named by
    /// the item (<see cref="AttachmentsOf"/>) and lie inside &lt;attachments folder&gt;/wi&lt;item&gt;/ with no link on the way; anything else is refused with the item's attachments listed.
    /// </summary>
    public static AttachmentFile ResolveAttachment(string repoRoot, int workItemId, string path) => ItemAttachments.Resolve(repoRoot, workItemId, path);

    /// <summary>Stores pasted data (e.g. a clipboard image) exactly like <see cref="AttachFile"/>.</summary>
    public static (bool Success, string Message) AttachBytes(int id, string fileName, byte[] bytes) => Commands.AttachBytes(id, fileName, bytes);

    /// <summary>
    /// Saves pasted bytes (an image pasted into a work item's description) as &lt;attachments folder&gt;/wi&lt;item&gt;/&lt;fileName&gt; of that repository, never overwriting
    /// (a -2 suffix), git-ignoring the folder like note attachments. No note is made; Message is the repository-relative path (forward slashes) on success.
    /// </summary>
    public static (bool Success, string Message) AttachItemImage(string repoRoot, int workItemId, string fileName, byte[] bytes) => Commands.AttachItemImage(repoRoot, workItemId, fileName, bytes);

    /// <summary>Rewrites the note's first "# " heading (adds one when the body has none); a blank title is refused.</summary>
    public static (bool Success, string Message) SetTitle(int id, string title) => Commands.SetTitle(id, title);
    public static (bool Success, string Message) AttachLink(int id, string url) => Commands.AttachLink(id, url);
    public static (bool Success, string Message) RemoveAttachment(int id, string entry) => Commands.RemoveAttachment(id, entry);

    /// <summary>Marks an agent's note as reviewed (frontmatter reviewedAt = now).</summary>
    public static (bool Success, string Message) MarkReviewed(int id) => Commands.MarkReviewed(id);

    /// <summary>An agent wrote this note: frontmatter agentBy = <paramref name="agent"/>, agentAt = now.</summary>
    public static (bool Success, string Message) StampAgent(int id, string agent) => Commands.StampAgent(id, agent);

    // ── The rules every caller shares (the app, an agent's tool call) ──

    /// <summary>Why a draft cannot be written (no body, an unknown kind, an attachment that is not an http(s) link), or null.</summary>
    public static string? CheckDraft(NoteDraft draft) => Writing.Check(draft);

    /// <summary>
    /// Writes a note of the work item by <paramref name="who"/> from text alone: the kind lower-cased and checked, the title (given, "Decision", or the first line of the body, cut to 80), a heading unless the body has its own,
    /// the links, the commits (<paramref name="knownCommits"/> names the ones the repository's history has; the rest get a warning), http(s) attachments, unticked checkboxes turned into subtasks; the note and the item are signed as <paramref name="who"/>.
    /// </summary>
    public static WrittenNote Write(int workItemId, string who, NoteDraft draft, Func<IReadOnlyList<string>, IReadOnlyList<string>>? knownCommits = null) => Writing.Write(workItemId, who, draft, knownCommits);

    /// <summary>
    /// An item ends without being done (see <see cref="WorkItems.WorkItemsApi.ParseResolution"/>): hidden with its status kept, the resolution logged, and a decision note written titled by it, with <paramref name="why"/> as its body.
    /// </summary>
    public static ResolvedItem Resolve(int workItemId, Resolution resolution, string? why, string who) => Writing.Resolve(workItemId, resolution, why, who);

    /// <summary>The item's events and notes as one feed, newest first; a note comes before the events it was written with when they share a moment. The one list the worklog page and an agent's read show.</summary>
    public static IReadOnlyList<WorklogEntry> GetWorklog(int workItemId) => Feed.Worklog(workItemId);

    /// <summary>The ids of the items that changed from one day to another, both included, by local day (with times: the exact window): by their files, their creation, or an event or note in their worklog.</summary>
    public static IReadOnlySet<int> ChangedIn(IReadOnlyList<WorkItem> items, DateOnly from, DateOnly to, TimeOnly? fromTime = null, TimeOnly? toTime = null) => Feed.ChangedIn(items, from, to, fromTime, toTime);

    /// <summary>
    /// Settles numbers used twice, one way for every caller: a work item that shares its number with an earlier one is renumbered (unless <paramref name="items"/> is false, for a caller that knows no change folder moved)
    /// and gets a note by <paramref name="by"/> saying so; then notes that share a number are renumbered. Returns what changed (nothing is written when nothing is duplicated).
    /// </summary>
    public static DuplicateRepairs RepairDuplicates(bool items = true, string by = "App") => Feed.RepairDuplicates(items, by);

    /// <summary>A word about where plans go when the project has a plans folder and the plan is linked from somewhere else; null when there is none to say.</summary>
    public static string? PlanFolderWarning(string plan) => Feed.PlanFolderWarning(plan);

    /// <summary>Puts a conflict the sync settled on its work item: an event for a changed field of .openspec.yaml or tasks.md, a note holding the dropped text for any other file. False when it could not be recorded.</summary>
    public static bool RecordSyncConflict(int workItemId, string file, string path, string what, string kept, string dropped, bool droppedHere) =>
        Feed.RecordSyncConflict(workItemId, file, path, what, kept, dropped, droppedHere);

    /// <summary>Records on the work item that a git merge's conflict markers were repaired, with what was kept and dropped.</summary>
    public static void RecordRepairedConflict(int workItemId, string file, string path, string what, string kept, string dropped, bool fromGit) =>
        Feed.RecordRepairedConflict(workItemId, file, path, what, kept, dropped, fromGit);

    /// <summary>Records on the work item an attachment (the sync's path, wi&lt;id&gt;/name) that changed on both computers; false when the path names no work item that exists.</summary>
    public static bool RecordAttachmentConflict(string attachmentPath) => Feed.RecordAttachmentConflict(attachmentPath);

    /// <summary>The note files as the board's replay reads and writes them (#wi246): pass to WorkItemsApi.SeedBoardEvents and ReplayBoard; the host adds the folder hooks.</summary>
    public static WorkItems.PublicDTOs.ReplayHooks ReplayHooks() => ReplayFiles.Hooks();
}
