namespace WorkItems.PublicDTOs;

/// <summary>
/// An OpenSpec change seen as a work item. <paramref name="Path"/> is the change folder (active or archived).
/// <paramref name="Contributors"/> = <paramref name="Assigned"/> (x-rtm.contributors, edited in the app) when it is saved,
/// otherwise the git commit authors of the folder.
/// </summary>
public sealed record WorkItem(
    int Id,
    string Folder,
    string Path,
    string Title,
    string Status,
    string Priority,
    IReadOnlyList<string> Contributors,
    IReadOnlyList<FeatureLink> Features,
    IReadOnlyList<Subtask> Subtasks,
    IReadOnlyDictionary<string, string> Lanes,
    bool Archived,
    DateTime Created,
    DateTime Modified,
    string? Warning,
    bool Hidden = false,
    IReadOnlyList<string>? Assigned = null,
    string? Label = null,                       // x-rtm.label: bug, feature, enhancement
    IReadOnlyList<string>? Commits = null,     // picked by hand (x-rtm.commits); commits mentioning #wiN come from git
    IReadOnlyList<TestLink>? Tests = null,     // x-rtm.tests
    IReadOnlyList<int>? DependsOn = null,      // x-rtm.dependsOn: ids this item is waiting on
    IReadOnlyList<int>? MergedFrom = null,     // x-rtm.mergedFrom: numbers of the items merged into this one
    IReadOnlyList<string>? UnlinkedFeatures = null,   // x-rtm.unlinkedFeatures: spec-derived features the user removed from this item
    string? AgentBy = null,                    // x-rtm.agentBy / agentAt: an agent created or changed this item, and when
    DateTime? AgentAt = null,
    DateTime? ReviewedAt = null,               // x-rtm.reviewedAt: the user looked at it (set by the app)
    DateOnly? Started = null,                  // x-rtm.started: the day work started (stamped on the first move to In Progress)
    DateOnly? Due = null,                      // x-rtm.due
    DateOnly? Moved = null,                    // x-rtm.moved: the day the item last moved to its status (null = never recorded: read it as Created)
    string? Plan = null,                       // x-rtm.plan: repo-relative path of a plan file
    IReadOnlyList<string>? Docs = null,        // x-rtm.docs: repo-relative paths of linked documents
    IReadOnlyList<string>? MergedFolders = null,   // x-rtm.mergedFolders: folder names of the items merged away, never reused
    bool Milestone = false)                         // x-rtm.milestone (#wi274): it marks its due day: a diamond on the calendar
{
    /// <summary>Where <see cref="Revision"/> is computed from, when it is asked for (null for an item that was not read from a folder).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal RevisionSource? RevisionOf { get; init; }

    /// <summary>
    /// First 12 hex chars of SHA-256 over path + content of every file in the change folder: agents pass it back on a write (compare-and-swap); "" = unreadable. It is a body: computed
    /// from the folder as it is when it is asked for (a write check, an agent's read), never when the board is built, since it reads every file of the folder.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Revision => RevisionOf?.Read() ?? "";

    /// <summary>An agent stamped this item and the user has not reviewed it since.</summary>
    public bool AgentUnreviewed => AgentBy is not null && (ReviewedAt is null || (AgentAt is DateTime a && ReviewedAt < a));
}

/// <summary>A test linked to a work item, by suite and test name as the results file names them; Note = #n id describing it.</summary>
public sealed record TestLink(string Suite, string Test, int? Note);

/// <summary>A capability the work item touches. Locked = it comes from the change's own specs/ folder.</summary>
public sealed record FeatureLink(string Path, bool Locked);

/// <summary>One checkbox line of tasks.md.</summary>
/// <summary><paramref name="Agent"/> = who added it, from a trailing &lt;!-- agent: name --&gt; on the line; null when nobody stamped it.</summary>
public sealed record Subtask(string Number, string Text, bool Done, string Group, string? Agent = null);

/// <summary>The read of a folder's revision, held by an item without being run; two of them are equal (an item's look does not depend on it).</summary>
internal sealed class RevisionSource(Func<string> read)
{
    public string Read() => read();
    public override bool Equals(object? obj) => obj is RevisionSource;
    public override int GetHashCode() => 0;
}
