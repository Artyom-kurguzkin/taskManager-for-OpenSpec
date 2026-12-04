namespace Notes;

/// <summary>The module's state: the counter tests read. It keeps no cache of the notes: that lives in the host (see <see cref="NotesModule.Reader"/>).</summary>
internal sealed class NotesState
{
    public int FolderReads;
    public List<string>? Parsed;
}

/// <summary>
/// Process-wide state. The app has one such state; a test runs against its own (<see cref="Isolated"/>).
/// </summary>
internal static class NotesModule
{
    private static readonly NotesState Shared = new();

    /// <summary>A test seam: the state of the code running from where it was set (one per test); null = the process-wide one, which is all the app ever uses.</summary>
    internal static readonly AsyncLocal<NotesState?> Isolated = new();

    private static NotesState S => Isolated.Value ?? Shared;

    /// <summary>The host's cached read of the notes, and the folders it was assembled from (see NotesApi.UseNotes); null = read afresh on every call. Not per test: the reads they point to find the test's own caches.</summary>
    internal static Func<PublicDTOs.NotesRead>? Reader;
    internal static Func<IReadOnlyList<PublicDTOs.NotesFolderRead>>? Folders;

    /// <summary>The host's reader of a note no read holds: an archived item's (see NotesApi.UseArchived); null = none.</summary>
    internal static Func<int, PublicDTOs.Note?>? Archived;

    /// <summary>The host's cached read of one item's notes (see NotesApi.UseNotes); null = read all notes and pick.</summary>
    internal static Func<int, IReadOnlyList<PublicDTOs.Note>>? ForItem;

    /// <summary>The host's reader of a note's body (see NotesApi.UseBodies): the persisted index and the bodies read last; null = the file is read each time.</summary>
    internal static Func<PublicDTOs.Note, string?>? Bodies;

    /// <summary>A note's body (#wi254 C8b: a note holds no body): the host's reader, else the note's file as it is now.</summary>
    internal static string BodyOf(PublicDTOs.Note note) => Bodies?.Invoke(note) ?? Queries.BodyFromFile(note.Path);

    /// <summary>How many change folders' notes were read from disk (tests use it to prove an edit re-reads only its own folder).</summary>
    internal static int FolderReads { get => S.FolderReads; set => S.FolderReads = value; }

    /// <summary>A test seam: when set, every note file parsed (its frontmatter read) is added here; null in the app.</summary>
    internal static List<string>? Parsed { get => S.Parsed; set => S.Parsed = value; }
}
