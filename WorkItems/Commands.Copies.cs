using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenSpecStore;
using WorkItems.BusinessRules;
using WorkItems.Infrastructure;
using WorkItems.PublicDTOs;

namespace WorkItems;

/// <summary>
/// #wi244: two folders that are one item. An item archived on one computer while another still had it open (from git, or before the two ever synced) arrives as its archive
/// next to its open folder, with the same number; the old scan took them for two changes and renumbered the open one, so the board showed the item twice for good.
/// Now such a copy is folded into the folder that keeps the number, and copies the old scan already renumbered are folded back the same way.
/// </summary>
internal static partial class Commands
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}-")]
    private static partial Regex ArchiveDay();

    [GeneratedRegex(@" \| renumbered \| #wi(?<from>\d+) -> #wi(?<to>\d+): the id was taken by "".*"" \((?<folder>[^()|]+)\) after a merge")]
    private static partial Regex RenumberedLine();

    [GeneratedRegex(@"^id:\s*\d+", RegexOptions.Multiline)]
    private static partial Regex NoteIdLine();

    /// <summary>The folder's own name: an archive's without its day (archive/2026-11-12-new-work-item-4 is new-work-item-4).</summary>
    private static string NameOf(WorkItem w) => w.Archived ? ArchiveDay().Replace(w.Folder, "") : w.Folder;

    /// <summary>
    /// Whether two folders of one name are the same item: their own <c>created</c> events are the same one when both logs have one, else they were created the same day.
    /// Two computers that each made a new item take the same folder name (and often the same number), so the name alone says nothing.
    /// </summary>
    private static bool SameItem(WorkItem a, WorkItem b)
    {
        if (NameOf(a) != NameOf(b)) return false;
        if (CreatedEventId(a.Path) is { } ca && CreatedEventId(b.Path) is { } cb) return ca == cb;
        return a.Created.Date == b.Created.Date;
    }

    private static string? CreatedEventId(string dir) =>
        EventLog.ReadEvents(dir).Events.FirstOrDefault(e => e.Kind == "created" && e.From is null && e.Id is not null)?.Id;

    /// <summary>
    /// Copies the old scan already split off: an item whose log says it was renumbered from #wiA because "(folder)" had the number, where that folder still holds #wiA,
    /// has the same name and is the same item. Read only for names two folders share, so a board without copies reads no log.
    /// </summary>
    private static List<(WorkItem Copy, WorkItem Keeper)> SplitCopies()
    {
        List<(WorkItem, WorkItem)> found = [];
        foreach (IGrouping<string, WorkItem> group in Queries.Everything().GroupBy(NameOf).Where(g => g.Count() > 1).Select(g => g.Select(Queries.Whole).GroupBy(_ => g.Key).Single()))
        foreach (WorkItem copy in group)
        foreach (Match m in RenumberedLine().Matches(OpenSpecStoreApi.ReadText(EventLog.PathIn(copy.Path))))
        {
            if (int.Parse(m.Groups["to"].Value) != copy.Id) continue;
            int from = int.Parse(m.Groups["from"].Value);
            string folder = m.Groups["folder"].Value.Trim();
            if (group.FirstOrDefault(k => k.Id == from && k.Folder == folder) is { } keeper && SameItem(keeper, copy) && !found.Any(f => f.Item1.Path == copy.Path))
                found.Add((copy, keeper));
        }
        return found;
    }

    /// <summary>
    /// Folds <paramref name="copy"/> into <paramref name="keeper"/> and deletes the copy's folder. Nothing it holds is dropped: its notes and other files move over (one that differs from
    /// the keeper's under the same name is kept beside it), subtasks the keeper lacks are added, a description that differs is added below the keeper's, its log lines are appended
    /// (marked as from the copy), and items that waited on it wait on the keeper. Only the note the old scan wrote to say the copy was another item is left out: it is no longer true.
    /// What it writes depends on the two folders alone, so two computers that fold the same pair write the same files.
    /// A write that is refused (#wi247 1.48: a file another program holds) is logged and the copy's folder is kept: nothing it holds is lost, and the next scan folds it again (every step is skipped once done).
    /// </summary>
    private static bool FoldInto(WorkItem copy, WorkItem keeper)
    {
        ProjectLog.WarnUnfinishedMoves(copy.Id);
        // Decision 7 (#wi254 C3): the fold's intent goes in the project's log before the first file of the copy moves; one that cannot be written leaves the copy for the next scan.
        (bool intended, string notIntended, string? begun) = ProjectLog.MoveBegun("fold", [copy.Id, keeper.Id], [copy.Path], keeper.Folder);
        if (!intended)
        {
            (false, notIntended).Warned($"Folding #wi{copy.Id} ({copy.Folder}) into #wi{keeper.Id} ({keeper.Folder}): the project's event log could not be written, so the copy's folder was kept");
            return false;
        }
        bool done;
        // #wi247 1.49: a file read here (the copy's, the keeper's) that another program holds throws outside the store's writes: the same as a refused write, the copy's folder stays and the next scan folds it again
        try { done = FoldSteps(copy, keeper); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            (false, e.Message).Warned($"Folding #wi{copy.Id} ({copy.Folder}) into #wi{keeper.Id} ({keeper.Folder}): a file could not be read, so the copy's folder was kept");
            done = false;
        }
        ProjectLog.MoveEnded(begun, "fold", done, done ? "" : "a file of the copy was not folded in; the copy's folder was kept for the next scan");
        return done;
    }

    private static bool FoldSteps(WorkItem copy, WorkItem keeper)
    {
        bool whole = true;
        void Check((bool Success, string Message) written, string what) => whole &= written.Warned($"Folding #wi{copy.Id} ({copy.Folder}) into #wi{keeper.Id} ({keeper.Folder}): {what} was not written").Success;
        string[] own = [".openspec.yaml", "proposal.md", "tasks.md", EventLog.FileName];
        foreach (string file in Directory.EnumerateFiles(copy.Path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(copy.Path, file);
            if (own.Contains(rel)) continue;
            bool note = rel.StartsWith("notes" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && rel.EndsWith(".md", StringComparison.Ordinal);
            string text = OpenSpecStoreApi.ReadText(file), target = Path.Combine(keeper.Path, rel);
            if (note && text.Contains($"Renumbered from #wi{keeper.Id}", StringComparison.Ordinal) && text.Contains($"now #wi{copy.Id}.", StringComparison.Ordinal)) continue;
            if (File.Exists(target))
            {
                if (OpenSpecStoreApi.ReadText(target) == text) continue;
                if (note) { int n = NextNoteId(); target = Path.Combine(keeper.Path, "notes", $"n{n}.md"); text = NoteIdLine().Replace(text, $"id: {n}", 1); }
                else target = Path.Combine(keeper.Path, $"from-wi{copy.Id}", rel);
            }
            OpenSpecStoreApi.CreateFolder(Path.GetDirectoryName(target)!);
            Check(OpenSpecStoreApi.WriteText(target, text), rel);
        }

        List<Subtask> missing = [.. copy.Subtasks.Where(s => !keeper.Subtasks.Any(k => k.Text == s.Text))];
        if (missing.Count > 0)
            Check(OpenSpecStoreApi.WriteText(Path.Combine(keeper.Path, "tasks.md"), TasksFile.CreateGrouped(
                keeper.Subtasks.Concat(missing).GroupBy(s => s.Group).Select(g => (GroupName(g.Key), (IReadOnlyList<Subtask>)g.ToList())))), "tasks.md");

        string mine = Proposal.Body(OpenSpecStoreApi.ReadText(Path.Combine(keeper.Path, "proposal.md"))).Trim(), theirs = Proposal.Body(OpenSpecStoreApi.ReadText(Path.Combine(copy.Path, "proposal.md"))).Trim();
        if (theirs.Length > 0 && theirs != mine && !mine.Contains(theirs, StringComparison.Ordinal))
            Check(OpenSpecStoreApi.UpdateText(Path.Combine(keeper.Path, "proposal.md"), t => t.TrimEnd() + $"\n\n### From #wi{copy.Id} (a copy of this item)\n\n{theirs}\n"), "proposal.md");

        HashSet<string> had = [.. OpenSpecStoreApi.ReadText(EventLog.PathIn(keeper.Path)).Split('\n').Select(l => l.TrimEnd('\r'))];
        string[] carried = [.. OpenSpecStoreApi.ReadText(EventLog.PathIn(copy.Path)).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !had.Contains(l))
            .Select(l => copy.Id == keeper.Id ? l : EventLog.FromSource(l, copy.Id)).Where(l => !had.Contains(l))];
        if (carried.Length > 0) Check(OpenSpecStoreApi.UpdateText(EventLog.PathIn(keeper.Path), t => (t.Length > 0 && !t.EndsWith('\n') ? t + "\n" : t) + string.Concat(carried.Select(l => l + "\n"))), EventLog.FileName);

        string yaml = Queries.Yaml(keeper.Path);
        Rtm meta = Metadata.TryRead<Rtm>(yaml, out string? problem);
        if (problem is null)
        {
            meta.Contributors = [.. (meta.Contributors ?? []).Concat(copy.Contributors).Distinct()];
            if (copy.Id != keeper.Id)
            {
                meta.MergedFrom = [.. (meta.MergedFrom ?? []).Append(copy.Id).Distinct()];
                meta.MergedFolders = [.. (meta.MergedFolders ?? []).Append(copy.Folder).Distinct()];
            }
            Check(Metadata.Write(yaml, meta), ".openspec.yaml");
        }
        if (!whole) return false;   // the copy's folder stays until every step got through
        Emit(keeper.Path, "merged-from", $"wi:{keeper.Id}", new JsonObject { ["from"] = copy.Id },
            $"#wi{copy.Id} {copy.Title}: the same item, which an earlier sync had brought here twice ({copy.Folder})");

        if (copy.Id != keeper.Id)
            foreach (WorkItem w in Queries.Everything().Where(w => w.Path != copy.Path && (w.DependsOn ?? []).Contains(copy.Id)).ToList())
            {
                List<int> was = [.. w.DependsOn ?? []], now = [];
                if (Update(w.Id, m => m.DependsOn = now = [.. m.DependsOn!.Select(d => d == copy.Id ? keeper.Id : d).Distinct()]).Success) EmitDependencies(w.Id, was, now);
            }
        return OpenSpecStoreApi.DeleteFolder(copy.Path).Warned($"Folding #wi{copy.Id} ({copy.Folder}) into #wi{keeper.Id} ({keeper.Folder}): the copy's folder was not deleted").Success;   // #wi247 1.49: a folder that is still there is folded again by the next scan
    }
}
