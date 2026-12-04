using System.Security.Cryptography;
using System.Text;

namespace OpenSpecStore;

/// <summary>
/// Hands out work-item and note numbers under a cross-process lock that every git worktree of one repository shares
/// (it lives in the git common dir), so two writers never get the same number and a deleted item never frees its number.
/// The counter and the board's highest number are all it reads: other worktrees are never scanned (#wi254 C1).
/// </summary>
internal static class IdAllocator
{
    /// <summary>
    /// The next number: one more than the shared counter and than <paramref name="indexMax"/>, the highest number the board of <paramref name="root"/> holds (the host's index, or one
    /// scan of that root when it keeps none). No file of the board and no other worktree is read here (#wi254 C1, decision 4): every allocation of every worktree and process goes
    /// through this counter, and a number made without it (another computer, a hand-made folder) raises the counter when the board's pass sees it (<see cref="Raise"/>); a twin is
    /// settled by the duplicate repair.
    /// </summary>
    internal static int Allocate(string root, string counter, int indexMax)
    {
        string counterPath = CounterPath(root, counter);
        using FileStream held = Lock(counterPath + ".lock");   // released when this method returns or throws; a crashed holder's lock dies with its process
        int next = Math.Max(Last(counterPath), indexMax) + 1;
        File.WriteAllText(counterPath, next.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return next;
    }

    /// <summary>
    /// A number shown before it was handed out (a provisional one: the board's highest stored number plus n) is claimed: kept when the shared counter has not reached it (nobody else took it),
    /// else the counter's next number (one more than it and than <paramref name="indexMax"/>), so two worktrees or processes never stamp the same number (#wi254 C4).
    /// </summary>
    internal static int Claim(string root, string counter, int wanted, int indexMax)
    {
        string counterPath = CounterPath(root, counter);
        using FileStream held = Lock(counterPath + ".lock");
        int last = Last(counterPath);
        int next = last < wanted ? wanted : Math.Max(last, indexMax) + 1;
        File.WriteAllText(counterPath, next.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return next;
    }

    /// <summary>Raises the counter to <paramref name="max"/> when it is lower (a high-water write under the same lock); false when it was not lower. Read once without the lock first, so a pass that finds nothing new takes no lock.</summary>
    internal static bool Raise(string root, string counter, int max)
    {
        string counterPath = CounterPath(root, counter);
        if (max <= 0 || Last(counterPath) >= max) return false;
        using FileStream held = Lock(counterPath + ".lock");
        if (Last(counterPath) >= max) return false;
        File.WriteAllText(counterPath, max.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }

    private static string CounterPath(string root, string counter)
    {
        string dir = Path.Combine(CommonDir(Path.GetFullPath(root)), "rtm");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, counter);
    }

    private static int Last(string counterPath) => int.TryParse(File.Exists(counterPath) ? File.ReadAllText(counterPath).Trim() : "", out int n) ? n : 0;

    /// <summary>The highest <c>notes/n&lt;N&gt;.md</c> number under one root's change folders (archived included), by file name only: no note is opened (the name wins, see the notes repair). 0 when none.</summary>
    internal static int MaxNoteNameUnder(string root)
    {
        string changes = Path.Combine(root, "openspec", "changes");
        if (!Directory.Exists(changes)) return 0;
        int max = 0;
        foreach (string file in Directory.EnumerateFiles(changes, "n*.md", SearchOption.AllDirectories))
            if (string.Equals(Path.GetFileName(Path.GetDirectoryName(file)), "notes", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(Path.GetFileNameWithoutExtension(file)[1..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n)) max = Math.Max(max, n);
        return max;
    }

    // ponytail: poll with doubling backoff on a plain file lock instead of a named mutex: the file lives in the shared git dir, so it works across worktrees and processes.
    internal static FileStream Lock(string path, string what = "the id lock", TimeSpan? limit = null)
    {
        TimeSpan wait = limit ?? TimeSpan.FromSeconds(5);
        DateTime until = DateTime.UtcNow + wait;
        for (int delay = 25; ; delay = Math.Min(delay * 2, 400))
        {
            try
            {
                FileStream fs = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                fs.SetLength(0);
                fs.Write(Encoding.UTF8.GetBytes($"pid {Environment.ProcessId}"));
                fs.Flush();
                return fs;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)   // Windows reports a held file as either
            {
                if (DateTime.UtcNow >= until) throw new TimeoutException($"Could not take {what} ({path}) within {wait.TotalSeconds:0.#} seconds; another process holds it", e);
                Thread.Sleep(delay);
            }
        }
    }

    /// <summary>The git common dir, read from .git files (no process, <see cref="GitLinks"/>: the parser <see cref="OpenSpecStoreApi.FindRepoRoot"/> uses too): a .git folder is it; a .git file points into the common dir through its admin folder. Without git, a folder in the temp dir keyed by the repository path.</summary>
    internal static string CommonDir(string root)
    {
        string dotGit = Path.Combine(root, ".git");
        if (Directory.Exists(dotGit)) return dotGit;
        if (GitLinks.Read(root) is { } link) return link.Common;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root)))).ToLowerInvariant()[..16];
        return Path.Combine(Path.GetTempPath(), "rtm", hash);
    }
}

/// <summary>
/// Decision 3 (#wi254, #n973): where a repository's board writer lock lives, and one attempt to take it. One file per repository that every worktree shares, <c>&lt;git common dir&gt;/rtm/writer.lock</c>
/// (found as the id counters find theirs: <see cref="IdAllocator.CommonDir"/>, no git process); a folder with no git keeps it in its own <c>openspec/.rtm-writer.lock</c>. The handle is the lock: the OS
/// lets go of it when its process ends, so no PID file or timeout decides who holds it.
/// </summary>
public static class WriterLockFile
{
    /// <summary>The writer lock of the board at <paramref name="root"/> (a base checkout or any worktree of it gives the same path).</summary>
    public static string PathFor(string root)
    {
        string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool git = Directory.Exists(Path.Combine(full, ".git")) || GitLinks.Read(full) is not null;
        return git ? Path.Combine(IdAllocator.CommonDir(full), "rtm", "writer.lock") : Path.Combine(full, "openspec", ".rtm-writer.lock");
    }

    /// <summary>One attempt, no wait (<see cref="IdAllocator.Lock"/>'s pattern with no backoff): the open handle, shared with nobody, or null while another handle holds the file.</summary>
    public static FileStream? TryTake(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return IdAllocator.Lock(path, "the writer lock", TimeSpan.Zero); }
        catch (TimeoutException) { return null; }
    }
}
