using BoardSync;
using BoardSync.PublicDTOs;
using GitHistory;
using GitHistory.PublicDTOs;
using Notes;
using OpenSpecStore;
using TaskManager.AppState;
using TaskManager.Helpers;

namespace TaskManager.BackgroundJobs;

/// <summary>What <see cref="MergeResolver.Run"/> did: the repo-relative files it resolved and staged, and the ones it left for the user.</summary>
internal sealed record MergeResolution(IReadOnlyList<string> Resolved, IReadOnlyList<string> Left);

/// <summary>
/// A merge the user started outside the app (VS Code, git pull) that both branches touched leaves board files unmerged in git's index. This resolves them, in the project the module state is
/// pointed at, whether or not a storage is connected: a file under openspec/ or in the plans folder that is text gets the board's own merge (the field-wise rules of a work item's yaml, tasks and
/// notes, a line merge for any other .md; the side with the later commit wins what both changed, each such place is logged on the work item) and is staged; openspec/REPO-TASKS.md is the app's own
/// text again; a file one side deleted and the other edited is kept as edited. It never commits (the merge is the user's to finish) and leaves every other file, and anything it cannot merge, as git left it.
/// </summary>
internal static class MergeResolver
{
    private const string ChangesPrefix = "openspec/changes/";
    private static readonly HashSet<string> TextFiles = new(StringComparer.OrdinalIgnoreCase) { ".md", ".yaml", ".yml", ".log", ".json", ".excalidraw", ".svg", ".txt" };
    private static readonly object Gate = new();    // two triggers (the project opening, git's files changing) run one after the other (one writer's queue already; two repositories never share a merge)

    internal static MergeResolution Run(string root, string plansDir, string attachmentsDir)
    {
        lock (Gate)
        {
            IReadOnlyList<UnmergedFile> unmerged = GitHistoryApi.UnmergedFiles();
            if (unmerged.Count == 0) return new MergeResolution([], []);
            string plans = Relative(root, plansDir);
            List<string> resolved = [], left = [];
            List<(string Path, MergeConflict Conflict)> conflicts = [];
            foreach (UnmergedFile u in unmerged)
            {
                try
                {
                    if (!IsBoardFile(u.Path, plans) || Resolve(root, u, plansDir, attachmentsDir, conflicts) is false) left.Add(u.Path);
                    else resolved.Add(u.Path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add(u.Path); }
            }
            if (resolved.Count > 0 && !GitHistoryApi.Stage(resolved).Success) { left.AddRange(resolved); resolved.Clear(); }
            if (resolved.Count == 0) return new MergeResolution([], left);
            // #wi254 C6: run as the writer's ResolveMerge command: the rewritten board files are the app's own writes (their folders read again, their stamps taken: no echo, no blanket re-read)
            OpenSpecStoreApi.MarkOwnChanges(resolved.Where(p => p.StartsWith("openspec/", StringComparison.Ordinal)).Select(p => Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar))));
            string changes = Path.Combine(root, "openspec", "changes");
            foreach ((string path, MergeConflict c) in conflicts)
            {
                try { if (BoardSyncService.ItemOf(changes, path[ChangesPrefix.Length..]) is { } found) NotesApi.RecordRepairedConflict(found.Item.Id, found.File, path[ChangesPrefix.Length..], c.What, c.Kept, c.Dropped, fromGit: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return new MergeResolution(resolved, left);
        }
    }

    private static string Relative(string root, string dir)
    {
        string d = dir.Trim();
        if (Path.IsPathRooted(d)) d = Path.GetRelativePath(root, d);
        return d.Replace('\\', '/').Trim('/');
    }

    private static bool IsBoardFile(string path, string plans) =>
        (path.StartsWith("openspec/", StringComparison.Ordinal) || (plans.Length > 0 && !plans.StartsWith("..", StringComparison.Ordinal) && path.StartsWith(plans + "/", StringComparison.Ordinal)))
        && TextFiles.Contains(Path.GetExtension(path));

    /// <summary>Writes the merged file (nothing to write for a file kept as git left it); false when it cannot be merged and stays for the user.</summary>
    private static bool Resolve(string root, UnmergedFile u, string plansDir, string attachmentsDir, List<(string, MergeConflict)> conflicts)
    {
        if (u.Ours is null && u.Theirs is null) return false;
        string full = Path.Combine(root, u.Path.Replace('/', Path.DirectorySeparatorChar));
        if (u.Ours is null || u.Theirs is null) return File.Exists(full);            // deleted on one side, edited on the other: git left the edited file in the folder
        string text;
        if (u.Path == "openspec/" + AgentGuide.FileName && AgentGuide.IsGuide(u.Ours) && AgentGuide.IsGuide(u.Theirs)) text = AgentGuide.Text(plansDir, attachmentsDir);
        else
        {
            IReadOnlyList<MergeConflict> lost;
            if (BoardSyncApi.CanRepairMarkers(u.Path))
            {
                if (BoardSyncApi.RepairMarkers(u.Path, "", u.Base, u.Ours, u.Theirs, u.TheirsIsNewer) is not { } repair) return false;   // not valid yaml after the merge: the user's
                (text, lost) = (repair.Text, repair.Conflicts);
            }
            else
            {
                MergeResult merged = BoardSyncApi.Merge(u.Path, u.Base, u.Ours, u.Theirs, u.TheirsIsNewer);
                (text, lost) = (merged.Text, merged.Conflicts);
            }
            if (u.Path.StartsWith(ChangesPrefix, StringComparison.Ordinal)) conflicts.AddRange(lost.Select(c => (u.Path, c)));
        }
        DataFile.WriteAtomic(full, text);
        return true;
    }
}
