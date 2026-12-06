using System.Runtime.CompilerServices;
using Notes;
using Notes.PublicDTOs;
using TaskManager.AppState;
using WorkItems.PublicDTOs;

namespace TaskManager.Helpers;

/// <summary>
/// The one place that counts an item's subtasks: its subtasks file's, and its unresolved bugs (notes of kind bug without <c>resolvedAt</c>), which are open subtasks too
/// but live only in the notes. A resolved bug drops out of the count: nothing is left to do for it. Every "done of total", bar and percentage reads it.
/// </summary>
public static class SubtaskTally
{
    private static readonly ConditionalWeakTable<NotesRead, ILookup<int, int>> ByNotes = new();
    private static readonly IReadOnlyDictionary<int, int> None = new Dictionary<int, int>();

    /// <summary>
    /// The unresolved bugs of each work item (by number) of the repository in scope that are not a subtask yet: a bug promoted to a subtask is counted as that subtask (its line ends in the
    /// note's <c>#nN</c>), as Linked tasks lists it. From the notes index's snapshot: the board and the cards call it on the window's thread, which reads no notes folder (#wi247 1.41);
    /// an update the snapshot lacks follows on the pool and the pages read again.
    /// </summary>
    public static IReadOnlyDictionary<int, int> OpenBugs()
    {
        ILookup<int, int> bugs = ByNotes.GetValue(NotesCache.Snapshot(), r => r.Notes.Where(n => n.IsOpenBug).ToLookup(n => n.WorkItemId, n => n.Id));
        if (bugs.Count == 0) return None;
        Dictionary<int, int> open = bugs.ToDictionary(g => g.Key, g => g.Count());
        // ponytail: an archived item is not in the board's items, so its open bugs are all counted (it has no card to disagree with)
        foreach (WorkItem item in ItemsCache.All(includeHidden: true))
            if (bugs.Contains(item.Id)) open[item.Id] = bugs[item.Id].Except(item.Subtasks.Select(s => NotesApi.SubtaskReference(s.Text).Note).OfType<int>()).Count();
        return open;
    }

    /// <summary>Done and total: the subtasks file's, plus <paramref name="openBugs"/> open ones.</summary>
    public static (int Done, int Total) Of(WorkItem item, int openBugs) => (item.Subtasks.Count(s => s.Done), item.Subtasks.Count + openBugs);

    /// <summary>The share done, 0 to 100 (0 for nothing to do).</summary>
    public static int Percent(WorkItem item, int openBugs) => Of(item, openBugs) is (var done, > 0 and var total) ? done * 100 / total : 0;

    /// <summary>Whether two readings of <see cref="OpenBugs"/> say the same.</summary>
    public static bool Same(IReadOnlyDictionary<int, int> a, IReadOnlyDictionary<int, int> b) =>
        ReferenceEquals(a, b) || a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out int n) && n == p.Value);
}
