using GitHistory.Infrastructure;
using GitHistory.PublicDTOs;

namespace GitHistory;

/// <summary>The files an open git merge (HEAD and one MERGE_HEAD) left unmerged in the index, each with its three versions, read from the index's stages 1 (base), 2 (ours) and 3 (theirs).</summary>
internal static class UnmergedReader
{
    internal static IReadOnlyList<UnmergedFile> Read()
    {
        if (!Queries.IsRepository() || GitHistoryModule.RepoRoot is not string root) return [];
        (int exit, string output, _) = GitCli.Run("rev-parse", "--git-path", "MERGE_HEAD");
        if (exit != 0 || output.Trim() is not { Length: > 0 } relative) return [];
        string mergeHead = Path.GetFullPath(relative, root);
        if (!File.Exists(mergeHead)) return [];                                          // no merge is open (a rebase or cherry-pick has stages too, with other meanings of ours and theirs)
        string[] heads = File.ReadAllLines(mergeHead).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        if (heads.Length != 1) return [];                                                // an octopus merge has no two sides

        (exit, output, _) = GitCli.Run("ls-files", "-u", "-z");
        if (exit != 0 || output.Length == 0) return [];
        Dictionary<string, HashSet<int>> stages = new(StringComparer.Ordinal);
        foreach (string entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int tab = entry.IndexOf('\t');                                               // "<mode> <object> <stage>\t<path>"
            if (tab < 0) continue;
            string[] head = entry[..tab].Split(' ');
            if (head.Length != 3 || !int.TryParse(head[2], out int stage)) continue;
            string path = entry[(tab + 1)..];
            if (!stages.TryGetValue(path, out HashSet<int>? set)) stages[path] = set = [];
            set.Add(stage);
        }
        if (stages.Count == 0) return [];

        (int e, string ours, _) = GitCli.Run("rev-parse", "-q", "--verify", "HEAD^{commit}");
        if (e != 0 || ConflictSidesReader.CommitTime(ours.Trim()) is not long oursTime || ConflictSidesReader.CommitTime(heads[0]) is not long theirsTime) return [];
        bool theirsIsNewer = theirsTime > oursTime;

        List<UnmergedFile> files = [];
        foreach ((string path, HashSet<int> set) in stages.OrderBy(s => s.Key, StringComparer.Ordinal))
            files.Add(new UnmergedFile(path, Stage(1, path, set), Stage(2, path, set), Stage(3, path, set), theirsIsNewer));
        return files;
    }

    private static string? Stage(int stage, string path, HashSet<int> present)
    {
        if (!present.Contains(stage)) return null;
        (int exit, string output, _) = GitCli.Run("show", $":{stage}:{path}");
        return exit == 0 ? output : null;
    }
}
