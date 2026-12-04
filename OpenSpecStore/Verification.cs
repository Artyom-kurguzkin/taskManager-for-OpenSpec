namespace OpenSpecStore;

/// <summary>
/// "Is what the readers hold still what is on disk?", answered cheaply: one listing of the files the app reads (the change folders, the main specs and the project's config file)
/// with the size and modified time of each (a folder is listed too, by name only), compared to the stamps held from the last look. Only the entries whose stamp differs are reported, as paths the readers read again
/// (the record the app's own writes use, see <see cref="OpenSpecStoreModule.TouchesSince"/>); no file is opened. A stamp taken within a few milliseconds of the look is "racy" (an edit after it can share
/// its size and time), so it is reported again at the next look, as git does. Stamps are <c>FileInfo.Length</c> and <c>LastWriteTimeUtc</c>: nothing platform-specific. They are held by the path inside the
/// repository (<see cref="Key"/>, #wi254 2.18: 105,000 full paths at 50 times the owner's board were ~25 MB of the heap); the paths reported and asked about are full.
/// The listing is the one walk of the board (#wi254 C5): the host's index takes its folders' fingerprints from it (<see cref="Stamps"/>) instead of walking them again, and the app's own writes are
/// taken into it as they are written (<see cref="Adopt"/>), so a look that finds exactly the stamp the app left is no news (the echo of the app's own write).
/// </summary>
internal static class Verification
{
    /// <summary>How close to the look a file's modified time may be and still be doubted: a file system stamps with a clock that ticks about every 16 ms.</summary>
    private static readonly long Slack = TimeSpan.FromMilliseconds(20).Ticks;

    /// <summary>The stamp of a folder: only whether it is there counts (its modified time moves with every file added in it, which has its own stamp).</summary>
    internal static readonly (long Length, long Ticks) FolderStamp = (-1, 0);

