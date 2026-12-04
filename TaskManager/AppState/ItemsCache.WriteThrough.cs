using OpenSpecStore;
using TaskManager.Helpers;

namespace TaskManager.AppState;

public static partial class ItemsCache
{
    /// <summary>How many times the board's folders were all looked at (a walk of the changes folder and a fingerprint of each folder); a write that patches its own item adds none (a test counts them).</summary>
    public static int Passes => Caches.S.Items.Passes;

    /// <summary>How many times the board was brought up to date from what the app wrote, in the folders it wrote in only (a test counts them).</summary>
    public static int Patches => Caches.S.Items.Patches;

    /// <summary>
    /// Write-through: when nothing outside the app changed files since the board was read (the store's outside count is the same) and everything touched since (the app's writes, and what the
    /// store's walk found changed: #wi254 C5) is a file inside a change folder the board already has that is still there, only those folders are read again; the store hands their parse the text
    /// the app wrote, so its own written files are not opened. The others keep their folder objects, and so their items. Null when anything else happened (a folder deleted, moved or created, the
    /// config, a CLI's work, a blanket refresh): the caller then looks at every folder, from the walk's stamps.
    /// </summary>
    private static List<Folder>? Patched(State s, Entry e, string root, IReadOnlyList<string> touched, long outside, bool walk)
    {
        if (e.Board is null || e.Outside != outside || touched.Count == 0) return null;
        string repository = Path.Combine(root, "openspec") + Path.DirectorySeparatorChar;
        HashSet<string> dirs = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Folder> byDir = new(StringComparer.OrdinalIgnoreCase);
        foreach (Folder f in e.Folders) byDir.TryAdd(Touched.Normal(f.Dir), f);
        foreach (string path in touched.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!path.StartsWith(repository, StringComparison.OrdinalIgnoreCase)) continue;   // a file of another open repository: not this board's
            if (!walk && !OpenSpecStoreApi.HoldsWritten(path)) return null;                    // not a file the app wrote and holds: a reader that must not wait leaves it for the update on the pool
            if (Touched.Owner(path, byDir) is not Folder folder) return null;   // a folder the board does not have, or a file that is no item's (config.yaml): its folders above it looked up, not every folder compared (#wi254 C8b)
            if (path.Length == folder.Dir.Length || !Directory.Exists(folder.Dir)) return null;   // the folder itself was made, moved or deleted: only a pass can tell
            dirs.Add(folder.Dir);
        }
        if (dirs.Count == 0) return null;
        List<Folder> now = [];
        Touched wrote = new(touched);
        foreach (Folder old in e.Folders)
        {
            if (!dirs.Contains(old.Dir)) { now.Add(old); continue; }
            try { if (Fresh(s, old.Dir, old.Archived, old, wrote, LookOf(old.Dir)) is Folder read) now.Add(read); else return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        s.Patches++;
        return now;
    }
}
