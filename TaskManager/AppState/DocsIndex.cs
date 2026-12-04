using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using TaskManager.Helpers;
using WorkItems.PublicDTOs;

namespace TaskManager.AppState;

/// <summary>
/// What the references in a text (#wiN, #nN, [[doc]]) point to, answered from the index (#wi247 1.42): notes and items from the published snapshots of <see cref="NotesCache"/> and <see cref="ItemsCache"/>,
/// documents from a listing of the folders they may sit in, kept with the folder's stamp. No note or document file is read on the asking thread: a folder not listed yet, or listed more than
/// <see cref="Recheck"/> ago, is (re)listed on the pool, and <see cref="Caches.Landed"/> is raised when that changed what is known, so the pages link again.
/// </summary>
public static class DocsIndex
{
    /// <summary>How long a folder's listing is answered from without looking at the folder's stamp again (on the pool).</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(2);

    internal sealed record Listing(long Stamp, IReadOnlySet<string> Files, long CheckedAt);

    internal sealed class State
    {
        public readonly Dictionary<string, Listing> Folders = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Wanted = new(StringComparer.OrdinalIgnoreCase);
        public bool Running;

        /// <summary>Where the listing runs: the thread pool. A test can queue it instead.</summary>
        public Func<Action, Task> Background = work => Task.Run(work);
    }

    private static readonly ConditionalWeakTable<NotesRead, HashSet<int>> NoteIds = new();
    private static readonly ConditionalWeakTable<BoardRead, HashSet<int>> ItemIds = new();

    /// <summary>The references of the text in the repository in scope, each once, resolved from the index: what any thread may ask, the window's too.</summary>
    public static IReadOnlyList<NoteLink> ResolveLinks(string text)
    {
        if (OpenSpecStoreApi.FindReferences(text).Count == 0) return [];
        HashSet<int> notes = NoteIds.GetValue(NotesCache.Snapshot(), r => [.. r.Ids]);   // the archived items' numbers too (their notes are not held, #wi254 2.18)
        HashSet<int> items = ItemIds.GetValue(ItemsCache.Snapshot(), b => [.. b.Items.Concat(b.Archived).Select(w => w.Id)]);
        string? root = OpenSpecStoreApi.RepoRoot;
        return NotesApi.ResolveLinks(text, notes.Contains, items.Contains, path => root is not null && DocExists(root, path));
    }

    /// <summary>Whether a [[doc]] reference names a file, from the listings held; a folder not listed yet answers no until the pool has listed it.</summary>
    private static bool DocExists(string root, string path)
    {
        State s = Caches.S.Docs;
        bool found = false;
        foreach (string candidate in NotesApi.DocCandidates(path))
        {
            string full;
            try { full = Path.GetFullPath(Path.Combine(root, candidate)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (Path.GetDirectoryName(full) is not string dir) continue;
            Listing? held;
            lock (s) held = s.Folders.GetValueOrDefault(dir);
            if (held is null || Environment.TickCount64 - held.CheckedAt > Recheck.TotalMilliseconds) Want(s, dir);
            found |= held is not null && held.Files.Contains(Path.GetFileName(full));
        }
        return found;
    }

    private static void Want(State s, string dir)
    {
        lock (s)
        {
            s.Wanted.Add(dir);
            if (s.Running) return;
            s.Running = true;
        }
        _ = s.Background(() => List(s));   // carries the asker's ambient state (a test's caches)
    }

    /// <summary>Lists the wanted folders on the pool: a folder whose stamp (its modified time, which an entry added, removed or renamed moves) is the same keeps its listing.</summary>
    private static void List(State s)
    {
        bool changed = false;
        try
        {
            while (true)
            {
                string[] dirs;
                lock (s)
                {
                    if (s.Wanted.Count == 0) { s.Running = false; break; }
                    dirs = [.. s.Wanted];
                    s.Wanted.Clear();
                }
                foreach (string dir in dirs)
                {
                    Listing? held;
                    lock (s) held = s.Folders.GetValueOrDefault(dir);
                    Listing now = Look(dir, held);
                    lock (s) s.Folders[dir] = now;
                    changed |= held is null ? now.Files.Count > 0 : !held.Files.SetEquals(now.Files);
                }
            }
        }
        catch (Exception e)   // a pool thread must not throw: the next ask lists again
        {
            lock (s) s.Running = false;
            AppLog.Logger(nameof(DocsIndex)).LogWarning(e, "Listing the document folders failed; the references keep what was known");
        }
        if (changed) Caches.RaiseLanded();
    }

    private static Listing Look(string dir, Listing? held)
    {
        try
        {
            DirectoryInfo info = new(dir);
            long stamp = info.Exists ? info.LastWriteTimeUtc.Ticks : -1;
            if (held is not null && held.Stamp == stamp) return held with { CheckedAt = Environment.TickCount64 };
            HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
            if (info.Exists) foreach (FileInfo f in info.EnumerateFiles()) files.Add(f.Name);
            return new Listing(stamp, files, Environment.TickCount64);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return held ?? new Listing(-1, new HashSet<string>(), Environment.TickCount64); }
    }

    /// <summary>Forgets every listing: the next reference asks the pool to list again.</summary>
    public static void Invalidate()
    {
        State s = Caches.S.Docs;
        lock (s) s.Folders.Clear();
    }
}
