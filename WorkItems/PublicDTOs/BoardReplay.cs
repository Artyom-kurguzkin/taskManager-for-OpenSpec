using System.Text.Json.Nodes;

namespace WorkItems.PublicDTOs;

/// <summary>
/// What this computer remembers between replays of the board's event logs (#wi246), kept by the host in the project's data folder: whether the seed ran, the projection per target as it was last
/// replayed (<see cref="Snapshots"/>: target, then field, then its canonical JSON), a stamp of each change folder as the replay left it (an unchanged folder is not read again), and the storage
/// proposals already shown. Losing it costs one full replay: the files are compared with the logs again.
/// </summary>
public sealed class BoardReplayMemory
{
    public bool Seeded { get; set; }
    public Dictionary<string, Dictionary<string, string>> Snapshots { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Stamps { get; set; } = new(StringComparer.Ordinal);
    public List<string> Proposals { get; set; } = [];

    /// <summary>
    /// Item files (relative to openspec/changes, forward slashes) the sync wrote here from another computer's rebuilt copy, not yet written over by a replay (the host adds the sync report's
    /// ArrivedProjected after each pass). Their differences from the log are never adopted: the next replay of the item writes the log over them and drops them from here.
    /// </summary>
    public List<string> Arrived { get; set; } = [];
}

/// <summary>
/// The files the work items module cannot reach itself, handed in by the host: the notes (the notes module's files; a note whose frontmatter does not read is null, and is never adopted or written)
/// and the project's plans and attachments folders (keys <c>plansDir</c>, <c>attachmentsDir</c>; host settings). A note is given as its fields: kind (note, decision, bug), title, body, links, commits,
/// attachments, resolvedAt, by, created, agentBy, agentAt, reviewedAt. A hook left out is a part that is not replayed.
/// </summary>
public sealed record ReplayHooks(
    Func<int, IReadOnlyDictionary<int, JsonObject?>>? ReadNotes = null,
    Func<int, int, JsonObject, bool>? WriteNote = null,
    Func<int, int, bool>? DeleteNote = null,
    Func<string, string?>? ReadFolder = null,
    Func<string, string, bool>? WriteFolder = null);

/// <summary>
/// What a replay did: <see cref="Written"/> the fields it wrote into files from the logs ("wi:123 title"), <see cref="Adopted"/> the fields edited in the files without an event that it wrote as events of this computer,
/// <see cref="Retry"/> what it could not do now (a file that does not parse or could not be written: tried again next time), the events the fold skipped (after a tombstone), those of a newer version and the unreadable lines,
/// and a storage address another computer proposed that this computer has not been shown yet.
/// </summary>
public sealed record BoardReplayResult(IReadOnlyList<string> Written, IReadOnlyList<string> Adopted, IReadOnlyList<string> Retry, int Skipped, int Unknown, int Unreadable, StorageProposalSeen? Proposal)
{
    public bool Changed => Written.Count > 0 || Adopted.Count > 0;
}

/// <summary>A storage address another computer proposed through the project's log (never applied: shown, for the user to allow in Settings).</summary>
public sealed record StorageProposalSeen(string Id, IReadOnlyDictionary<string, string> Address);
