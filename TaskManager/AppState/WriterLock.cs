using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using OpenSpecStore;
using TaskManager.Helpers;

namespace TaskManager.AppState;

/// <summary>
/// Decision 3 (#wi254, #n973): one board writer per repository across processes. While a repository is open the app holds its writer lock (<see cref="WriterLockFile.PathFor"/>:
/// <c>&lt;git common dir&gt;/rtm/writer.lock</c>, shared by every worktree; <c>openspec/.rtm-writer.lock</c> without git) with no sharing, and names itself in <c>writer.lock.who</c>
/// beside it. Another app instance that opens the repository cannot take it: it opens the board read-only (reads and the reconcile go on, every write is refused naming the holder) and
/// tries again every 5 s. The OS lets go of a crashed holder's handle; the .who file is read only for the message, never to decide who holds the lock.
/// Process-wide, by repository root: the workspace takes a lock when a project opens and lets go when its tab closes or the app exits.
/// </summary>
public static class WriterLock
{
    private sealed class Entry
    {
        public FileStream? Handle;
        public string? Holder;   // who holds it when this process could not take it ("pid N on MACHINE since T")
        public bool Gone;        // released: a retry under way must not take it again
    }

    private static readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object fileGate = new();   // this process's attempts on lock files, one at a time: a guest call's probe never makes an opening project's take fail

    private static string Key(string root) => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>The writer lock file of the board at <paramref name="root"/>.</summary>
    public static string PathFor(string root) => WriterLockFile.PathFor(root);

    /// <summary>This process as the .who file names it: pid, machine and the time it started.</summary>
    public static string Me { get; } = $"pid {Environment.ProcessId} on {Environment.MachineName} since {StartedAt():yyyy-MM-dd HH:mm}";

    private static DateTime StartedAt()
    {
        try { using System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess(); return self.StartTime; }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { return DateTime.Now; }
    }

    /// <summary>
    /// Takes the lock of <paramref name="root"/> for this process, or keeps the one it holds: true when this process holds it now. False when another handle holds it (the holder is kept for
    /// <see cref="Banner"/> and <see cref="Refusal"/>). A lock that cannot be made at all (no folder can be written there) is no reason to stop writing: logged, and true.
    /// </summary>
    public static bool Take(string root) => Take(Key(root), entries.GetOrAdd(Key(root), _ => new Entry()));

    private static bool Take(string root, Entry entry)
    {
        lock (entry)
        {
            if (entry.Gone) return false;
            if (entry.Handle is not null) return true;
            string path = PathFor(root);
            FileStream? handle;
            try { lock (fileGate) handle = WriterLockFile.TryTake(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                AppLog.Logger(nameof(WriterLock)).LogWarning(e, "The writer lock {Path} cannot be made; {Root} is written without one", path, Path.GetFileName(Key(root)));
                entry.Holder = null;
                return true;
            }
            if (handle is null)
            {
                entry.Holder = HolderOf(path);
                return false;
            }
            entry.Handle = handle;
            entry.Holder = null;
            try { File.WriteAllText(path + ".who", Me); }   // the message a refused instance shows; the handle alone is the lock
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            AppLog.Logger(nameof(WriterLock)).LogInformation("Holding the writer lock of {Root} ({Path})", Path.GetFileName(Key(root)), path);
            return true;
        }
    }

    /// <summary>Lets go of the lock of <paramref name="root"/> (its tab closed, the app exits); nothing when this process did not take it.</summary>
    public static void Release(string root)
    {
        if (!entries.TryRemove(Key(root), out Entry? entry)) return;
        lock (entry)
        {
            entry.Gone = true;
            if (entry.Handle is not { } handle) return;
            string path = handle.Name;
            try { if (File.Exists(path + ".who") && File.ReadAllText(path + ".who") == Me) File.Delete(path + ".who"); }   // before the handle goes: never a successor's
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            handle.Dispose();
            entry.Handle = null;
        }
    }

    /// <summary>Every lock this process holds goes (the app's exit; the OS would let go of them anyway).</summary>
    public static void ReleaseAll()
    {
        foreach (string root in entries.Keys.ToList()) Release(root);
    }

    /// <summary>True when this process opened <paramref name="root"/> and another instance holds its lock.</summary>
    public static bool Refused(string root) => entries.TryGetValue(Key(root), out Entry? entry) && Holder(entry) is not null;

    private static string? Holder(Entry entry) { lock (entry) return entry.Handle is null ? entry.Holder : null; }

    /// <summary>The banner of a board this process opened read-only; null when it may write.</summary>
    public static string? Banner(string root) =>
        entries.TryGetValue(Key(root), out Entry? entry) && Holder(entry) is string holder ? $"Another Repo Tasks instance ({holder}) owns this board; opened read-only" : null;

    /// <summary>
    /// Why a write to <paramref name="root"/> is refused now, naming the holder; null when this process may write. A repository this process has not opened (an agent's call on it) is refused
    /// when its lock file is there and another process holds it (one look, let go at once); one whose lock was never made is not.
    /// </summary>
    public static string? Refusal(string root)
    {
        string? holder;
        if (entries.TryGetValue(Key(root), out Entry? entry)) holder = Holder(entry);
        else holder = HeldElsewhere(root);
        return holder is null ? null : $"Another Repo Tasks instance ({holder}) owns the board of {Path.GetFileName(Key(root))}; it is open read-only here, so nothing was written.";
    }

    private static string? HeldElsewhere(string root)
    {
        try
        {
            string path = PathFor(root);
            if (!File.Exists(path)) return null;
            lock (fileGate)
            {
                using FileStream? probe = WriterLockFile.TryTake(path);
                return probe is null ? HolderOf(path) : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// The commands a read-only board still runs: the reconcile (the view stays current), the saves, first-build batches and idle maintenance of this app's own index database (in the app's folder, not the board) and the
    /// agents' tool calls (each write tool refuses itself; reads go on).
    /// </summary>
    public static bool MayRunReadOnly(string command) =>
        command is BoardWriter.ReconcileCommand or BoardWriter.IndexIdle or BoardWriter.SaveIndexCommand or BoardWriter.IndexBuild || command.StartsWith("tool ", StringComparison.Ordinal);

    /// <summary>Tries again to take every lock this process was refused; the roots it took now.</summary>
    public static IReadOnlyList<string> Retry()
    {
        List<string> taken = [];
        foreach (KeyValuePair<string, Entry> pair in entries.ToList())
            if (Holder(pair.Value) is not null && Take(pair.Key, pair.Value)) taken.Add(pair.Key);
        return taken;
    }

    private static string HolderOf(string path)
    {
        try { if (File.ReadAllText(path + ".who").Trim() is { Length: > 0 } who) return who; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return "another process";
    }
}
