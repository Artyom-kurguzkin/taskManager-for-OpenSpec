namespace WorkItems.PublicDTOs;

/// <summary>One change folder parsed from disk: where it is, the number it stores (null = none yet) and the item read from it, as it is before it gets its number, its commit authors and its status fallback.</summary>
public sealed class FolderRead
{
    public required string Dir { get; init; }
    public required bool Archived { get; init; }
    public int? StoredId { get; init; }
    public required WorkItem Item { get; init; }
    internal Infrastructure.Rtm Meta { get; init; } = null!;
}

/// <summary>
/// The board as read: the open items in board order, and the folders they were read from (the same order). The archived items are not in it (#wi254 2.16: at 50 times the owner's board they were
/// half of what was held and drawn): <see cref="Archived"/> holds a head of each (number, folder, path, title, label, priority, dates, hidden, dependencies, merged folders; no subtasks, tests,
/// features, lanes or contributors) with <see cref="ArchivedFolders"/> (the same order); the whole item is read when asked (<see cref="WorkItemsApi.Get"/>, <see cref="WorkItemsApi.GetArchived"/>).
/// </summary>
public sealed record BoardRead(IReadOnlyList<WorkItem> Items, IReadOnlyList<FolderRead> Folders)
{
    public IReadOnlyList<WorkItem> Archived { get; init; } = [];
    public IReadOnlyList<FolderRead> ArchivedFolders { get; init; } = [];
}
