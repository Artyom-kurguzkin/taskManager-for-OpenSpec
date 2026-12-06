namespace Notes.PublicDTOs;

/// <summary>
/// A markdown note stored at &lt;change&gt;/notes/n&lt;id&gt;.md: its header (number, item, title, author, times, frontmatter fields and <paramref name="Stamp"/>, the file's <c>size|UTC ticks</c> when it
/// was read). The body is not held (#wi254 C8b: bounded memory): <see cref="Body"/> reads it when asked, through the host's reader (the persisted index and a small cache of the bodies read
/// last, see <c>NotesApi.UseBodies</c>), else from the file. <see cref="Path"/> is held as its folder, one string shared by the notes of a folder, and its file name (#wi254 2.18: 47,400 full paths
/// at 50 times the owner's board).
/// </summary>
public sealed record Note(
    int Id,
    int WorkItemId,
    string Path,
    string Title,
    string By,
    DateTime Created,
    DateTime Modified,
    IReadOnlyList<string> ManualLinks,
    IReadOnlyList<string> Commits,
    IReadOnlyList<string> Attachments,   // repo-relative paths under local/ (copied files) or http(s) URLs
    string? AgentBy = null,        // frontmatter agentBy / agentAt: an agent wrote or changed this note, and when
    DateTime? AgentAt = null,
    DateTime? ReviewedAt = null,   // frontmatter reviewedAt: the user looked at it (set by the app)
    int? MergedFrom = null,        // frontmatter mergedFrom / mergedAt: a merge moved this note in from that work item, on that day
    DateTime? MergedAt = null,
    string? Kind = null,           // frontmatter kind: NoteKinds.Decision, null for an ordinary note
    DateTime? ResolvedAt = null,   // frontmatter resolvedAt: the bug was fixed then; null while it is open
    string Stamp = "")             // the file's size|UTC ticks when the header was read: the body read later is the one of this look (else the file's as it is now)
{
    private readonly string? body;
    private readonly string folder = NotePath.Folder(Path), name = NotePath.Name(Path);

    /// <summary>The note's file, full path (made from its folder and name when asked).</summary>
    public string Path { get => NotePath.Join(folder, name); init => (folder, name) = (NotePath.Folder(value), NotePath.Name(value)); }

    /// <summary>The folder and file name as a folder read holds them (the folder string shared with the read).</summary>
    internal (string Folder, string Name) Parts { init => (folder, name) = value; }

    /// <summary>
    /// The text after the frontmatter, read when asked (never kept in the note: a board of many notes holds headers only). Set only by <c>with { Body = … }</c>, a page's own edit shown before the
    /// write is read back.
    /// </summary>
    public string Body { get => body ?? NotesModule.BodyOf(this); init => body = value; }

    /// <summary>A decision: what was decided and why, clear and brief; the worklog emphasises it.</summary>
    public bool IsDecision => Kind == NoteKinds.Decision;
    /// <summary>A bug report; the worklog shows it under its own filter.</summary>
    public bool IsBug => Kind == NoteKinds.Bug;
    /// <summary>A bug nobody has resolved: it counts as an open subtask of its work item.</summary>
    public bool IsOpenBug => IsBug && ResolvedAt is null;
    /// <summary>An agent stamped this note and the user has not reviewed it since.</summary>
    public bool AgentUnreviewed => AgentBy is not null && (ReviewedAt is null || (AgentAt is DateTime a && ReviewedAt < a));
}

/// <summary>
/// A note file's path as its folder and name (#wi254 2.18): the folder string is shared by the notes of one folder made one after the other on a thread (the last folder seen is reused when the
/// next path is in it), so a board of 47,400 notes holds one folder path per folder, not one full path per note.
/// </summary>
internal static class NotePath
{
    [ThreadStatic] private static string? last;

    internal static string Folder(string path)
    {
        int cut = path.LastIndexOfAny(['\\', '/']);
        if (cut <= 0) return "";
        ReadOnlySpan<char> folder = path.AsSpan(0, cut);
        string? had = last;
        return had is not null && folder.SequenceEqual(had) ? had : (last = folder.ToString());
    }

    internal static string Name(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    internal static string Join(string folder, string name) => folder.Length == 0 ? name : string.Concat(folder, [System.IO.Path.DirectorySeparatorChar], name);
}

/// <summary>The kinds a note can have (frontmatter <c>kind</c>); an ordinary note has none.</summary>
public static class NoteKinds
{
    public const string Decision = "decision";
    public const string Bug = "bug";             // a bug report: what is wrong, how to see it
    public const string Question = "question";   // something to find out
    public const string PendingDecision = "pending-decision";   // a decision still to make
    public static readonly IReadOnlyList<string> All = [Decision, Bug, Question, PendingDecision];
}

/// <summary>A reference found in note text. Kind is "doc" ([[path]]), "item" (#wiN) or "note" (#nN).</summary>
public sealed record NoteLink(string Kind, string Target, bool Resolved);
