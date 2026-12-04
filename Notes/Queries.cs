using System.Globalization;
using System.Text.RegularExpressions;
using Notes.BusinessRules;
using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;

namespace Notes;

internal static partial class Queries
{
    /// <summary>All notes: from the host's cache when it installed one (see NotesApi.UseNotes), else read afresh. Reading writes nothing (see <see cref="Settle"/>).</summary>
    internal static IReadOnlyList<Note> GetAll() => Cached().Notes;

    /// <summary>The notes and the highest note number seen anywhere: from the host's cache when it installed one, else read afresh.</summary>
    private static NotesRead Cached() => NotesModule.Reader?.Invoke() ?? Settle(ReadFolders());

    /// <summary>Every change's notes/ folder read from disk now, nothing kept.</summary>
    private static List<NotesFolderRead> ReadFolders()
    {
        lock (OpenSpecStoreApi.StepsGate)   // never mid-way through a merge: see StepsGate
        {
            List<NotesFolderRead> folders = [];
            foreach (WorkItem wi in WorkItemsApi.GetEverything())   // the archived items' notes too (their heads name the folder)
                if (Directory.Exists(Path.Combine(wi.Path, "notes"))) folders.Add(ReadFolder(Path.Combine(wi.Path, "notes"), wi.Id));
            return folders;
        }
    }

    /// <summary>One note file as read: its header only (#wi254 C8b: the body is not kept; its title, which may come from the body's first heading, is worked out as it is read).</summary>
    internal sealed class Raw
    {
        internal Raw(string file, int workItemId, int fileNumber, NoteMeta meta, string? title, string body, string stamp, DateTime created, DateTime modified)
        {
            (Dir, Name, WorkItemId, FileNumber, Meta, MetaId, Problem, Stamp, Created, Modified) = (NotePath.Folder(file), NotePath.Name(file), workItemId, fileNumber, meta, meta.Id, meta.Problem, stamp, created, modified);
            Title = title ?? NoteFile.Title(meta.Title, body, Id);
        }

        /// <summary>The file's folder (one string shared by the folder's notes, #wi254 2.18) and name.</summary>
        internal string Dir, Name;
        internal string File => NotePath.Join(Dir, Name);
        internal int WorkItemId, FileNumber;
        /// <summary>The frontmatter as parsed, until the note is built from it (#wi254 2.18: then let go; the note holds what it says, the raw its numbers and problem).</summary>
        internal NoteMeta? Meta;
        internal int MetaId;
        internal string? Problem;
        /// <summary>The title as the file gives it (the frontmatter's, else the body's first heading, else the number), without the frontmatter's problem.</summary>
        internal string Title;
        internal string Stamp;
        internal DateTime Created, Modified;
        internal int Id => FileNumber > 0 ? FileNumber : MetaId;
    }

    /// <summary>
    /// The notes repair (a command: the host runs it in its board writer, #wi254 C4): the folders as the host's index holds them (else read now) are settled on disk (see <see cref="Repair"/>).
    /// Returns the renumberings made; empty, with nothing written, when the notes were settled.
    /// </summary>
    internal static IReadOnlyList<(int OldId, int NewId, string Path)> RepairDuplicateIds()
    {
        lock (OpenSpecStoreApi.StepsGate)   // never mid-way through a merge: see StepsGate
            return Repair(NotesModule.Folders?.Invoke() ?? ReadFolders());
    }

    /// <summary>A note whose frontmatter did not parse shows its title (from the body) followed by why, so the warning is where the user looks first.</summary>
    private static string WithProblem(string title, string? problem) => problem is null ? title : $"{title} - {problem}";

    private static List<Note> BuildNotes(List<Raw> raws) =>
        [.. raws.Select(r => Build(r))];

    private static (Raw, Note) Built(Raw r) => (r, Build(r));

    /// <summary>The note of a raw that still holds its frontmatter; the raw then lets it go (<paramref name="slim"/>).</summary>
    private static Note Build(Raw r, bool slim = true)
    {
        NoteMeta m = r.Meta!;
        Note note = new(r.Id, r.WorkItemId, r.File, WithProblem(r.Title, r.Problem), Shared(m.By) ?? "", r.Created, r.Modified, Listed(m.Links), Listed(m.Commits), Listed(m.Attachments),
            Shared(m.AgentBy), Time(m.AgentAt), Time(m.ReviewedAt), m.MergedFrom, Time(m.MergedAt), Shared(m.Kind), Time(m.ResolvedAt), r.Stamp) { Parts = (r.Dir, r.Name) };
        if (slim) r.Meta = null;
        return note;
    }

