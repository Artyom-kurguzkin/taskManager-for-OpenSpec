namespace Notes.PublicDTOs;

/// <summary>One change's notes/ folder as read from disk: the files read and the notes parsed from them. Opaque to the host, which keeps it while the folder's files look the same and hands it back to the module.</summary>
public sealed class NotesFolderRead
{
    internal List<Queries.Raw> Raws { get; init; } = [];
    internal List<Note> Notes { get; set; } = [];

    /// <summary>The notes parsed from the folder, as they stand (not settled against the other folders); none for a thin read (<see cref="IsThin"/>).</summary>
    public IReadOnlyList<Note> Parsed => Notes;

    /// <summary>
    /// A thin read (#wi254 2.18, an archived item's notes folder): no header is held, only what the numbering needs of each note (its numbers, created time, file name and attachments); the notes
    /// themselves are read from the host's index database, or the folder, when asked (<see cref="NotesApi.Thin"/>).
    /// </summary>
    public bool IsThin => Thin is not null;
    internal ThinNote[]? Thin { get; init; }
    internal string ThinDir { get; init; } = "";
    internal int ThinItem { get; set; }

    /// <summary>The notes folder's path as the read holds it (one string for its notes); null for an empty read.</summary>
    public string? Dir => IsThin ? (ThinDir.Length > 0 ? ThinDir : null) : Raws.Count > 0 ? Raws[0].Dir : null;

    /// <summary>The item the notes belong to (0 for an empty folder read whole).</summary>
    public int WorkItemId => IsThin ? ThinItem : Raws.Count > 0 ? Raws[0].WorkItemId : 0;

    /// <summary>Whether a note of this number is in the folder.</summary>
    public bool Holds(int id) => IsThin ? Thin!.Any(t => t.Id == id) : Raws.Any(r => r.Id == id);

    internal IEnumerable<int> Ids => IsThin ? Thin!.Select(t => t.Id) : Notes.Select(n => n.Id);

    internal string ThinFile(ThinNote t) => NotePath.Join(ThinDir, t.Name);
}

/// <summary>What a thin read keeps of one note: its numbers (file name's and frontmatter's), whether its frontmatter parsed, when it was created, its file name and the files it lists.</summary>
internal readonly record struct ThinNote(int FileNumber, int MetaId, bool Problem, DateTime Created, string Name, string[]? Attachments)
{
    public int Id => FileNumber > 0 ? FileNumber : MetaId;
}

/// <summary>
/// The notes of the repository as the files are (a note's number is its file name's), and the highest note number seen anywhere (file names and frontmatter alike). Reading writes nothing (#wi254 C4):
/// <paramref name="Unsettled"/> names the note files the repair would change (a frontmatter id that disagrees with the file name, a number another note carries); the host queues the repair.
/// </summary>
public sealed record NotesRead(IReadOnlyList<Note> Notes, int MaxId, IReadOnlyList<string>? Unsettled = null)
{
    /// <summary>The note files the repair would change; empty when the notes are settled.</summary>
    public IReadOnlyList<string> Unsettled { get; init; } = Unsettled ?? [];

    /// <summary>The thin folders (archived items', #wi254 2.18): their notes are not in <see cref="Notes"/>, their numbers are in <see cref="Ids"/>.</summary>
    internal IReadOnlyList<NotesFolderRead> Thin { get; init; } = [];

    /// <summary>Every note number in the repository: the notes held and the archived items' (not held).</summary>
    public IEnumerable<int> Ids => Notes.Select(n => n.Id).Concat(Thin.SelectMany(f => f.Ids));

    /// <summary>The archived item whose notes (not held) carry this number; null when none does.</summary>
    public int? ArchivedOwner(int id) => Thin.FirstOrDefault(f => f.Holds(id)) is { } f ? f.ThinItem : null;
}

/// <summary>
/// One note file's header as the host's persisted index keeps it (#wi254 C8, C8b): its full path, the number in its file name, its frontmatter as the module parsed it (opaque JSON), its title, its
/// stamp (<c>size|UTC ticks</c> when read) and its times; the body is a column of its own, read when asked. The module makes these as it reads a folder (<see cref="NotesApi.Stream"/>) and a
/// folder read again from them (<see cref="NotesApi.Restore"/>) with no file opened.
/// </summary>
public sealed record SavedNote(string File, int FileNumber, string Meta, string Title, string Stamp, DateTime Created, DateTime Modified);