    /// <summary>
    /// Looks at the repository's files against the held stamps. With <paramref name="maxAge"/> it does nothing when the last whole look is younger than that (a tool call right after another).
    /// With <paramref name="under"/> only the change folders, spec folders or files those paths are in are listed and compared (the watcher's paths, the folders a command is about to write;
    /// what the walk does not cover is ignored, and nothing left means nothing is listed); a first look is always whole.
    /// The first look has nothing to compare with: it makes every reader read again (as <see cref="OpenSpecStoreModule.BumpOutside"/>, and like it without raising <see cref="StoreState.Changed"/>: nothing can be told what changed,
    /// and the app takes it while loading, before the pages have read). A later look raises <see cref="StoreState.Changed"/> when a file differs; what it found different is forgotten as last seen
    /// (the files win: a write after this look reads them again instead of being refused as stale) and its folders are read again.
    /// True when something may have changed.
    /// </summary>
    internal static bool Verify(Repo repo, TimeSpan maxAge, IReadOnlyCollection<string>? under = null)
    {
        bool changed, real, first, shape = false;
        lock (repo.Verified)
        {
            VerifiedState v = repo.Verified;
            DateTime at = repo.Owner.Time.GetUtcNow().UtcDateTime;   // taken before the listing, so a write during it shows as racy
            if (under is null && v.Stamps is not null && maxAge > TimeSpan.Zero && at - v.At < maxAge) return false;
            string[]? scopes = under is null || v.Stamps is null ? null : Scopes(repo, under);
            if (scopes is { Length: 0 }) return false;   // nothing the walk covers
            bool wasCurrent = Current(repo, v);
            // #wi254 2.16: a whole look after the first compares each change folder, spec folder and file at the top (a unit) by a hash of its listing made without a string per file; only the
            // units whose hash differs (or that hold a racy file, or the app wrote in since) are listed and compared one by one, as a look at those paths would
            bool whole = under is null;
            if (whole && v.Stamps is not null)
            {
                try { scopes = ChangedUnits(repo, v); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
                if (scopes is { Length: 0 })   // nothing moved: the stamps are the files as they are now
                {
                    repo.Owner.Listings++;
                    v.At = at;
                    (v.Version, v.Outside) = (Interlocked.Read(ref repo.Version), Interlocked.Read(ref repo.Outside));
                    return false;
                }
            }
            Dictionary<string, (long Length, long Ticks)> now;
            Dictionary<string, ulong> hashes;
            try { (now, hashes) = scopes is null ? List(repo) : List(repo, scopes); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }   // files moving under the look: the next one is the retry
            if (whole) repo.Owner.Listings++;
            else repo.Owner.FolderListings++;

            string[]? keyScopes = scopes?.Select(s => Key(repo, s)).ToArray();
            List<string> differ = [];
            Dictionary<string, byte[]?> hashed = new(StringComparer.OrdinalIgnoreCase);   // racy files' contents hashed by this look, by key
            real = false;
            first = v.Stamps is null;
            if (v.Stamps is not { } old) { real = true; Interlocked.Increment(ref repo.Outside); }
            else
            {
                foreach ((string path, (long Length, long Ticks) stamp) in now)
                {
                    bool known = old.TryGetValue(path, out (long Length, long Ticks) before);
                    if (known && before == stamp && !v.Racy.Contains(path)) continue;
                    if (known && before == stamp && stamp != FolderStamp && v.RacyHash.TryGetValue(path, out byte[]? held)
                        && (hashed[path] = Hash(Full(repo, path))) is { } same && same.AsSpan().SequenceEqual(held)) continue;   // racy, looked at again: the same content is no news (#wi254 2.12), as git compares a racy file's content
                    differ.Add(path);
                    bool moved = !known || before != stamp;
                    real |= moved;
                    shape |= !known || (before != stamp && Shapes(path));
                    if (moved) repo.Owner.LastSeen.TryRemove(Full(repo, path), out _);
                }
                foreach (string path in old.Keys)
                    if (!now.ContainsKey(path) && (keyScopes is null || InScope(path, keyScopes))) { differ.Add(path); real = true; shape = true; repo.Owner.LastSeen.TryRemove(Full(repo, path), out _); }
            }
            if (scopes is null)
            {
                v.Stamps = now;
                v.Racy = new(now.Where(p => p.Value.Ticks >= at.Ticks - Slack).Select(p => p.Key), StringComparer.OrdinalIgnoreCase);
                v.RacyHash.Clear();
                v.At = at;
                v.Units = hashes;
                v.Unsure.Clear();
            }
            else   // a part looked at: its stamps replace what was held of it, the rest stays as the last whole look (or the app's writes) left it
            {
                foreach (string path in v.Stamps!.Keys.Where(k => InScope(k, keyScopes!)).ToList()) v.Stamps.Remove(path);
                foreach ((string path, (long Length, long Ticks) stamp) in now) v.Stamps[path] = stamp;
                v.Racy.RemoveWhere(k => InScope(k, keyScopes!));
                foreach (string path in v.RacyHash.Keys.Where(k => InScope(k, keyScopes!)).ToList()) v.RacyHash.Remove(path);
                foreach ((string path, (long Length, long Ticks) stamp) in now) if (stamp.Ticks >= at.Ticks - Slack) v.Racy.Add(path);
                foreach (string unit in scopes) { v.Unsure.Remove(unit); if (hashes.TryGetValue(unit, out ulong h)) v.Units[unit] = h; else v.Units.Remove(unit); }
                if (whole) v.At = at;
            }
            foreach (string path in v.Racy)   // what a racy file holds now, so the next look can tell an edit that kept its stamp from the same content (a file is rarely racy: a read now and then)
                if (now.TryGetValue(path, out (long Length, long Ticks) stamp) && stamp != FolderStamp && (hashed.TryGetValue(path, out byte[]? h) ? h : Hash(Full(repo, path))) is { } hash) v.RacyHash[path] = hash;
            changed = real || differ.Count > 0;
            if (differ.Count > 0) OpenSpecStoreModule.Touched(repo, [.. differ.Select(p => Full(repo, p))]);
            if (changed) Interlocked.Increment(ref repo.Version);
            if (shape && !first) Interlocked.Increment(ref repo.Shape);
            if (whole || wasCurrent) (v.Version, v.Outside) = (Interlocked.Read(ref repo.Version), Interlocked.Read(ref repo.Outside));   // the stamps are the files as they are now, until something moves
        }
        if (real && !first) Raise(repo);
        return changed;
    }

    /// <summary>Whether the held stamps are the files as the app knows them now: nothing was written, deleted or bumped since the look (the app's own writes are taken in, but a CLI's or the sync's are not).</summary>
    private static bool Current(Repo repo, VerifiedState v) =>
        v.Stamps is not null && v.Version == Interlocked.Read(ref repo.Version) && v.Outside == Interlocked.Read(ref repo.Outside);

    /// <summary>
    /// The stamps of everything under <paramref name="under"/> (a change folder, the changes folder; null: the whole walk), by key (<see cref="Key"/>: the path inside the repository) to (size, UTC ticks;
    /// a folder (-1, 0)): the last look's while nothing
    /// moved since it (no listing at all), else a listing of that part alone, which is not kept (the next look still reports what it finds). What the index fingerprints its folders from.
    /// </summary>
    internal static Dictionary<string, (long Length, long Ticks)> Stamps(Repo repo, string? under)
    {
        string? scope = under is null ? null : Path.GetFullPath(under).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        lock (repo.Verified)
        {
            VerifiedState v = repo.Verified;
            if (Current(repo, v))
                return new(scope is null ? v.Stamps! : v.Stamps!.Where(p => InScope(p.Key, [Key(repo, scope)])), StringComparer.OrdinalIgnoreCase);
        }
        Dictionary<string, (long Length, long Ticks)> listed = scope is null ? List(repo).Stamps : List(repo, [scope]).Stamps;
        if (scope is null) repo.Owner.Listings++; else repo.Owner.FolderListings++;
        return listed;
    }

    /// <summary>Whether a change to this file can move a number: an item's .openspec.yaml (its x-rtm.id) or a note (its frontmatter id).</summary>
    private static bool Shapes(string path)
    {
        string name = Path.GetFileName(path);
        return name.Equals(".openspec.yaml", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith('n') && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "notes", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The app wrote, made or deleted these paths itself: their stamps are taken as they are now (a folder with everything in it, and the folders above a file that the write made), so the next look does
    /// not report the app's own writes as outside edits: the one record of the app's own writes the watcher's echo is checked against too (<see cref="Known"/>).
    /// </summary>
    internal static void Adopt(Repo repo, IEnumerable<string> paths)
    {
        lock (repo.Verified)
        {
            Dictionary<string, (long Length, long Ticks)>? stamps = repo.Verified.Stamps;
            if (stamps is null) return;
            foreach (string path in paths)
            {
                if (!Watched(repo, path)) continue;
                if (UnitOf(repo, path) is string unit) repo.Verified.Unsure.Add(unit); else repo.Verified.Units.Clear();   // its hash is not the stamps' any more: the next whole look lists it (a root itself: all of them)
                string key = Key(repo, path), below = key + Path.DirectorySeparatorChar;
                foreach (string k in stamps.Keys.Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase) || k.StartsWith(below, StringComparison.OrdinalIgnoreCase)).ToList()) stamps.Remove(k);
                repo.Verified.Racy.RemoveWhere(k => k.Equals(key, StringComparison.OrdinalIgnoreCase) || k.StartsWith(below, StringComparison.OrdinalIgnoreCase));
                try
                {
                    if (File.Exists(path)) { FileInfo f = new(path); stamps[Key(repo, f.FullName)] = (f.Length, f.LastWriteTimeUtc.Ticks); }
                    else if (Directory.Exists(path))
                    {
                        stamps[Key(repo, Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))] = FolderStamp;
                        Add(repo, stamps, new DirectoryInfo(path));
                    }
                    for (string? dir = Path.GetDirectoryName(path); dir is not null && Watched(repo, dir) && !Roots(repo).Contains(dir, StringComparer.OrdinalIgnoreCase) && Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
                        stamps[Key(repo, dir)] = FolderStamp;   // a folder the write made (notes/ for the first note)
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // moving under us: the next look reports it
            }
        }
    }

    /// <summary>The app's own write, delete or move (<see cref="OpenSpecStoreModule.Touch"/>): its stamps are taken in and the version moves once; stamps that were the files as they are stay so.</summary>
    internal static void Adopted(Repo repo, IEnumerable<string> paths)
    {
        lock (repo.Verified)
        {
            bool wasCurrent = Current(repo, repo.Verified);
            Adopt(repo, paths);
            long version = Interlocked.Increment(ref repo.Version);
            if (wasCurrent) repo.Verified.Version = version;
        }
    }

    /// <summary>
    /// Whether a path the file system reported is as the last look or the app's own write left it: the same stamp (not racy), a folder that was there, or gone and not held (a temp file the app wrote
    /// and moved). A path the walk does not cover is never news. False before the first look.
    /// </summary>
    internal static bool Known(Repo repo, string path)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Watched(repo, full)) return true;
        lock (repo.Verified)
        {
            if (repo.Verified.Stamps is not { } stamps) return false;
            try
            {
                FileInfo f = new(full);
                string key = Key(repo, full);
                if (f.Exists) return stamps.TryGetValue(key, out (long Length, long Ticks) held) && held == (f.Length, f.LastWriteTimeUtc.Ticks) && !repo.Verified.Racy.Contains(key);
                if (Directory.Exists(full)) return stamps.TryGetValue(key, out (long Length, long Ticks) folder) && folder == FolderStamp;
                return !stamps.ContainsKey(key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Whether a path is one the look covers: under the change folders or the main specs, or the config file.</summary>
    private static bool Watched(Repo repo, string path)
    {
        string full = Path.GetFullPath(path);
        return full.Equals(Path.GetFullPath(Queries.ConfigFile(repo.Root)), StringComparison.OrdinalIgnoreCase)
            || Roots(repo).Any(r => full.StartsWith(r, StringComparison.OrdinalIgnoreCase) && (full.Length == r.Length || full[r.Length] is '\\' or '/'));
    }

    private static string[] Roots(Repo repo) => [Path.GetFullPath(Path.Combine(repo.OpenSpec, "changes")), Path.GetFullPath(Path.Combine(repo.OpenSpec, "specs"))];

    /// <summary>
    /// The key a stamp is held by: the path inside the repository (<c>openspec\changes\x\.openspec.yaml</c>), so the 105,000 stamps of a 50x board do not each hold the repository's path (#wi254 2.18).
    /// A path outside the repository is its own key.
    /// </summary>
    internal static string Key(Repo repo, string full)
    {
        string root = repo.Root;
        return full.Length > root.Length + 1 && full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full[root.Length] is '\\' or '/' ? full[(root.Length + 1)..] : full;
    }

    /// <summary>The full path of a stamp's key.</summary>
    internal static string Full(Repo repo, string key) => Path.IsPathRooted(key) ? key : Path.Join(repo.Root, key);

    /// <summary>The key of an entry the listing found, from its folder and name (no full path made).</summary>
    private static string Key(int cut, ReadOnlySpan<char> folder, ReadOnlySpan<char> name) =>
        folder.Length > cut ? string.Concat(folder[cut..], [Path.DirectorySeparatorChar], name) : name.ToString();

    /// <summary>
    /// What a part-look at <paramref name="under"/> lists: for each path the change folder it is in (changes/&lt;name&gt; or changes/archive/&lt;name&gt;), the spec folder (specs/&lt;name&gt;) or the file itself
    /// (config.yaml, the project's events.log). Null when a path is the changes or specs folder itself (or archive/): a whole look. Paths the walk does not cover are left out.
    /// </summary>
    private static string[]? Scopes(Repo repo, IReadOnlyCollection<string> under)
    {
        string[] roots = Roots(repo);
        string config = Path.GetFullPath(Queries.ConfigFile(repo.Root));
        HashSet<string> scopes = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in under)
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Equals(config, StringComparison.OrdinalIgnoreCase)) { scopes.Add(config); continue; }
            foreach (string root in roots)
            {
                if (full.Equals(root, StringComparison.OrdinalIgnoreCase)) return null;
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                string[] parts = full[(root.Length + 1)..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
                bool archive = root == roots[0] && parts[0].Equals("archive", StringComparison.OrdinalIgnoreCase);
                if (archive && parts.Length == 1) return null;
                scopes.Add(Path.Combine(root, archive ? Path.Combine(parts[0], parts[1]) : parts[0]));
            }
        }
        return [.. scopes];
    }

    private static bool InScope(string path, string[] scopes) =>
        scopes.Any(s => path.StartsWith(s, StringComparison.OrdinalIgnoreCase) && (path.Length == s.Length || path[s.Length] is '\\' or '/'));

    /// <summary>
    /// The one listing: every file and folder under the change folders and the main specs, and the config file, with size and modified time (a folder: <see cref="FolderStamp"/>), and the hash of each
    /// unit (<see cref="Units"/>) made from the same entries. The units are listed side by side (#wi254 2.16: at 50 times the owner's board, 105,000 entries, ~1.1 s one after the other, ~0.3 s eight at once).
    /// </summary>
    private static (Dictionary<string, (long Length, long Ticks)> Stamps, Dictionary<string, ulong> Hashes) List(Repo repo)
    {
        (List<string> units, List<string> folders) = Units(repo);
        (Dictionary<string, (long Length, long Ticks)> stamps, Dictionary<string, ulong> hashes) = List(repo, units);
        foreach (string folder in folders) stamps[Key(repo, folder)] = FolderStamp;   // changes/archive itself (a unit's parent, no unit of its own)
        return (stamps, hashes);
    }

    /// <summary>The listing of some units only (a change folder with the folder itself, a spec folder, a file), side by side, with each one's hash. Stamps by key (<see cref="Key(Repo, string)"/>).</summary>
    private static (Dictionary<string, (long Length, long Ticks)> Stamps, Dictionary<string, ulong> Hashes) List(Repo repo, IReadOnlyCollection<string> scopes)
    {
        var parts = new (string Unit, List<(string Path, long Length, long Ticks)>? Entries, ulong Hash)[scopes.Count];
        string[] all = [.. scopes];
        int cut = repo.Root.Length + 1;
        Parallel.For(0, all.Length, Side, i =>
        {
            string scope = all[i];
            DirectoryInfo dir = new(scope);
            List<(string, long, long)>? entries = null;
            ulong hash = 0;
            if (dir.Exists)
            {
                entries = [(Key(repo, dir.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), FolderStamp.Length, FolderStamp.Ticks)];
                foreach ((string key, long length, long ticks, ulong h) in new System.IO.Enumeration.FileSystemEnumerable<(string, long, long, ulong)>(scope, (ref System.IO.Enumeration.FileSystemEntry e) =>
                {
                    (long len, long tk) = e.IsDirectory ? FolderStamp : (e.Length, e.LastWriteTimeUtc.UtcTicks);
                    return (Key(cut, e.Directory, e.FileName), len, tk, Mix(EntryHash(e.Directory, e.FileName, len, tk)));   // the hash of the full path, as HashOf makes it
                }, Everything))
                {
                    entries.Add((key, length, ticks));
                    hash += h;
                }
            }
            else if (new FileInfo(scope) is { Exists: true } f)
            {
                entries = [(Key(repo, f.FullName), f.Length, f.LastWriteTimeUtc.Ticks)];
                hash = Mix(EntryHash(f.FullName, [], f.Length, f.LastWriteTimeUtc.Ticks));
            }
            parts[i] = (scope.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), entries, hash);
        });
        Dictionary<string, (long Length, long Ticks)> stamps = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ulong> hashes = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string unit, List<(string Path, long Length, long Ticks)>? entries, ulong hash) in parts)
        {
            if (entries is null) continue;   // gone
            foreach ((string path, long length, long ticks) in entries) stamps[path] = (length, ticks);
            hashes[unit] = hash;
        }
        return (stamps, hashes);
    }

    private static readonly EnumerationOptions Everything = new() { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
    private static readonly ParallelOptions Side = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) };

    /// <summary>
    /// The units of the walk (#wi254 2.16): each change folder (changes/&lt;name&gt;, changes/archive/&lt;name&gt;), each spec folder and each file at the top of changes/ or specs/, and config.yaml, by
    /// full path; and the folders that hold units without being one (changes/archive). Three short listings, no file opened.
    /// </summary>
    private static (List<string> Units, List<string> Folders) Units(Repo repo) => Units(repo, null);

    /// <summary>The units with, in <paramref name="folder"/>, whether each is a folder as the listing saw it (#wi254 2.18: no second look per unit to ask).</summary>
    private static (List<string> Units, List<string> Folders) Units(Repo repo, List<bool>? folder)
    {
        List<string> units = [], folders = [];
        string[] roots = Roots(repo);
        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach ((string entry, bool isDir) in Entries(root))
            {
                if (root == roots[0] && isDir && Path.GetFileName(entry).Equals("archive", StringComparison.OrdinalIgnoreCase))
                {
                    folders.Add(entry);
                    foreach ((string inner, bool innerDir) in Entries(entry)) { units.Add(inner); folder?.Add(innerDir); }
                }
                else { units.Add(entry); folder?.Add(isDir); }
            }
        }
        string config = Path.GetFullPath(Queries.ConfigFile(repo.Root));
        if (File.Exists(config)) { units.Add(config); folder?.Add(false); }
        return (units, folders);
    }

    private static System.IO.Enumeration.FileSystemEnumerable<(string, bool)> Entries(string dir) =>
        new(dir, (ref System.IO.Enumeration.FileSystemEntry e) => (e.ToFullPath(), e.IsDirectory), new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });

    /// <summary>
    /// The units whose listing differs from the held stamps (by hash, no string made per file; units hashed side by side), that hold a racy file, that the app wrote in since (<see cref="VerifiedState.Unsure"/>),
    /// or that went; null when the shape above the units moved (changes/archive came or went): the whole tree is listed.
    /// </summary>
    private static string[]? ChangedUnits(Repo repo, VerifiedState v)
    {
        List<bool> isDir = [];
        (List<string> units, List<string> folders) = Units(repo, isDir);
        string archive = Path.Combine(Roots(repo)[0], "archive");
        if (folders.Count > 0 != v.Stamps!.ContainsKey(Key(repo, archive))) return null;
        HashSet<string> racy = new(v.Racy.Select(p => UnitOf(repo, Full(repo, p))).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        bool[] differs = new bool[units.Count];
        Parallel.For(0, units.Count, Side, i =>
        {
            string unit = units[i];
            differs[i] = racy.Contains(unit) || v.Unsure.Contains(unit) || !v.Units.TryGetValue(unit, out ulong held) || held != HashOf(unit, isDir[i]);
        });
        HashSet<string> now = new(units, StringComparer.OrdinalIgnoreCase);
        string[] changed = [.. units.Where((u, i) => differs[i]), .. v.Units.Keys.Concat(v.Unsure).Where(u => !now.Contains(u)).Distinct(StringComparer.OrdinalIgnoreCase)];
        return changed.Length > ManyUnits ? null : changed;   // a checkout or a pull that moved many: one whole listing (a part-look compares every held path with each unit)
    }

    /// <summary>Above this many units that moved, a whole look lists the whole tree instead of each unit.</summary>
    private const int ManyUnits = 64;


    /// <summary>The hash of one unit's listing as it is now, the same as <see cref="List(IReadOnlyCollection{string})"/> makes from its entries, without a string per entry.</summary>
    private static ulong HashOf(string unit, bool folder)
    {
        if (!folder)
        {
            FileInfo f = new(unit);
            if (f.Exists) return Mix(EntryHash(f.FullName, [], f.Length, f.LastWriteTimeUtc.Ticks));
            return Directory.Exists(unit) ? HashOf(unit, true) : 0;   // a folder now, or gone
        }
        ulong hash = 0;
        try
        {
            foreach (ulong h in new System.IO.Enumeration.FileSystemEnumerable<ulong>(unit, (ref System.IO.Enumeration.FileSystemEntry e) =>
                Mix(EntryHash(e.Directory, e.FileName, e.IsDirectory ? FolderStamp.Length : e.Length, e.IsDirectory ? FolderStamp.Ticks : e.LastWriteTimeUtc.UtcTicks)), Everything))
                hash += h;
        }
        catch (DirectoryNotFoundException) { return File.Exists(unit) ? HashOf(unit, false) : 0; }   // gone since the listing (or a file now): it differs
        return hash;
    }

    /// <summary>
    /// The hash of an entry: its folder and name (case ignored; a unit file is hashed as its whole path with no name, the same way each time) with its size and time. The process's own string hash,
    /// vectorized (#wi254 2.18: not a character at a time over 105,000 full paths); the hashes live in memory only.
    /// </summary>
    private static ulong EntryHash(ReadOnlySpan<char> folderOrPath, ReadOnlySpan<char> name, long length, long ticks)
    {
        ulong h = ((ulong)(uint)string.GetHashCode(folderOrPath, StringComparison.OrdinalIgnoreCase) << 32) | (uint)string.GetHashCode(name, StringComparison.OrdinalIgnoreCase);
        h = (h ^ (ulong)length) * 1099511628211UL;
        return (h ^ (ulong)ticks) * 1099511628211UL;
    }

    /// <summary>Spreads one entry's hash before it is summed into its unit's (the sum does not depend on the order the entries came in).</summary>
    private static ulong Mix(ulong h)
    {
        h ^= h >> 33; h *= 0xff51afd7ed558ccdUL; h ^= h >> 33; h *= 0xc4ceb9fe1a85ec53UL;
        return h ^ (h >> 33);
    }

    /// <summary>The unit a path is in (see <see cref="Units"/>), by full path; null for a root, changes/archive itself, or a path the walk does not cover.</summary>
    private static string? UnitOf(Repo repo, string path)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string config = Path.GetFullPath(Queries.ConfigFile(repo.Root));
        if (full.Equals(config, StringComparison.OrdinalIgnoreCase)) return config;
        string[] roots = Roots(repo);
        foreach (string root in roots)
        {
            if (full.Length <= root.Length + 1 || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full[root.Length] is not ('\\' or '/')) continue;
            int cut = full.IndexOfAny(['\\', '/'], root.Length + 1);
            string first = cut < 0 ? full : full[..cut];
            if (root != roots[0] || !Path.GetFileName(first).Equals("archive", StringComparison.OrdinalIgnoreCase)) return first;
            if (cut < 0) return null;   // changes/archive itself
            int next = full.IndexOfAny(['\\', '/'], cut + 1);
            return next < 0 ? full : full[..next];
        }
        return null;
    }

    private static void Add(Repo repo, Dictionary<string, (long Length, long Ticks)> stamps, DirectoryInfo dir)
    {
        foreach (FileSystemInfo info in dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            stamps[Key(repo, info.FullName)] = info is FileInfo f ? (f.Length, f.LastWriteTimeUtc.Ticks) : FolderStamp;
    }

    /// <summary>The content hash of a file; null when it cannot be read now (then it is reported as before).</summary>
    private static byte[]? Hash(string path)
    {
        try { return System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void Raise(Repo repo)
    {
        Action? changed;
        lock (repo.Owner.Repos) changed = repo.Owner.Changed;
        // a listener that throws on a timer's thread ends the process; files still moving are the usual cause, and the next look raises again
        try { changed?.Invoke(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>What the last look at a repository saw: the stamp of each file, which of them were racy, when, and the repository's versions right after it (while they hold, the stamps are current).</summary>
internal sealed class VerifiedState
{
    /// <summary>The stamps by key: the path inside the repository (<see cref="Verification.Key"/>).</summary>
    public Dictionary<string, (long Length, long Ticks)>? Stamps;
    public HashSet<string> Racy = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per unit of the walk (a change folder, a spec folder, a file at the top), the hash of its listing as the stamps hold it (#wi254 2.16): a whole look lists only the units whose hash moved.</summary>
    public Dictionary<string, ulong> Units = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Units the app wrote in since their hash was taken (their stamps were adopted): the next whole look lists them.</summary>
    public readonly HashSet<string> Unsure = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The content hash of each racy file as the look that found it racy read it (#wi254 2.12).</summary>
    public readonly Dictionary<string, byte[]> RacyHash = new(StringComparer.OrdinalIgnoreCase);
    public DateTime At;
    public long Version = -1, Outside = -1;
}
