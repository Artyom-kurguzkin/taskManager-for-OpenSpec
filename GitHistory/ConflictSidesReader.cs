using System.Globalization;
using GitHistory.Infrastructure;
using GitHistory.PublicDTOs;

namespace GitHistory;

/// <summary>Finds the two sides and the merge base of a file that a git merge left conflict markers in: from the open merge, or from the merge commit that committed the markers.</summary>
internal static class ConflictSidesReader
{
    internal static ConflictSides? Read(string path, string markedText)
    {
        if (!Queries.IsRepository()) return null;

        // The state files of a merge, rebase, cherry-pick and revert, in the work tree's own git dir (a worktree keeps them elsewhere), found once per repository: no git process (#wi247 1.44).
        if (Queries.GitPath("MERGE_HEAD") is not string mergeHead) return null;
        if (Directory.Exists(Queries.GitPath("rebase-merge")) || Directory.Exists(Queries.GitPath("rebase-apply")) || File.Exists(Queries.GitPath("CHERRY_PICK_HEAD")) || File.Exists(Queries.GitPath("REVERT_HEAD"))) return null;   // ours and theirs mean other things there

        string ours, theirs;
        bool inProgress = File.Exists(mergeHead);
        if (inProgress)
        {
            string[] heads = File.ReadAllLines(mergeHead).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (heads.Length != 1) return null;                                    // an octopus merge has no two sides
            (int e, string head, _) = GitCli.Run("rev-parse", "-q", "--verify", "HEAD^{commit}");
            if (e != 0) return null;
            ours = head.Trim();
            theirs = heads[0];
        }
        else
        {
            // The newest merge commit that changed this file in a way neither parent has: the one that committed the markers. Its file must be the file we hold.
            (int e, string merge, _) = GitCli.Run("log", "--merges", "-1", "--format=%H", "--", path);
            if (e != 0 || merge.Trim() is not { Length: > 0 } m) return null;
            if (Normalize(Blob(m, path) ?? "") != Normalize(markedText)) return null;      // edited after the merge: the hunks in the file are the better source
            (int p, string parents, _) = GitCli.Run("rev-list", "--parents", "-n", "1", m);
            string[] ids = parents.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (p != 0 || ids.Length != 3) return null;
            ours = ids[1];
            theirs = ids[2];
        }

        (int mb, string baseOut, _) = GitCli.Run("merge-base", ours, theirs);
        string baseRev = mb == 0 ? baseOut.Trim() : "";
        if (CommitTime(ours) is not long oursTime || CommitTime(theirs) is not long theirsTime) return null;
        return new ConflictSides(baseRev.Length == 0 ? "" : Blob(baseRev, path) ?? "", Blob(ours, path) ?? "", Blob(theirs, path) ?? "", theirsTime > oursTime, inProgress);
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    /// <summary>The file as that commit has it; null when the commit has no such file.</summary>
    private static string? Blob(string rev, string path)
    {
        (int exit, string output, _) = GitCli.Run("show", rev + ":" + path);
        return exit == 0 ? output : null;
    }

    internal static long? CommitTime(string rev)
    {
        (int exit, string output, _) = GitCli.Run("log", "-1", "--format=%ct", rev);
        return exit == 0 && long.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long t) ? t : null;
    }
}