    /// <summary>A list a note holds: none shared by every note that lists nothing (#wi254 2.18: three empty lists per note at 47,400 notes).</summary>
    private static IReadOnlyList<string> Listed(List<string>? list) => list is { Count: > 0 } ? list : [];

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Names = new(StringComparer.Ordinal);

    /// <summary>One string for a value many notes carry (an author, a kind: "Claude" was 57,708 strings at 50 times the owner's board); at most 4,096 kept, the rest as they come.</summary>
    private static string? Shared(string? text) =>
        text is null ? null : Names.TryGetValue(text, out string? held) ? held : Names.Count < 4096 ? Names.GetOrAdd(text, text) : text;

    /// <summary>The body of a note file as it is now; "" when it is gone.</summary>
    internal static string BodyFromFile(string path)
    {
        try { return File.Exists(path) ? NoteFile.Split(OpenSpecStoreApi.ReadUnrecorded(path) ?? "").Body : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>One note file read: its header (the body only lends the title) and its body, which the caller lets go.</summary>
    private static (Raw Raw, string Body) ReadFile(FileInfo file, int workItemId) => FromText(file, workItemId, Text(file.FullName));

    /// <summary>A note file's text as it is now ("" when gone). Not recorded for the stale-write check (#wi254 C8b): the store would keep every note's text for the run; a command that edits a note reads it again first, and that read is recorded.</summary>
    private static string Text(string file) => OpenSpecStoreApi.ReadUnrecorded(file) ?? "";

    /// <summary>
    /// The content hash of a note file's text (FNV-1a, 64 bits, over its characters): what the host's persisted index keeps of each note (#wi254 2.19), so a file whose time moved and whose text
    /// did not (a checkout) is known to be the same without parsing it again.
    /// </summary>
    internal static long ContentHash(string text)
    {
        ulong h = 14695981039346656037UL;
        foreach (char ch in text) { h ^= ch; h *= 1099511628211UL; }
        return (long)h;
    }

    /// <summary>The content hash of the note file at <paramref name="file"/> as it is now (<see cref="ContentHash"/>).</summary>
    internal static long HashOf(string file) => ContentHash(Text(file));

    private static (Raw Raw, string Body) FromText(FileInfo file, int workItemId, string text)
    {
        string stamp = $"{file.Length}|{file.LastWriteTimeUtc.Ticks}";   // the listing's look, taken before reading: a write meanwhile leaves a stamp that differs
        NotesModule.Parsed?.Add(file.FullName);
        (string front, string body) = NoteFile.Split(text);
        NoteMeta meta = NoteFile.Meta(front);
        int.TryParse(Path.GetFileNameWithoutExtension(file.Name)[1..], out int number);
        DateTime created = DateTime.TryParse(meta.Created, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime c) ? c : file.CreationTime;
        return (new Raw(file.FullName, workItemId, number, meta, null, body, stamp, created, file.LastWriteTime), body);
    }

    private static List<FileInfo> NoteFiles(string dir) => [.. new DirectoryInfo(dir).GetFiles("n*.md").OrderBy(f => f.FullName, StringComparer.CurrentCulture)];

    /// <summary>
    /// One change's notes/ folder read from disk now: every n*.md in it, and the notes parsed from them. A file whose look (<c>size|ticks</c>) is the one <paramref name="before"/> read it with is
    /// not opened again (#wi254 2.16: a note written in a folder of many reads that note alone).
    /// </summary>
    internal static NotesFolderRead ReadFolder(string dir, int workItemId, NotesFolderRead? before = null, Func<string, (SavedNote Saved, long Hash)?>? known = null)
    {
        NotesModule.FolderReads++;
        Dictionary<string, (Raw Raw, Note Note)>? had = before is null || before.IsThin ? null
            : before.Raws.Zip(before.Notes).GroupBy(p => p.First.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        List<(Raw Raw, Note Note)> read = [.. NoteFiles(dir).Select(f => had is not null && had.TryGetValue(f.Name, out var r) && r.Raw.WorkItemId == workItemId && r.Raw.Stamp == $"{f.Length}|{f.LastWriteTimeUtc.Ticks}"
            ? r
            : Known(f, workItemId, known) ?? Built(ReadFile(f, workItemId).Raw))];   // the bodies are read and let go: a note holds its header (#wi254 C8b)
        return new NotesFolderRead { Raws = [.. read.Select(p => p.Raw)], Notes = [.. read.Select(p => p.Note)] };
    }

    /// <summary>
    /// A note file the host's persisted index holds with its content hash (#wi254 2.19: a checkout moved its time): its text is hashed, and when the hash is the one held, its header is the index's
    /// (with the file's new look), nothing parsed; else it is parsed from the text just read. Null when the index does not hold it with a hash.
    /// </summary>
    private static (Raw Raw, Note Note)? Known(FileInfo f, int workItemId, Func<string, (SavedNote Saved, long Hash)?>? known)
    {
        if (known?.Invoke(f.Name) is not { } k) return null;
        string text = Text(f.FullName);
        if (ContentHash(text) != k.Hash) return Built(FromText(f, workItemId, text).Raw);
        SavedNote n = k.Saved;
        return Built(new Raw(f.FullName, workItemId, n.FileNumber, System.Text.Json.JsonSerializer.Deserialize<NoteMeta>(n.Meta, MetaJson) ?? new NoteMeta(), n.Title, "", $"{f.Length}|{f.LastWriteTimeUtc.Ticks}", n.Created, f.LastWriteTime));
    }

    /// <summary>
    /// The folder's note files read one at a time for the host's persisted index: what it keeps of each, its note and its body, handed on and let go (#wi254 C8b). With <paramref name="only"/>, the
    /// files it names (by file name) alone are read: the ones whose look differs from the row the index holds (#wi254 2.16).
    /// </summary>
    internal static int Stream(string dir, int workItemId, Action<SavedNote, Note, string, long> row, Func<string, bool>? only = null)
    {
        if (!Directory.Exists(dir)) return 0;
        int n = 0;
        foreach (FileInfo file in NoteFiles(dir))
        {
            if (only is not null && !only(file.Name)) continue;
            string text = Text(file.FullName);
            (Raw r, string body) = FromText(file, workItemId, text);
            row(Saved(r), Build(r, slim: false), body, ContentHash(text));
            n++;
        }
        return n;
    }

    private static readonly System.Text.Json.JsonSerializerOptions MetaJson = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A raw as the host's persisted index keeps it (#wi254 C8).</summary>
    private static SavedNote Saved(Raw r) => new(r.File, r.FileNumber, System.Text.Json.JsonSerializer.Serialize(r.Meta, MetaJson), r.Title, r.Stamp, r.Created, r.Modified);

    /// <summary>A folder read made from what the persisted index kept: the same raws, so the settle and the repair see what a read of the files would give (#wi254 C8).</summary>
    internal static NotesFolderRead Restore(IReadOnlyList<SavedNote> saved, int workItemId)
    {
        List<Raw> raws = [.. saved.Select(n => new Raw(n.File, workItemId, n.FileNumber, System.Text.Json.JsonSerializer.Deserialize<NoteMeta>(n.Meta, MetaJson) ?? new NoteMeta(), n.Title, "", n.Stamp, n.Created, n.Modified))];
        return new NotesFolderRead { Raws = raws, Notes = BuildNotes(raws) };
    }

    /// <summary>A work item's number moved (a provisional one): no file is read again, only the owner of the notes changes. True when it changed.</summary>
    internal static bool Rebind(NotesFolderRead folder, int workItemId)
    {
        if (folder.IsThin) { bool moved = folder.ThinItem != workItemId; folder.ThinItem = workItemId; return moved; }
        if (!folder.Raws.Any(r => r.WorkItemId != workItemId)) return false;
        foreach (Raw r in folder.Raws) r.WorkItemId = workItemId;
        folder.Notes = [.. folder.Notes.Select(n => n with { WorkItemId = workItemId })];   // the raws let their frontmatter go: the notes change owner as they are
        return true;
    }

    /// <summary>The folder read made thin (#wi254 2.18, an archived item's): what the numbering needs of each note, no header held. A thin read is its own.</summary>
    internal static NotesFolderRead Thin(NotesFolderRead folder) => folder.IsThin ? folder : new NotesFolderRead
    {
        ThinDir = folder.Raws.Count > 0 ? folder.Raws[0].Dir : "",
        ThinItem = folder.WorkItemId,
        Thin = [.. folder.Raws.Zip(folder.Notes).Select(p => new ThinNote(p.First.FileNumber, p.First.MetaId, p.First.Problem is not null, p.First.Created, p.First.Name, p.Second.Attachments.Count > 0 ? [.. p.Second.Attachments] : null))],
    };

    /// <summary>A note's number and what orders it among the notes that carry the same number (see <see cref="Ordered"/>), from a read or a thin read.</summary>
    private sealed record Head(int Id, DateTime Created, int FileNumber, bool Problem, string File);

    /// <summary>The notes whose number another note carries too, from the reads and the thin reads (a thin note's path is made only for those).</summary>
    private static List<IGrouping<int, Head>> TwinHeads(List<Raw> raws, List<NotesFolderRead> thin)
    {
        Dictionary<int, int> count = [];
        foreach (int id in raws.Select(r => r.Id).Concat(thin.SelectMany(f => f.Thin!.Select(t => t.Id))).Where(id => id > 0)) count[id] = count.GetValueOrDefault(id) + 1;
        if (!count.Values.Any(c => c > 1)) return [];
        IEnumerable<Head> heads = raws.Where(r => count.GetValueOrDefault(r.Id) > 1).Select(r => new Head(r.Id, r.Created, r.FileNumber, r.Problem is not null, r.File))
            .Concat(thin.SelectMany(f => f.Thin!.Where(t => count.GetValueOrDefault(t.Id) > 1).Select(t => new Head(t.Id, t.Created, t.FileNumber, t.Problem, f.ThinFile(t)))));
        return [.. heads.GroupBy(h => h.Id)];
    }

    /// <summary>
    /// The thin folders the repair has to read whole: those holding a note whose number another note carries, or whose frontmatter id disagrees with its file name. The others stay thin.
    /// </summary>
    internal static IReadOnlyList<NotesFolderRead> ToExpand(IReadOnlyList<NotesFolderRead> folders)
    {
        List<NotesFolderRead> thin = [.. folders.Where(f => f.IsThin)];
        if (thin.Count == 0) return [];
        HashSet<int> twins = [.. TwinHeads([.. folders.SelectMany(f => f.Raws)], thin).Select(g => g.Key)];
        return [.. thin.Where(f => f.Thin!.Any(t => twins.Contains(t.Id) || (t.FileNumber > 0 && t.MetaId > 0 && t.MetaId != t.FileNumber)))];
    }

    /// <summary>
    /// The folders read (every notes/n*.md of every change, archived ones included) as one set, as the files are: a note's number is its file name's. Pure: nothing is written (#wi254 C4,
    /// readers never write). What the repair (<see cref="Repair"/>) would change is named in <see cref="NotesRead.Unsettled"/>: a frontmatter id that disagrees with the file name,
    /// and every note but the first that carries a number another note carries. MaxId is the highest number seen anywhere, file names and frontmatter alike.
    /// </summary>
    internal static NotesRead Settle(IReadOnlyList<NotesFolderRead> folders)
    {
        List<Raw> raws = [.. folders.SelectMany(f => f.Raws)];
        List<NotesFolderRead> thin = [.. folders.Where(f => f.IsThin)];   // #wi254 2.18: an archived item's notes, numbers only
        int maxId = Math.Max(MaxOf(raws), MaxOf(thin));
        List<string> unsettled = [.. Misnamed(raws).Select(r => r.File), .. thin.SelectMany(f => f.Thin!.Where(t => t.FileNumber > 0 && t.MetaId > 0 && t.MetaId != t.FileNumber).Select(f.ThinFile))];
        foreach (IGrouping<int, Head> twins in TwinHeads(raws, thin))
            unsettled.AddRange(twins.OrderBy(h => h.Created).ThenBy(h => h.FileNumber).ThenBy(h => h.File, StringComparer.Ordinal).Skip(1).Where(h => !h.Problem).Select(h => h.File));
        return new NotesRead([.. folders.SelectMany(f => f.Notes)], maxId, unsettled.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList()) { Thin = thin };
    }

    private static int MaxOf(List<Raw> raws) => raws.Select(r => Math.Max(r.FileNumber, r.MetaId)).DefaultIfEmpty(0).Max();
    private static int MaxOf(List<NotesFolderRead> thin) => thin.SelectMany(f => f.Thin!).Select(t => Math.Max(t.FileNumber, t.MetaId)).DefaultIfEmpty(0).Max();

    /// <summary>The created time of every note by its item, the archived items' (not held) too.</summary>
    internal static ILookup<int, DateTime> CreatedByItem()
    {
        NotesRead read = Cached();
        return read.Notes.Select(n => (n.WorkItemId, n.Created)).Concat(read.Thin.SelectMany(f => f.Thin!.Select(t => (f.ThinItem, t.Created)))).ToLookup(p => p.Item1, p => p.Item2);
    }

    /// <summary>The files every note lists, the archived items' (not held) too, but the note <paramref name="except"/>.</summary>
    internal static HashSet<string> AttachmentsBut(int except)
    {
        NotesRead read = Cached();
        return [.. read.Notes.Where(n => n.Id != except).SelectMany(n => n.Attachments), .. read.Thin.SelectMany(f => f.Thin!.Where(t => t.Id != except).SelectMany(t => t.Attachments ?? []))];
    }

    private static IEnumerable<Raw> Misnamed(IEnumerable<Raw> raws) => raws.Where(r => r.FileNumber > 0 && r.MetaId > 0 && r.MetaId != r.FileNumber);

    private static List<IGrouping<int, Raw>> Twins(IEnumerable<Raw> raws) => [.. raws.Where(r => r.Id > 0).GroupBy(r => r.Id).Where(g => g.Count() > 1)];

    /// <summary>Who keeps a number several notes carry: the one created first, then the lower file number, then the first path.</summary>
    private static List<Raw> Ordered(IEnumerable<Raw> twins) => [.. twins.OrderBy(r => r.Created).ThenBy(r => r.FileNumber).ThenBy(r => r.File, StringComparer.Ordinal)];

    /// <summary>
    /// Settles the folders on disk, the one writer of these repairs (#wi254 C4: run as a command of the repository's board writer, never by a read). A frontmatter id that disagrees with
    /// the file name is set to the file name's number. When two files carry one id (an agent wrote one with a stale number, two branches each made one) the one created later, then the
    /// one in the later folder, takes a number from the shared counter: the new file is written, the old one deleted through the store, its own #nN references follow, and a
    /// <c>renumbered</c> event is recorded on its item. #nN links to the old number in other notes are left as they are. Each file is read again before it is changed (the folders may be
    /// the index's, older than the disk); a file that cannot be written or deleted is kept as it was, with a warning (#wi247 1.48–1.50). Nothing is written when nothing is unsettled.
    /// </summary>
    internal static IReadOnlyList<(int OldId, int NewId, string Path)> Repair(IReadOnlyList<NotesFolderRead> folders)
    {
        List<(int, int, string)> made = [];
        List<Raw> raws = [.. folders.SelectMany(f => f.Raws)];
        int maxId = Math.Max(MaxOf(raws), MaxOf([.. folders.Where(f => f.IsThin)]));   // a thin folder (#wi254 2.18) the host did not read whole has nothing to settle (NotesApi.ToExpand), only numbers

        foreach (Raw r in Misnamed(raws).ToList())   // the file name wins
        {
            if (!File.Exists(r.File)) continue;   // gone since the index read it: the next repair sees what is there
            (string front, string body) = NoteFile.Split(OpenSpecStoreApi.ReadText(r.File));
            NoteMeta meta = NoteFile.Meta(front);
            if (meta.Problem is not null || meta.Id <= 0 || meta.Id == r.FileNumber) continue;
            meta.Id = r.FileNumber;
            OpenSpecStoreApi.WriteText(r.File, NoteFile.Compose(meta, body)).Warned($"Setting the id of {Path.GetFileName(r.File)} to its file name's number");
        }
        foreach (IGrouping<int, Raw> twins in Twins(raws))
        {
            List<Raw> ordered = Ordered(twins);
            Raw keeper = ordered[0];
            foreach (Raw r in ordered.Skip(1).Where(r => r.Problem is null && !IsSourceOfOpenMerge(r, twins)))   // a file whose frontmatter does not parse is never rewritten; a source whose merge is not whole yet keeps its numbers
            {
                if (!File.Exists(r.File)) continue;
                (string front, string text) = NoteFile.Split(OpenSpecStoreApi.ReadText(r.File));
                NoteMeta meta = NoteFile.Meta(front);
                if (meta.Problem is not null) continue;
                int old = r.Id, id = OpenSpecStoreApi.Allocate(OpenSpecStoreApi.NoteCounter, OpenSpecStoreApi.MaxNoteNameUnder, maxId);   // the shared counter: no other worktree or process takes it (#wi254 C1/C4)
                string target = Path.Combine(Path.GetDirectoryName(r.File)!, $"n{id}.md");
                string body = OpenSpecStoreApi.RenameReference(text, "note", old, id);   // what the note says about itself follows it; other notes' links to #n{old} meant the keeper
                meta.Id = id;
                meta.Created ??= r.Created.ToString("s", CultureInfo.InvariantCulture);
                if (!OpenSpecStoreApi.WriteText(target, NoteFile.Compose(meta, body)).Warned($"Renumbering #n{old} to #n{id}: n{id}.md was not written; {Path.GetFileName(r.File)} stays").Success) continue;
                if (!OpenSpecStoreApi.DeleteFile(r.File).Warned($"Renumbering #n{old} to #n{id}: {Path.GetFileName(r.File)} could not be deleted; it stays and n{id}.md is taken back").Success)
                {
                    OpenSpecStoreApi.DeleteFile(target);   // refused and kept: one note, under its old number, until the next repair
                    continue;
                }
                made.Add((old, id, target));
                WorkItemsApi.LogEvent(r.WorkItemId, "renumbered", $"{OpenSpecStoreApi.FormatReference("note", old.ToString(CultureInfo.InvariantCulture))} -> {OpenSpecStoreApi.FormatReference("note", id.ToString(CultureInfo.InvariantCulture))}: the id was taken by \"{keeper.Title}\" ({Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(keeper.File)))}) after a merge");
            }
        }
        return made;
    }

    /// <summary>
    /// Whether the note belongs to an item that another item names in its <c>mergedFrom</c> while the item's own folder is still here: a merge that arrived in part (the computer that made it has not uploaded the rest),
    /// so the twin is the merged item's copy and the source must keep its numbers. The sync does not bring such a folder in, but one that an older build wrote is held the same way.
    /// Nothing is renumbered then; once the source folder is gone (the merge is whole) there is no twin left to settle.
    /// </summary>
    private static bool IsSourceOfOpenMerge(Raw note, IEnumerable<Raw> twins)
    {
        foreach (Raw other in twins)
        {
            if (other.WorkItemId == note.WorkItemId) continue;
            string yaml = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(other.File))!, ".openspec.yaml");
            if (!File.Exists(yaml)) continue;
            if (MergedFromLine().Match(OpenSpecStoreApi.ReadText(yaml)) is { Success: true } m
                && m.Groups["v"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(v => int.TryParse(v, CultureInfo.InvariantCulture, out int id) && id == note.WorkItemId))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"^ {2}mergedFrom:\s*\[(?<v>.*)\]\s*$", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MergedFromLine();

    private static DateTime? Time(string? text) => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d) ? d : null;

    /// <summary>One more than the highest number any note file carries anywhere in the repository, by file name or frontmatter, archived changes included.</summary>
    internal static int NextId() { var c = Cached(); return Math.Max(c.MaxId, c.Ids.DefaultIfEmpty(0).Max()) + 1; }

    internal static IReadOnlyList<NoteLink> ResolveLinks(string text)
    {
        if (OpenSpecStoreApi.FindReferences(text).Count == 0) return [];
        HashSet<int> noteIds = [.. Cached().Ids];
        return ResolveLinks(text, noteIds.Contains, n => WorkItemsApi.Get(n) is not null, DocExists);
    }

    /// <summary>The references of the text, each once, resolved by the caller's lookups (the host answers from its index: no note or document file is read here).</summary>
    internal static IReadOnlyList<NoteLink> ResolveLinks(string text, Func<int, bool> noteExists, Func<int, bool> itemExists, Func<string, bool> docExists)
    {
        List<NoteLink> links = [];
        foreach (OpenSpecStore.PublicDTOs.Reference r in OpenSpecStoreApi.FindReferences(text))
        {
            NoteLink link = r.Kind == "doc" ? new NoteLink("doc", r.Target, docExists(r.Target))
                : r.Kind == "item" ? new NoteLink("item", r.Target, itemExists(r.Number))
                : new NoteLink("note", r.Target, noteExists(r.Number));
            if (!links.Contains(link)) links.Add(link);
        }
        return links;
    }

    /// <summary>[[runbook/uptime]] matches runbook/uptime(.md) in the repo root or under docs/: the files a document reference may name, relative to the repository's root.</summary>
    internal static IReadOnlyList<string> DocCandidates(string path)
    {
        string rel = path.Replace('/', Path.DirectorySeparatorChar);
        return [rel, rel + ".md", Path.Combine("docs", rel), Path.Combine("docs", rel + ".md")];
    }

    private static bool DocExists(string path)
    {
        if (OpenSpecStoreApi.RepoRoot is not string root) return false;
        return DocCandidates(path).Any(p => File.Exists(Path.Combine(root, p)));
    }
}
