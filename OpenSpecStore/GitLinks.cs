namespace OpenSpecStore;

/// <summary>
/// Reads the <c>.git</c> file of a linked worktree or a submodule (no git process): the one parser of "where is this folder's git common dir", used by the id counters and
/// locks (<see cref="IdAllocator.CommonDir"/>) and by the board root of a path (<see cref="OpenSpecStoreApi.FindRepoRoot"/>), so the two never disagree about a worktree (#wi254 C7 follow-up).
/// </summary>
internal static class GitLinks
{
    /// <summary>
    /// The common dir named by the <c>.git</c> file in <paramref name="top"/>: the <c>commondir</c> file of its admin folder when there is one (a path, relative to the admin folder or absolute), else
    /// <c>&lt;common&gt;/worktrees/&lt;name&gt;</c> gives <c>&lt;common&gt;</c>, else the admin folder itself (a submodule's git dir is its own). <c>Worktree</c> is true for the first two: a linked worktree.
    /// Null when there is no readable <c>.git</c> file naming a git dir.
    /// </summary>
    internal static (string Common, bool Worktree)? Read(string top)
    {
        try
        {
            string dotGit = Path.Combine(top, ".git");
            if (!File.Exists(dotGit)) return null;
            string line = File.ReadLines(dotGit).FirstOrDefault()?.Trim() ?? "";
            if (!line.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
            string admin = Path.GetFullPath(line["gitdir:".Length..].Trim(), top);
            string commonFile = Path.Combine(admin, "commondir");
            if (File.Exists(commonFile)) return (Trim(Path.GetFullPath(File.ReadAllText(commonFile).Trim(), admin)), true);
            string parent = Path.GetDirectoryName(Trim(admin)) ?? "";
            return string.Equals(Path.GetFileName(parent), "worktrees", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(parent) is { } common ? (Trim(common), true) : (Trim(admin), false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static string Trim(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
