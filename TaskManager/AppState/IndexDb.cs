using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Notes.PublicDTOs;
using TaskManager.Helpers;
using WorkItems.PublicDTOs;

namespace TaskManager.AppState;

/// <summary>One search result: an item or a note, its number, the item it belongs to, its title, a snippet with the words found in [brackets], and its bm25 rank (lower is better).</summary>
public sealed record SearchHit(string Kind, int Id, int ItemId, string Title, string Snippet, double Rank);

/// <summary>
/// The persisted index of one repository (#wi254 C8, decision 5 #n977): one SQLite database per repository in <see cref="Paths.Index"/> (<c>&lt;name&gt;-&lt;hash12&gt;.db</c>, WAL, <c>synchronous=NORMAL</c>,
/// <c>user_version</c> = <see cref="SchemaVersion"/>). It is a cache: the board files win, and a database of another version, of another place, or that SQLite finds damaged is deleted and built again
/// from the files (no SQL migrations). Written only by the repository's board writer, through its one read-write connection, in one transaction per command after the command's file writes
/// (<see cref="Commit"/>); the readers (descriptions, events, search, other processes) use read-only connections (<c>Mode=ReadOnly</c>). Tables: meta, folders (with the look of the folder and of
/// its notes), stamps, items (the item as JSON plus the columns the board paints by and its description), notes (with bodies), events, and the FTS5 tables items_fts / notes_fts (porter), kept in step
/// by triggers. The <c>writer.lock</c> of decision 3 is not this class's: SQLite serializes transactions, not the ownership of the board files.
/// </summary>
internal sealed partial class IndexDb : IDisposable
{
    /// <summary>Goes up when the schema or what is kept changes; a database of another version is deleted and built again from the files.</summary>
    internal const int SchemaVersion = 7;   // 3 (#wi254 C8b): a note's title column is its own title (no frontmatter problem), and a notes folder's look is the one both sides make (NotesLook); 4 (2.19): a note's content hash (added to a 3 in place: its rows' hashes unknown until written again); 5 (#wi263): the chat index (chats, chat_turns, chat_fts), added to a 4 in place and filled from the chat files; 6 (#wi280 B): the chats table gets the chat's number, name, work item, thread, anchor and last activity, added to a 5 in place and filled by reading the chat files again; 7 (#wi280 D): a chat line's own time and its extras (a tool's id, status and title, an injected prompt) in chat_turns.data, added to a 6 in place and filled by reading the chat files again

    private const int PoolSize = 4;

    private static readonly JsonSerializerOptions ItemJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IgnoreReadOnlyProperties = true,   // WorkItem.AgentUnreviewed is computed
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new LocalTimeAsUtc() },
    };

    private const string Schema = """
        CREATE TABLE meta(key TEXT PRIMARY KEY, value) WITHOUT ROWID;
        CREATE TABLE folders(path TEXT PRIMARY KEY, archived INT NOT NULL DEFAULT 0, racy INT NOT NULL DEFAULT 0, stored_id INT, fingerprint TEXT, notes_fp TEXT);
        CREATE TABLE stamps(folder TEXT NOT NULL, path TEXT NOT NULL, size INT, mtime INT, own INT NOT NULL DEFAULT 0, PRIMARY KEY(folder, path)) WITHOUT ROWID;
        CREATE TABLE items(n INTEGER PRIMARY KEY, folder TEXT NOT NULL UNIQUE, id INT NOT NULL, title TEXT NOT NULL, status TEXT, feature TEXT, label TEXT, priority TEXT,
                           created TEXT, modified TEXT, started TEXT, due TEXT, archived INT NOT NULL, hidden INT NOT NULL, warning TEXT,
                           description TEXT NOT NULL DEFAULT '', desc_stamp TEXT, events_stamp TEXT, json TEXT NOT NULL);
        CREATE INDEX items_board ON items(archived, status);
        CREATE INDEX items_id ON items(id);
        CREATE TABLE notes(n INTEGER PRIMARY KEY, id INT NOT NULL, item_id INT NOT NULL, folder TEXT NOT NULL, path TEXT NOT NULL UNIQUE, kind TEXT, title TEXT NOT NULL, by TEXT,
                           created TEXT, modified TEXT, stamp TEXT, file_number INT NOT NULL, meta TEXT NOT NULL, body TEXT NOT NULL, hash INT);
        CREATE INDEX notes_folder ON notes(folder);
        CREATE INDEX notes_item ON notes(item_id);
        CREATE TABLE events(folder TEXT NOT NULL, n INT NOT NULL, at TEXT NOT NULL, by TEXT, kind TEXT NOT NULL, text TEXT, from_id INT, via TEXT, eid TEXT, PRIMARY KEY(folder, n)) WITHOUT ROWID;
        CREATE VIRTUAL TABLE items_fts USING fts5(title, description, content='items', content_rowid='n', tokenize='porter unicode61 remove_diacritics 2');
        CREATE VIRTUAL TABLE notes_fts USING fts5(title, body, content='notes', content_rowid='n', tokenize='porter unicode61 remove_diacritics 2');
        CREATE TRIGGER items_ai AFTER INSERT ON items BEGIN INSERT INTO items_fts(rowid, title, description) VALUES (new.n, new.title, new.description); END;
        CREATE TRIGGER items_ad AFTER DELETE ON items BEGIN INSERT INTO items_fts(items_fts, rowid, title, description) VALUES ('delete', old.n, old.title, old.description); END;
        CREATE TRIGGER items_au AFTER UPDATE OF title, description ON items BEGIN
            INSERT INTO items_fts(items_fts, rowid, title, description) VALUES ('delete', old.n, old.title, old.description);
            INSERT INTO items_fts(rowid, title, description) VALUES (new.n, new.title, new.description); END;
        CREATE TRIGGER notes_ai AFTER INSERT ON notes BEGIN INSERT INTO notes_fts(rowid, title, body) VALUES (new.n, new.title, new.body); END;
        CREATE TRIGGER notes_ad AFTER DELETE ON notes BEGIN INSERT INTO notes_fts(notes_fts, rowid, title, body) VALUES ('delete', old.n, old.title, old.body); END;
        CREATE TRIGGER notes_au AFTER UPDATE OF title, body ON notes BEGIN
            INSERT INTO notes_fts(notes_fts, rowid, title, body) VALUES ('delete', old.n, old.title, old.body);
            INSERT INTO notes_fts(rowid, title, body) VALUES (new.n, new.title, new.body); END;
        """ + ChatSchema;

    /// <summary>The repository's root (full path, no trailing separator).</summary>
    internal string Root { get; }

    /// <summary>The database file.</summary>
    internal string File { get; }

    private readonly string folder;
    private readonly CacheState caches;
    private readonly object gate = new();   // the read-write connection and what the database holds: one user at a time (the writer, a restore during a pass, the paint)
    private SqliteConnection? rw;
    private readonly ConcurrentBag<SqliteConnection> pool = [];
    private readonly SemaphoreSlim slots = new(PoolSize, PoolSize);
    private bool disabled, building, checkedOnce;

    /// <summary>Per folder (relative path): the folder object the database holds and the number it was saved with; a reference that differs is written at the next commit.</summary>
    private readonly Dictionary<string, (ItemsCache.Folder Folder, int Id)> savedItems = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per folder (relative path): the hash of the notes look the database holds rows of (0: no notes; <see cref="Unknown"/>: rows of a look it did not trust, written again).</summary>
    private readonly Dictionary<string, long> noteLooks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per folder in the database (relative path): a hash of its look and of its notes' look, whether it is archived and racy, and the number saved. What a restore checks before it queries.</summary>
    private readonly Dictionary<string, (long Look, long Notes, bool Archived, bool Racy, int Id)> rows = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, string> savedMeta = new(StringComparer.Ordinal);
    private int searches, ftsChanges;

    /// <summary>How many rows the last commit wrote (a test and the log read it).</summary>
    internal int LastWritten { get; private set; }

    /// <summary>How many note rows the last commit wrote or deleted, and how many note files it read (a test reads them).</summary>
    internal int LastNoteRows { get; private set; }
    internal int LastNoteFilesRead { get; private set; }

    /// <summary>A commit wrote since the last maintenance (<see cref="Maintain"/>): the writer runs it when idle.</summary>
    internal bool Dirty { get; private set; }

    private IndexDb(string root, string folder, CacheState caches)
    {
        Root = root;
        this.folder = folder;
        this.caches = caches;
        File = PathFor(folder, root);
    }

    // ── Where, and the registry ──

    internal static string Key(string root) => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>The database of a repository: its folder name for the eye and a hash of its full path (lower-cased) so two repositories of one name do not meet.</summary>
    internal static string PathFor(string folder, string repo) => Path.Combine(folder, Slug(repo) + ".db");

    /// <summary>The JSON index of format 1 (before #wi254 C8): deleted once the database was built.</summary>
    internal static string OldJsonFor(string folder, string repo) => Path.Combine(folder, Slug(repo) + ".json");

    private static string Slug(string repo)
    {
        string full = Key(repo);
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..12];
        string name = new([.. Path.GetFileName(full).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')]);
        return (name.Length > 0 ? name : "repo") + "-" + hash;
    }

    /// <summary>The database of <paramref name="root"/> in the caches of the code running (null while no index folder is set: the tests' default).</summary>
    internal static IndexDb? Of(string? root)
    {
        if (string.IsNullOrEmpty(root)) return null;
        CacheState s = Caches.S;
        if (s.Items.IndexFolder is not string where) return null;
        IndexDb db = s.Indexes.GetOrAdd(Key(root), k => new IndexDb(k, where, s));
        Exits(db);
        return db.disabled ? null : db;
    }

    /// <summary>Closes the database of <paramref name="root"/> (all of them without one) in the caches of the code running: the next use opens it again.</summary>
    internal static void Release(string? root = null)
    {
        foreach ((string key, IndexDb db) in Caches.S.Indexes.ToArray())
            if (root is null || string.Equals(key, Key(root), StringComparison.OrdinalIgnoreCase))
            {
                Caches.S.Indexes.TryRemove(key, out _);
                db.Dispose();
            }
    }

    private static readonly ConcurrentDictionary<IndexDb, byte> All = new();
    private static int exitHooked;

    /// <summary>At the process's exit every open database is checkpointed (the WAL truncated), its FTS optimized when it changed, and closed.</summary>
    private static void Exits(IndexDb db)
    {
        All.TryAdd(db, 0);
        if (Interlocked.Exchange(ref exitHooked, 1) == 1) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (IndexDb open in All.Keys)
                try { open.Maintain(optimizeFts: open.ftsChanges > 0, timeout: 2000); open.Dispose(); }
                catch (Exception) { }   // a cache: the next start checks it
        };
    }

    // ── Connections ──

    private SqliteConnection OpenRw()
    {
        Directory.CreateDirectory(folder);
        SqliteConnection c = new(new SqliteConnectionStringBuilder { DataSource = File, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        try
        {
            c.Open();
            Exec(c, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
            return c;
        }
        catch { c.Dispose(); throw; }   // a damaged file must not stay open: it is deleted next
    }

    /// <summary>A read-only connection to a repository's database, as any process may open it (the readers here, a CLI, a second app).</summary>
    internal static SqliteConnection OpenReadOnly(string file)
    {
        SqliteConnection c = new(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try
        {
            c.Open();
            Exec(c, "PRAGMA busy_timeout=5000;");
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    /// <summary>Runs <paramref name="read"/> on a read-only connection of the pool (at most <see cref="PoolSize"/> at once), off the writer's connection: it never waits for a commit (WAL).</summary>
    internal T Read<T>(Func<SqliteConnection, T> read)
    {
        caches.IndexBeforeRead?.Invoke();
        slots.Wait();
        try
        {
            if (!pool.TryTake(out SqliteConnection? c)) c = OpenReadOnly(File);
            bool keep = true;
            try { return read(c); }
            catch (SqliteException) { keep = false; throw; }
            finally { if (keep) pool.Add(c); else c.Dispose(); }
        }
        finally { slots.Release(); }
    }

    private void ClosePool()
    {
        int taken = 0;
        for (; taken < PoolSize; taken++) if (!slots.Wait(2000)) break;   // the readers in flight end first
        while (pool.TryTake(out SqliteConnection? c)) c.Dispose();
        if (taken > 0) slots.Release(taken);
    }

    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    /// <summary>The read-write connection, opened (and the schema made, or the database built again when it is of another version, another place or unreadable) on first use. Under <see cref="gate"/>.</summary>
    private SqliteConnection Rw()
    {
        if (rw is not null) return rw;
        try
        {
            rw = OpenRw();
            long version = (long)(Scalar(rw, "PRAGMA user_version") ?? 0L);
            if (version == 0 && (long)(Scalar(rw, "SELECT count(*) FROM sqlite_master") ?? 0L) == 0) { CreateSchema(rw); return rw; }
            if (version == 3)   // #wi254 2.19: the content hash column is added in place (a rebuild of a large board takes minutes); the rows' hashes are unknown until a note is written again
            {
                Exec(rw, "ALTER TABLE notes ADD COLUMN hash INT; PRAGMA user_version=4;");
                version = 4;
            }
            if (version == 4)   // #wi263: the chat tables are added in place (the items and notes are kept); the chats are read from the files by the first IndexChats
            {
                Exec(rw, ChatSchema + $"PRAGMA user_version={SchemaVersion};");   // the chat tables as they are now: with the identity columns
                version = SchemaVersion;
            }
            if (version == 5)   // #wi280 B: the identity columns are added in place; the chat stamps are dropped so the first IndexChats reads the files again
            {
                Exec(rw, ChatIdentityColumns + "PRAGMA user_version=6;");
                version = 6;
            }
            if (version == 6)   // #wi280 D: the lines' extras column is added in place (a 5 made by the current schema has it already); the stamps are dropped again so every chat file is read for its lines' own times
            {
                if ((long)(Scalar(rw, "SELECT count(*) FROM pragma_table_info('chat_turns') WHERE name = 'data'") ?? 0L) == 0) Exec(rw, ChatTurnData);
                Exec(rw, $"DELETE FROM chat_turns; DELETE FROM chats; PRAGMA user_version={SchemaVersion};");
                version = SchemaVersion;
            }
            if (version != SchemaVersion) { Log().LogInformation("The index of {Root} is of version {Version}, not {Schema}: it is built again from the files", Name, version, SchemaVersion); return Recreate(); }
            string? repo = Scalar(rw, "SELECT value FROM meta WHERE key='repo'") as string;
            if (repo is not null && !string.Equals(Key(repo), Root, StringComparison.OrdinalIgnoreCase)) { Log().LogInformation("The index file of {Root} is of {Other}: built again", Name, repo); return Recreate(); }
            LoadRows(rw);
            return rw;
        }
        catch (SqliteException e)
        {
            Log().LogWarning(e, "The index of {Root} cannot be read ({Message}): it is built again from the files", Name, e.Message);
            return Recreate();
        }
    }

    private void CreateSchema(SqliteConnection c)
    {
        using SqliteTransaction tx = c.BeginTransaction();
        Exec(c, Schema, tx);
        Exec(c, $"PRAGMA user_version={SchemaVersion}", tx);
        tx.Commit();
        building = true;
        rows.Clear();
        savedItems.Clear();
        noteLooks.Clear();
        savedMeta = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Deletes the database (its -wal and -shm too) and makes an empty one: what follows writes every folder again from the files, as a first start does. When the file cannot be deleted (another
    /// process reads it) its tables are dropped instead; when even that fails the index is off for this run (the board works from the files). Under <see cref="gate"/>.
    /// </summary>
    private SqliteConnection Recreate()
    {
        rw?.Dispose();
        rw = null;
        ClosePool();
        bool deleted = true;
        foreach (string f in new[] { File, File + "-wal", File + "-shm" })
            try { System.IO.File.Delete(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { deleted = false; }
        try
        {
            rw = OpenRw();
            if (!deleted)
            {
                List<string> drops = [];
                using (SqliteCommand list = rw.CreateCommand())
                {
                    list.CommandText = "SELECT type, name FROM sqlite_master WHERE type IN ('table','trigger') AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '%_fts_%'";
                    using SqliteDataReader r = list.ExecuteReader();
                    while (r.Read()) drops.Add($"DROP {(r.GetString(0) == "table" ? "TABLE" : "TRIGGER")} IF EXISTS \"{r.GetString(1)}\";");
                }
                Exec(rw, string.Join('\n', drops.OrderBy(d => d.StartsWith("DROP TABLE", StringComparison.Ordinal))) + "\nPRAGMA user_version=0;");
            }
            CreateSchema(rw);
            return rw;
        }
        catch (SqliteException e)
        {
            Log().LogWarning(e, "The index of {Root} cannot be made again; the board is read from the files in this run", Name);
            rw?.Dispose();
            rw = null;
            disabled = true;
            throw;
        }
    }

    /// <summary>The Rebuild action and a damaged file: the database is deleted and made empty; the commit that follows writes every folder from the files (the caller reads them again first).</summary>
    internal void Rebuild()
    {
        lock (gate)
        {
            try { Recreate(); }
            catch (SqliteException) { }   // off for this run: said in the log
            checkedOnce = true;
        }
    }

    /// <summary>What the database holds of each folder, as hashes (the looks are not kept in memory): what a restore and the next commit compare with.</summary>
    private void LoadRows(SqliteConnection c)
    {
        rows.Clear();
        noteLooks.Clear();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "SELECT f.path, f.fingerprint, f.notes_fp, f.archived, f.racy, i.id FROM folders f LEFT JOIN items i ON i.folder = f.path";
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            string? notes = r.IsDBNull(2) ? null : r.GetString(2);
            long trusted = notes is null || notes == Untrusted ? 0 : Hash(notes);
            rows[r.GetString(0)] = (r.IsDBNull(1) ? 0 : Hash(r.GetString(1)), trusted, r.GetInt64(3) != 0, r.GetInt64(4) != 0, r.IsDBNull(5) ? 0 : (int)r.GetInt64(5));
            noteLooks[r.GetString(0)] = notes is null ? 0 : notes == Untrusted ? Unknown : trusted;
        }
        using SqliteCommand meta = c.CreateCommand();
        meta.CommandText = "SELECT key, value FROM meta";
        using SqliteDataReader m = meta.ExecuteReader();
        savedMeta = new(StringComparer.Ordinal);
        while (m.Read()) savedMeta[m.GetString(0)] = m.IsDBNull(1) ? "" : Convert.ToString(m.GetValue(1), CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>FNV-1a, 64 bits: the look of a folder held as a number (a different look that hashes the same is read from the files at its next change; it is a cache).</summary>
    internal static long Hash(string text)
    {
        ulong h = 14695981039346656037UL;
        foreach (char ch in text) { h ^= ch; h *= 1099511628211UL; }
        return (long)(h == 0 ? 1 : h);
    }

    private string Rel(string full) => Path.GetRelativePath(Root, full).Replace('\\', '/');
    private string Full(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
    private string Name => Path.GetFileName(Root);
    private static ILogger Log() => AppLog.Logger(nameof(IndexDb));

    // ── The start: paint from the database ──

    /// <summary>What a start paints from: the open (not archived) folders with their items, the notes of those folders, and the meta rows.</summary>
    internal sealed record Painted(IReadOnlyList<(string Dir, bool Racy, int? StoredId, string Fingerprint, WorkItem Item)> Folders,
        IReadOnlyDictionary<string, (string Fingerprint, IReadOnlyList<SavedNote> Notes)> Notes, IReadOnlyCollection<string> NoNotes, IReadOnlyDictionary<string, string> Meta);

    /// <summary>
    /// The board to paint at start, read from the database alone (no board file opened): the open folders and their notes (a partial load: archived folders, bodies of descriptions and events are
    /// read when asked). Null when there is nothing that fits: no database yet, another version, another place, unreadable (it is then deleted and built again by what follows). Records what it
    /// handed out as what the database holds, so the next commit writes only what changed since.
    /// </summary>
    internal Painted? Paint()
    {
        lock (gate)
        {
            try
            {
                SqliteConnection c = Rw();
                if (building || !savedMeta.ContainsKey("seq")) return null;
                if (!Directory.Exists(Path.Combine(Root, "openspec", "changes"))) return null;   // not plausible: the files it was read from are not there
                List<(string, bool, int?, string, WorkItem)> folders = [];
                using (SqliteCommand cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT f.path, f.racy, f.stored_id, f.fingerprint, i.json FROM folders f JOIN items i ON i.folder = f.path WHERE f.archived = 0";
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        WorkItem? item = JsonSerializer.Deserialize<WorkItem>(r.GetString(4), ItemJson);
                        if (item is null || r.IsDBNull(3)) continue;
                        folders.Add((Full(r.GetString(0)), r.GetInt64(1) != 0, r.IsDBNull(2) ? null : (int)r.GetInt64(2), r.GetString(3), item));
                    }
                }
                Dictionary<string, (string, IReadOnlyList<SavedNote>)> notes = new(StringComparer.OrdinalIgnoreCase);
                HashSet<string> none = new(StringComparer.OrdinalIgnoreCase);
                using (SqliteCommand cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT f.path, f.notes_fp FROM folders f WHERE f.archived = 0";
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read())
                        if (r.IsDBNull(1)) none.Add(Full(r.GetString(0)));
                        else if (r.GetString(1) != Untrusted) notes[Full(r.GetString(0))] = (r.GetString(1), []);
                }
                foreach ((string dir, List<SavedNote> list) in NotesOf(c, $"SELECT {NoteHeader} FROM notes n JOIN folders f ON f.path = n.folder WHERE f.archived = 0 ORDER BY n.folder, n.n", null))   // headers: no body (#wi254 C8b)
                    if (notes.TryGetValue(dir, out var held)) notes[dir] = (held.Item1, list);
                return new Painted(folders, notes, none, new Dictionary<string, string>(savedMeta));
            }
            catch (Exception e) when (e is SqliteException or JsonException or NotSupportedException)
            {
                Log().LogWarning(e, "Painting {Root} from its index failed; it is built again from the files", Name);
                try { Recreate(); } catch (SqliteException) { }
                return null;
            }
        }
    }

    /// <summary>The painted folders are what the database holds: the next commit compares with these objects.</summary>
    internal void Held(IEnumerable<(ItemsCache.Folder Folder, int Id)> folders)
    {
        lock (gate)
            foreach ((ItemsCache.Folder f, int id) in folders) savedItems[Rel(f.Dir)] = (f, id);
    }

    /// <summary>The columns of a note's header as <see cref="NotesOf"/> reads them.</summary>
    private const string NoteHeader = "n.folder, n.path, n.file_number, n.meta, n.title, n.stamp, n.created, n.modified";

    private List<(string Dir, List<SavedNote> Notes)> NotesOf(SqliteConnection c, string sql, Action<SqliteCommand>? bind)
    {
        List<(string, List<SavedNote>)> all = [];
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        bind?.Invoke(cmd);
        using SqliteDataReader r = cmd.ExecuteReader();
        string? at = null;
        List<SavedNote>? list = null;
        while (r.Read())
        {
            string dir = r.GetString(0);
            if (!string.Equals(dir, at, StringComparison.OrdinalIgnoreCase)) { at = dir; list = []; all.Add((Full(dir), list)); }
            list!.Add(new SavedNote(Full(r.GetString(1)), (int)r.GetInt64(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? "" : r.GetString(5), Time(r.GetString(6)), Time(r.GetString(7))));
        }
        return all;
    }

    // ── Restores: a folder whose look is the one the database holds is taken from it, not read ──

    /// <summary>
    /// The change folder <paramref name="dir"/> as the database holds it, when its look is the one given and it was not racy when saved (a pass meets a folder it holds no object of: an archived
    /// one after a partial paint, every folder after the app's start). Null: read it from the files.
    /// </summary>
    internal ItemsCache.Folder? RestoreFolder(string dir, bool archived, string fingerprint)
    {
        lock (gate)
        {
            try
            {
                SqliteConnection c = Rw();
                string rel = Rel(dir);
                if (!rows.TryGetValue(rel, out var row) || row.Racy || row.Archived != archived || row.Look != Hash(fingerprint)) return null;
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT f.stored_id, i.json, f.fingerprint FROM folders f JOIN items i ON i.folder = f.path WHERE f.path = $p";
                cmd.Parameters.AddWithValue("$p", rel);
                using SqliteDataReader r = cmd.ExecuteReader();
                if (!r.Read() || r.GetString(2) != fingerprint || JsonSerializer.Deserialize<WorkItem>(r.GetString(1), ItemJson) is not WorkItem item) return null;
                ItemsCache.Folder folder = ItemsCache.Restored(dir, archived, r.IsDBNull(0) ? null : (int)r.GetInt64(0), fingerprint, item, racy: false);
                savedItems[rel] = (folder, row.Id);
                return folder;
            }
            catch (Exception e) when (e is SqliteException or JsonException or NotSupportedException or InvalidOperationException) { return null; }
        }
    }

    /// <summary>Whether the database holds the change folder <paramref name="dir"/> with this look (a dictionary look-up, no query): a pass asks it before anything costlier.</summary>
    internal bool Holds(string dir, string fingerprint)
    {
        lock (gate) return rows.TryGetValue(Rel(dir), out var row) && !row.Racy && row.Look == Hash(fingerprint);
    }

    /// <summary>The notes folder <paramref name="notesDir"/> as the database holds it, when its look (the notes cache's) is the one given. Null: read it from the files.</summary>
    internal NotesFolderRead? RestoreNotes(string notesDir, long fingerprint, int workItemId)
    {
        lock (gate)
        {
            try
            {
                SqliteConnection c = Rw();
                string rel = Rel(Path.GetDirectoryName(notesDir)!);
                if (!rows.TryGetValue(rel, out var row) || row.Notes == 0 || row.Notes != fingerprint) return null;
                List<(string Dir, List<SavedNote> Notes)> found = NotesOf(c, $"SELECT {NoteHeader} FROM notes n WHERE n.folder = $p ORDER BY n.n",
                    cmd => cmd.Parameters.AddWithValue("$p", rel));
                return Notes.NotesApi.Restore(found.Count == 0 ? [] : found[0].Notes, workItemId);
            }
            catch (Exception e) when (e is SqliteException or JsonException or NotSupportedException or InvalidOperationException) { return null; }
        }
    }

    /// <summary>
    /// What the database holds of the notes of the notes folder <paramref name="notesDir"/> with their content hash, by file name, read on a read-only connection when first asked (#wi254 2.19): a
    /// notes read whose files' looks moved (a checkout) takes the header of a note whose text hashes the same from here instead of parsing it. Null for a note it does not hold with a hash.
    /// </summary>
    internal Func<string, (SavedNote Saved, long Hash)?> KnownNotes(string notesDir)
    {
        Dictionary<string, (SavedNote, long)>? rows = null;
        return name =>
        {
            if (rows is null)
            {
                rows = new(StringComparer.OrdinalIgnoreCase);
                try
                {
                    string rel = Rel(Path.GetDirectoryName(notesDir)!);
                    Read(c =>
                    {
                        using SqliteCommand cmd = c.CreateCommand();
                        cmd.CommandText = $"SELECT {NoteHeader}, n.hash FROM notes n WHERE n.folder = $p AND n.hash IS NOT NULL";
                        cmd.Parameters.AddWithValue("$p", rel);
                        using SqliteDataReader r = cmd.ExecuteReader();
                        while (r.Read())
                        {
                            SavedNote saved = new(Full(r.GetString(1)), (int)r.GetInt64(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? "" : r.GetString(5), Time(r.GetString(6)), Time(r.GetString(7)));
                            rows[Path.GetFileName(saved.File)] = (saved, r.GetInt64(8));
                        }
                        return 0;
                    });
                }
                catch (Exception e) when (e is SqliteException or InvalidOperationException or IOException) { }   // a cache: the notes are parsed
            }
            return rows.TryGetValue(name, out var row) ? row : null;
        };
    }

    // ── The writer's commit ──

    /// <summary>A test seam: called inside the commit's transaction, after its rows were written and before it commits (a test throws here: the transaction rolls back, as a kill would leave it).</summary>
    internal Action? BeforeCommit { get => caches.IndexBeforeCommit; }

    /// <summary>
    /// One transaction with what the index holds now that the database does not (#wi254 C8): every change folder whose object differs from the one saved (its folder row, stamps, item with its
    /// description and events read now, FTS by trigger), every notes folder likewise, the folders that went, and the meta (seq, git HEAD, statuses, the repairs' stamps, highest numbers). Run by the
    /// board writer after each command, in its scope. Nothing is written when nothing changed. A failure rolls the transaction back and keeps the saved state, so the next commit tries again; the
    /// files win either way. True when it wrote.
    /// </summary>
    internal bool Commit(long seq, bool own)
    {
        bool wasPending = Pending;   // a build in batches (this run's, or one a killed run left half done) ends with the commit that leaves nothing
        Pending = false;
        if (disabled) return false;
        if (ItemsCache.ForIndex(Root) is not { } items) return false;   // nothing verified to save yet (a board only painted is the database's own)
        lock (gate)
        {
            SqliteConnection c;
            try { c = Rw(); }
            catch (SqliteException) { return false; }
            if (!checkedOnce)   // once per run: a damaged file is built again (quick_check: a few ms today, ~0.2 s at 50x; off the window's thread)
            {
                checkedOnce = true;
                if (!building && Scalar(c, "PRAGMA quick_check") is not "ok") { Log().LogWarning("The index of {Root} failed its check: built again from the files", Name); c = Recreate(); }
            }
            bool wasBuilding = building || wasPending;
            DateTime now = DateTime.UtcNow;

            // what differs, folder by folder in board order: its item (the folder object differs from the one saved) and its notes (their look differs from the one saved, #wi254 C8b: from the
            // folder's own look, so the notes cache is not asked and no notes folder is listed here)
            List<(ItemsCache.Folder Folder, int Id, string Rel, bool Item, bool Notes)> work = [];
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < items.Folders.Count; i++)
            {
                ItemsCache.Folder f = items.Folders[i];
                string rel = Rel(f.Dir);
                if (!seen.Add(rel)) continue;
                int id = i < items.Ids.Count ? items.Ids[i] : 0;
                bool held = savedItems.TryGetValue(rel, out var had);
                bool item = !(held && ReferenceEquals(had.Folder, f) && had.Id == id);
                bool notes = noteLooks.GetValueOrDefault(rel, Unknown) != LookHash(f.NotesLook) || (held && had.Id != id && f.NotesLook.Length > 0);   // a number that moved moves its notes' item too
                if (item || notes) work.Add((f, id, rel, item, notes));
            }
            List<string> gone = [.. rows.Keys.Concat(savedItems.Keys).Where(k => !seen.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase)];

            Dictionary<string, string> meta = new(StringComparer.Ordinal)
            {
                ["schema"] = SchemaVersion.ToString(CultureInfo.InvariantCulture),
                ["repo"] = Root,
                ["seq"] = seq.ToString(CultureInfo.InvariantCulture),
                ["git_head"] = GitHead(Root),
                ["statuses"] = JsonSerializer.Serialize(items.Statuses),
                ["scanned"] = items.Scanned ?? "",
                ["notes_settled"] = items.NotesSettled ?? "",
                ["max_item_id"] = items.MaxItemId.ToString(CultureInfo.InvariantCulture),
                ["max_note_id"] = items.MaxNoteId.ToString(CultureInfo.InvariantCulture),
            };
            bool metaSame = meta.All(m => savedMeta.TryGetValue(m.Key, out string? v) && v == m.Value);
            if (work.Count == 0 && gone.Count == 0 && metaSame) return false;

            // one batch (#wi254 C8b): at most IndexBatchFolders folders and about IndexBatchTime; what is left is the next commit's, a writer command of its own, so what was queued meanwhile runs first.
            // The meta (with seq, what a start paints by) is written with the last batch only: a database left half built is not painted from, its folders are restored by the pass that follows.
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            int most = Math.Max(1, caches.IndexBatchFolders);
            List<(ItemsCache.Folder Folder, int Id, string Rel, bool Item, bool Notes)> done = [];
            List<(string Rel, long Look, long Trusted)> notesDone = [];
            int written = 0, noteRows = 0, noteFiles = 0;
            using (SqliteTransaction tx = c.BeginTransaction())
            {
                try
                {
                    foreach (string rel in gone) written += Delete(c, tx, rel, notesToo: true);
                    foreach (var w in work)
                    {
                        if (done.Count >= most || (done.Count > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(started) >= caches.IndexBatchTime)) break;
                        if (w.Item) written += WriteFolder(c, tx, w.Folder, w.Id, w.Rel, Bodies(w.Folder.Dir, now), own);
                        if (w.Notes)
                        {
                            (int n, int count, int read, long trusted) = WriteNotes(c, tx, w.Rel, w.Folder, w.Id, now);
                            written += n;
                            noteRows += count;
                            noteFiles += read;
                            notesDone.Add((w.Rel, LookHash(w.Folder.NotesLook), trusted));
                        }
                        done.Add(w);
                    }
                    Pending = done.Count < work.Count;
                    if (!Pending)
                        foreach ((string key, string value) in meta)
                            if (!savedMeta.TryGetValue(key, out string? v) || v != value) Run(c, tx, "INSERT INTO meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));
                    BeforeCommit?.Invoke();
                    tx.Commit();
                }
                catch (Exception e)
                {
                    Pending = false;
                    try { tx.Rollback(); } catch (SqliteException) { }
                    rows.Clear();
                    try { LoadRows(c); } catch (SqliteException) { }   // what the database holds after the rollback: the saved objects stay as they were, so the next commit writes these again
                    Log().LogWarning(e, "Saving the index of {Root} failed; the next command saves it", Name);
                    if (e is SqliteException { SqliteErrorCode: 11 or 26 }) try { Recreate(); } catch (SqliteException) { }   // SQLITE_CORRUPT, SQLITE_NOTADB
                    return false;
                }
            }

            foreach (string rel in gone) { rows.Remove(rel); savedItems.Remove(rel); noteLooks.Remove(rel); }
            foreach (var w in done.Where(w => w.Item))
            {
                w.Folder.Full = null;   // written: the board keeps the head alone
                savedItems[w.Rel] = (w.Folder, w.Id);
                long notesHash = rows.TryGetValue(w.Rel, out var r) ? r.Notes : 0;
                rows[w.Rel] = (Hash(w.Folder.Fingerprint), notesHash, w.Folder.Archived, Racy(w.Folder), w.Id);
            }
            foreach ((string rel, long look, long trusted) in notesDone)
            {
                noteLooks[rel] = look;
                if (rows.TryGetValue(rel, out var r)) rows[rel] = r with { Notes = trusted };
            }
            if (!Pending) foreach ((string key, string value) in meta) savedMeta[key] = value;
            building = building && Pending;
            Dirty = true;
            LastWritten = written;
            (LastNoteRows, LastNoteFilesRead) = (noteRows, noteFiles);
            ftsChanges += done.Count(w => w.Item) + noteRows;
            if (wasBuilding && !Pending)
            {
                Log().LogInformation("The index of {Root} was built: {Folders} folders, {Rows} rows in the last batch", Name, rows.Count, written);
                DropOldJson();
            }
            return true;
        }
    }

    /// <summary>Folders the last commit left to write (a first build of a large board): the writer queues <see cref="BoardWriter.IndexBuild"/> for the next batch.</summary>
    internal bool Pending { get; private set; }

    /// <summary>What <see cref="noteLooks"/> holds for a folder whose notes the database may hold under a look it does not trust (or not at all): never equal to a look, so they are written again.</summary>
    private const long Unknown = -1;

    /// <summary>A notes look as a number: 0 for no notes.</summary>
    private static long LookHash(string look) => look.Length == 0 ? 0 : Hash(look);

    /// <summary>A notes folder's look (<see cref="NotesLook(IEnumerable{ValueTuple{string, long, long}})"/>) as the hash the database compares it by (#wi254 2.18: the cache holds the hash, not the text).</summary>
    internal static long LookOf(string look) => LookHash(look);

    /// <summary>
    /// The look of a notes folder, the one way both sides make it: its <c>n*.md</c> files' <c>name|size|UTC ticks</c>, by name (ordinal), one per line (#wi254 C8b). The notes cache makes it from a
    /// listing of the folder; the index from the change folder's look (<see cref="NotesLook(string)"/>).
    /// </summary>
    internal static string NotesLook(IEnumerable<(string Name, long Length, long Ticks)> files) =>
        string.Join('\n', files.Where(f => IsNoteName(f.Name)).OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => f.Name + "|" + f.Length.ToString(CultureInfo.InvariantCulture) + "|" + f.Ticks.ToString(CultureInfo.InvariantCulture)));

    /// <summary>The notes look of a change folder, from its look's <c>notes/…|size|ticks</c> lines (no file listed).</summary>
    internal static string NotesLook(string folderFingerprint)
    {
        List<(string, long, long)> files = [];
        foreach (string line in folderFingerprint.Split('\n'))
        {
            if (!line.StartsWith("notes/", StringComparison.OrdinalIgnoreCase)) continue;
            string[] p = line[6..].Split('|');
            if (p.Length != 3 || p[0].Contains('/') || !long.TryParse(p[1], CultureInfo.InvariantCulture, out long size) || !long.TryParse(p[2], CultureInfo.InvariantCulture, out long ticks)) continue;
            files.Add((p[0], size, ticks));
        }
        return NotesLook(files);
    }

    private static bool IsNoteName(string name) => name.Length > 4 && (name[0] is 'n' or 'N') && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    private static bool Racy(ItemsCache.Folder f) => f.Racy || f.Read.Item.Warning is not null;   // a folder with a warning is read again at every start: its message may name paths

    /// <summary>A notes look with a file modified within <see cref="Stamps.Slack"/> of the commit is not trusted at the next start (it could hide an edit of the same size and time): it is read again.</summary>
    private static bool NotesTrusted(string look, DateTime now) =>
        look.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(l => long.TryParse(l[(l.LastIndexOf('|') + 1)..], CultureInfo.InvariantCulture, out long ticks) && !Stamps.Racy(ticks, now));

    private static (string? DescStamp, string Description, string? EventsStamp, IReadOnlyList<WorkItemEvent> Events) Bodies(string dir, DateTime now)
    {
        string? descStamp = StampOf(Path.Combine(dir, "proposal.md"), now), eventsStamp = StampOf(Path.Combine(dir, "events.log"), now);
        string description = "";
        IReadOnlyList<WorkItemEvent> events = [];
        try { description = WorkItems.WorkItemsApi.DescriptionAt(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { descStamp = null; }
        try { events = WorkItems.WorkItemsApi.EventsAt(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { eventsStamp = null; }
        return (descStamp, description, eventsStamp, events);
    }

    /// <summary>The look of a file as the readers compare it (<c>size|UTC ticks</c>, "-" when it is not there); null when its time is too close to now to be trusted.</summary>
    internal static string? StampOf(string file, DateTime now)
    {
        FileInfo info = new(file);
        if (!info.Exists) return "-";
        long ticks = info.LastWriteTimeUtc.Ticks;
        return Stamps.Racy(ticks, now) ? null : info.Length.ToString(CultureInfo.InvariantCulture) + "|" + ticks.ToString(CultureInfo.InvariantCulture);
    }

    private static int Run(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach ((string name, object? value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    private static int Delete(SqliteConnection c, SqliteTransaction tx, string rel, bool notesToo) =>
        Run(c, tx, "DELETE FROM items WHERE folder = $p", ("$p", rel)) + Run(c, tx, "DELETE FROM stamps WHERE folder = $p", ("$p", rel)) + Run(c, tx, "DELETE FROM events WHERE folder = $p", ("$p", rel))
        + (notesToo ? Run(c, tx, "DELETE FROM notes WHERE folder = $p", ("$p", rel)) : 0) + Run(c, tx, "DELETE FROM folders WHERE path = $p", ("$p", rel));

    private int WriteFolder(SqliteConnection c, SqliteTransaction tx, ItemsCache.Folder f, int id, string rel, (string? DescStamp, string Description, string? EventsStamp, IReadOnlyList<WorkItemEvent> Events) body, bool own)
    {
        // an archived folder is held as its head (#wi254 2.16): its whole item is the read the pass kept for this commit, else (its number moved) its folder read again
        WorkItem item = !f.Archived ? f.Read.Item : f.Full?.Item ?? WorkItems.WorkItemsApi.ReadFolder(f.Dir, archived: true)?.Item ?? throw new IOException($"{Path.GetFileName(f.Dir)} could not be read");
        int n = Run(c, tx, "INSERT INTO folders(path, archived, racy, stored_id, fingerprint) VALUES ($p, $a, $r, $s, $f) ON CONFLICT(path) DO UPDATE SET archived = excluded.archived, racy = excluded.racy, stored_id = excluded.stored_id, fingerprint = excluded.fingerprint",
            ("$p", rel), ("$a", f.Archived ? 1 : 0), ("$r", Racy(f) ? 1 : 0), ("$s", f.Read.StoredId), ("$f", f.Fingerprint));
        n += Run(c, tx, "DELETE FROM stamps WHERE folder = $p", ("$p", rel));
        using (SqliteCommand stamp = c.CreateCommand())
        {
            stamp.Transaction = tx;
            stamp.CommandText = "INSERT OR REPLACE INTO stamps(folder, path, size, mtime, own) VALUES ($f, $p, $s, $m, $o)";
            SqliteParameter pf = stamp.Parameters.Add("$f", SqliteType.Text), pp = stamp.Parameters.Add("$p", SqliteType.Text), ps = stamp.Parameters.Add("$s", SqliteType.Integer), pm = stamp.Parameters.Add("$m", SqliteType.Integer), po = stamp.Parameters.Add("$o", SqliteType.Integer);
            pf.Value = rel;
            po.Value = own ? 1 : 0;
            foreach (string line in f.Fingerprint.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('|');
                pp.Value = parts[0];
                ps.Value = parts.Length == 3 ? long.Parse(parts[1], CultureInfo.InvariantCulture) : DBNull.Value;
                pm.Value = parts.Length == 3 ? long.Parse(parts[2], CultureInfo.InvariantCulture) : DBNull.Value;
                n += stamp.ExecuteNonQuery();
            }
        }
        n += Run(c, tx, "DELETE FROM items WHERE folder = $p", ("$p", rel));
        n += Run(c, tx, """
            INSERT INTO items(folder, id, title, status, feature, label, priority, created, modified, started, due, archived, hidden, warning, description, desc_stamp, events_stamp, json)
            VALUES ($p, $id, $t, $st, $fe, $l, $pr, $c, $m, $s, $d, $a, $h, $w, $desc, $ds, $es, $j)
            """,
            ("$p", rel), ("$id", id), ("$t", item.Title), ("$st", item.Status), ("$fe", item.Features.FirstOrDefault()?.Path), ("$l", item.Label), ("$pr", item.Priority),
            ("$c", item.Created.ToString("O", CultureInfo.InvariantCulture)), ("$m", item.Modified.ToString("O", CultureInfo.InvariantCulture)),
            ("$s", item.Started?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$d", item.Due?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("$a", f.Archived ? 1 : 0), ("$h", item.Hidden ? 1 : 0), ("$w", item.Warning), ("$desc", body.Description), ("$ds", body.DescStamp), ("$es", body.EventsStamp),
            ("$j", JsonSerializer.Serialize(item with { Path = "" }, ItemJson)));
        n += Run(c, tx, "DELETE FROM events WHERE folder = $p", ("$p", rel));
        using (SqliteCommand ev = c.CreateCommand())
        {
            ev.Transaction = tx;
            ev.CommandText = "INSERT INTO events(folder, n, at, by, kind, text, from_id, via, eid) VALUES ($f, $n, $at, $by, $k, $t, $fr, $v, $e)";
            SqliteParameter[] p = [ev.Parameters.Add("$f", SqliteType.Text), ev.Parameters.Add("$n", SqliteType.Integer), ev.Parameters.Add("$at", SqliteType.Text), ev.Parameters.Add("$by", SqliteType.Text),
                ev.Parameters.Add("$k", SqliteType.Text), ev.Parameters.Add("$t", SqliteType.Text), ev.Parameters.Add("$fr", SqliteType.Integer), ev.Parameters.Add("$v", SqliteType.Text), ev.Parameters.Add("$e", SqliteType.Text)];
            p[0].Value = rel;
            for (int i = 0; i < body.Events.Count; i++)
            {
                WorkItemEvent e = body.Events[i];
                p[1].Value = i;
                p[2].Value = e.At.ToString("O", CultureInfo.InvariantCulture);
                p[3].Value = e.By;
                p[4].Value = e.Kind;
                p[5].Value = e.Text;
                p[6].Value = (object?)e.From ?? DBNull.Value;
                p[7].Value = (object?)e.Via ?? DBNull.Value;
                p[8].Value = (object?)e.Id ?? DBNull.Value;
                n += ev.ExecuteNonQuery();
            }
        }
        return n;
    }

    /// <summary>
    /// The notes rows of one change folder, against what the database holds of them (#wi254 2.16: a note written in a folder of many is one row, not all of them read and written again): a row whose
    /// file went is deleted, a row whose file has another look (<c>size|ticks</c>), and a file with no row, is read and written, one file at a time, each file to its row and let go (#wi254 C8b: no
    /// body is kept); a number that moved moves the rows to it. The look kept is the folder's (its notes lines), or <see cref="Untrusted"/> when a file is too young to trust; none when it has no notes.
    /// Returns the statements' rows, the note rows written or deleted, the files read and the look hash a start may trust (0: none).
    /// </summary>
    private (int Rows, int Notes, int Read, long Trusted) WriteNotes(SqliteConnection c, SqliteTransaction tx, string rel, ItemsCache.Folder folder, int itemId, DateTime now)
    {
        string look = folder.NotesLook;
        Dictionary<string, (string? Stamp, long ItemId, long? Hash)> held = new(StringComparer.OrdinalIgnoreCase);   // by file name
        using (SqliteCommand rowsOf = c.CreateCommand())
        {
            rowsOf.Transaction = tx;
            rowsOf.CommandText = "SELECT path, stamp, item_id, hash FROM notes WHERE folder = $p";
            rowsOf.Parameters.AddWithValue("$p", rel);
            using SqliteDataReader r = rowsOf.ExecuteReader();
            while (r.Read()) held[r.GetString(0)[(r.GetString(0).LastIndexOf('/') + 1)..]] = (r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3));
        }
        if (look.Length == 0)
        {
            int gone = Run(c, tx, "DELETE FROM notes WHERE folder = $p", ("$p", rel));
            return (gone + Run(c, tx, "UPDATE folders SET notes_fp = NULL WHERE path = $p", ("$p", rel)), gone, 0, 0);
        }
        Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);   // file name to size|ticks, from the folder's look
        foreach (string line in look.Split('\n', StringSplitOptions.RemoveEmptyEntries)) { int bar = line.IndexOf('|'); files[line[..bar]] = line[(bar + 1)..]; }
        int n = 0, count = 0, read = 0;
        string notesRel = rel + "/notes/";
        foreach (string name in held.Keys.Where(k => !files.ContainsKey(k)).ToList())
        {
            int d = Run(c, tx, "DELETE FROM notes WHERE path = $p", ("$p", notesRel + name));
            n += d;
            count += d;
        }
        if (held.Values.Any(h => h.ItemId != itemId)) n += Run(c, tx, "UPDATE notes SET item_id = $i WHERE folder = $p", ("$p", rel), ("$i", itemId));   // a provisional number that moved: no file read
        using (SqliteCommand ins = c.CreateCommand(), del = c.CreateCommand(), restamp = c.CreateCommand())
        {
            restamp.Transaction = tx;
            restamp.CommandText = "UPDATE notes SET stamp = $s, modified = $m WHERE path = $p";   // no title or body changed: the FTS triggers do not run
            SqliteParameter rs = restamp.Parameters.Add("$s", SqliteType.Text), rm = restamp.Parameters.Add("$m", SqliteType.Text), rp = restamp.Parameters.Add("$p", SqliteType.Text);
            // #wi254 2.19: a note whose look moved (a checkout) and whose text hashes as the row's is the same note: its row takes the new look, nothing is parsed or written again
            bool Differs(string name)
            {
                if (!held.TryGetValue(name, out var row)) return true;
                if (row.Stamp == files[name]) return false;   // a row with the file's look stays as it is
                if (row.Hash is not long hash) return true;
                string file = Path.Combine(folder.Dir, "notes", name);
                if (Notes.NotesApi.HashOf(file) != hash) return true;
                (rs.Value, rm.Value, rp.Value) = (files[name], System.IO.File.GetLastWriteTime(file).ToString("O", CultureInfo.InvariantCulture), notesRel + name);
                n += restamp.ExecuteNonQuery();
                return false;
            }
            del.Transaction = tx;
            del.CommandText = "DELETE FROM notes WHERE path = $p";   // the old row first, so the FTS delete trigger runs (a REPLACE would not fire it)
            SqliteParameter dp = del.Parameters.Add("$p", SqliteType.Text);
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO notes(id, item_id, folder, path, kind, title, by, created, modified, stamp, file_number, meta, body, hash)
                VALUES ($id, $item, $f, $p, $k, $t, $by, $c, $m, $s, $fn, $meta, $body, $h)
                """;
            SqliteParameter[] p = [ins.Parameters.Add("$id", SqliteType.Integer), ins.Parameters.Add("$item", SqliteType.Integer), ins.Parameters.Add("$f", SqliteType.Text), ins.Parameters.Add("$p", SqliteType.Text),
                ins.Parameters.Add("$k", SqliteType.Text), ins.Parameters.Add("$t", SqliteType.Text), ins.Parameters.Add("$by", SqliteType.Text), ins.Parameters.Add("$c", SqliteType.Text), ins.Parameters.Add("$m", SqliteType.Text),
                ins.Parameters.Add("$s", SqliteType.Text), ins.Parameters.Add("$fn", SqliteType.Integer), ins.Parameters.Add("$meta", SqliteType.Text), ins.Parameters.Add("$body", SqliteType.Text), ins.Parameters.Add("$h", SqliteType.Integer)];
            try
            {
                Notes.NotesApi.Stream(Path.Combine(folder.Dir, "notes"), itemId, (saved, note, body, hash) =>
                {
                    read++;
                    dp.Value = Rel(saved.File);
                    n += del.ExecuteNonQuery();
                    p[0].Value = note.Id;
                    p[1].Value = note.WorkItemId;
                    p[2].Value = rel;
                    p[3].Value = Rel(saved.File);
                    p[4].Value = (object?)note.Kind ?? DBNull.Value;
                    p[5].Value = saved.Title;
                    p[6].Value = note.By;
                    p[7].Value = saved.Created.ToString("O", CultureInfo.InvariantCulture);
                    p[8].Value = saved.Modified.ToString("O", CultureInfo.InvariantCulture);
                    p[9].Value = saved.Stamp;
                    p[10].Value = saved.FileNumber;
                    p[11].Value = saved.Meta;
                    p[12].Value = body;
                    p[13].Value = hash;
                    n += ins.ExecuteNonQuery();
                    count++;
                }, Differs);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { look = Untrusted; }   // a file held or gone meanwhile: what was written stands, the next start reads the folder
        }
        bool trusted = look != Untrusted && NotesTrusted(look, now);
        n += Run(c, tx, "UPDATE folders SET notes_fp = $fp WHERE path = $p", ("$p", rel), ("$fp", trusted ? look : Untrusted));
        return (n, count, read, trusted ? Hash(look) : 0);
    }

    /// <summary>
    /// The body of the note file <paramref name="file"/> as the database holds it, when it was read with the look <paramref name="stamp"/> (<c>size|UTC ticks</c>); null otherwise (not written yet, another
    /// look). On a read-only connection of the pool: never the writer's (#wi254 C8b: <see cref="NotesCache.Body"/>).
    /// </summary>
    internal string? NoteBody(string file, string stamp)
    {
        try
        {
            return Read(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT body FROM notes WHERE path = $p AND stamp = $s";
                cmd.Parameters.AddWithValue("$p", Rel(file));
                cmd.Parameters.AddWithValue("$s", stamp);
                return cmd.ExecuteScalar() as string;
            });
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// The created time of each note of the change folder <paramref name="dir"/> as the database holds it (by file name, the frontmatter's text; null when it has none), whatever the files' looks now
    /// (#wi254 2.18: a checkout gives every file a new time, not a new created line). Null when it cannot be read. On a read-only connection of the pool.
    /// </summary>
    internal IReadOnlyDictionary<string, string?>? NoteTimes(string dir)
    {
        try
        {
            return Read(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT path, json_extract(meta, '$.Created') FROM notes WHERE folder = $p";
                cmd.Parameters.AddWithValue("$p", Rel(dir));
                using SqliteDataReader r = cmd.ExecuteReader();
                Dictionary<string, string?> times = new(StringComparer.OrdinalIgnoreCase);
                while (r.Read())
                {
                    string path = r.GetString(0);
                    times[path[(path.LastIndexOf('/') + 1)..]] = r.IsDBNull(1) ? null : r.GetString(1);
                }
                return times;
            });
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return null; }
    }

    /// <summary>The open database (in the caches of the code running) whose repository holds <paramref name="file"/>; null when none does (none was opened, no index is kept).</summary>
    internal static IndexDb? Holding(string file)
    {
        foreach (IndexDb db in Caches.S.Indexes.Values)
            if (!db.disabled && file.Length > db.Root.Length && file.StartsWith(db.Root, StringComparison.OrdinalIgnoreCase) && file[db.Root.Length] is '\\' or '/') return db;
        return null;
    }

    /// <summary>The look kept of a notes folder too young to be trusted at the next start: it matches no listing, so the folder is read again (NULL means the item has no notes folder).</summary>
    private const string Untrusted = "?";

    private static DateTime Time(string text) => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>The old JSON index of this repository (format 1) and the temporary files a crash left beside it go, once the database was built.</summary>
    private void DropOldJson()
    {
        string json = OldJsonFor(folder, Root);
        try
        {
            if (System.IO.File.Exists(json)) System.IO.File.Delete(json);
            foreach (string tmp in Directory.EnumerateFiles(folder, Path.GetFileName(json) + ".*.tmp")) System.IO.File.Delete(tmp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The commit HEAD points at, read from the files of git (no git process): <c>ref: …</c> resolved through the loose ref or packed-refs; "" outside git.</summary>
    internal static string GitHead(string root)
    {
        try
        {
            string git = Path.Combine(root, ".git");
            if (System.IO.File.Exists(git) && System.IO.File.ReadAllText(git).Trim() is string link && link.StartsWith("gitdir:", StringComparison.Ordinal))
                git = Path.GetFullPath(Path.Combine(root, link[7..].Trim()));
            string headFile = Path.Combine(git, "HEAD");
            if (!System.IO.File.Exists(headFile)) return "";
            string head = System.IO.File.ReadAllText(headFile).Trim();
            if (!head.StartsWith("ref:", StringComparison.Ordinal)) return head;
            string name = head[4..].Trim();
            string common = System.IO.File.Exists(Path.Combine(git, "commondir")) ? Path.GetFullPath(Path.Combine(git, System.IO.File.ReadAllText(Path.Combine(git, "commondir")).Trim())) : git;
            foreach (string dir in new[] { git, common })
                if (System.IO.File.Exists(Path.Combine(dir, name))) return name + " " + System.IO.File.ReadAllText(Path.Combine(dir, name)).Trim();
            string packed = Path.Combine(common, "packed-refs");
            if (System.IO.File.Exists(packed))
                foreach (string line in System.IO.File.ReadLines(packed))
                    if (line.EndsWith(" " + name, StringComparison.Ordinal)) return name + " " + line[..line.IndexOf(' ')];
            return name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    // ── Readers: bodies and search through the read-only connections ──

    /// <summary>The description the database holds of the change folder <paramref name="dir"/> when proposal.md still has the look it was read with (<paramref name="stamp"/>); null otherwise.</summary>
    internal string? Description(string dir, string stamp)
    {
        try
        {
            return Read(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT description FROM items WHERE folder = $p AND desc_stamp = $s";
                cmd.Parameters.AddWithValue("$p", Rel(dir));
                cmd.Parameters.AddWithValue("$s", stamp);
                return cmd.ExecuteScalar() as string;
            });
        }
        catch (SqliteException) { return null; }
    }

    /// <summary>
    /// The whole item the database holds of the change folder <paramref name="dir"/> when the folder still has the look it was saved with (#wi254 2.16: an archived item shown or asked by number);
    /// null otherwise. On a read-only connection of the pool: no board file is opened.
    /// </summary>
    internal WorkItem? Whole(string dir, string fingerprint)
    {
        try
        {
            return Read(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT i.json FROM folders f JOIN items i ON i.folder = f.path WHERE f.path = $p AND f.fingerprint = $f";
                cmd.Parameters.AddWithValue("$p", Rel(dir));
                cmd.Parameters.AddWithValue("$f", fingerprint);
                return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<WorkItem>(json, ItemJson) : null;
            });
        }
        catch (Exception e) when (e is SqliteException or JsonException or NotSupportedException or InvalidOperationException) { return null; }
    }

    /// <summary>The whole items the database holds of these change folders with these looks (an archived page of many: one query), by folder; a folder with another look is left out.</summary>
    internal IReadOnlyList<(string Dir, WorkItem Item)> Wholes(IEnumerable<(string Dir, string Fingerprint)> folders)
    {
        Dictionary<string, (string Dir, string Fingerprint)> wanted = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string dir, string fingerprint) in folders) wanted[Rel(dir)] = (dir, fingerprint);
        try
        {
            return Read<IReadOnlyList<(string, WorkItem)>>(c =>
            {
                List<(string, WorkItem)> found = [];
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT f.path, f.fingerprint, i.json FROM folders f JOIN items i ON i.folder = f.path WHERE f.archived = 1";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                    if (wanted.TryGetValue(r.GetString(0), out var w) && !r.IsDBNull(1) && r.GetString(1) == w.Fingerprint && JsonSerializer.Deserialize<WorkItem>(r.GetString(2), ItemJson) is WorkItem item)
                        found.Add((w.Dir, item));
                return found;
            });
        }
        catch (Exception e) when (e is SqliteException or JsonException or NotSupportedException or InvalidOperationException) { return []; }
    }

    /// <summary>The events the database holds of the change folder <paramref name="dir"/> when events.log still has the look it was read with; null otherwise.</summary>
    internal IReadOnlyList<WorkItemEvent>? Events(string dir, string stamp)
    {
        try
        {
            return Read<IReadOnlyList<WorkItemEvent>?>(c =>
            {
                string rel = Rel(dir);
                using (SqliteCommand has = c.CreateCommand())
                {
                    has.CommandText = "SELECT 1 FROM items WHERE folder = $p AND events_stamp = $s";
                    has.Parameters.AddWithValue("$p", rel);
                    has.Parameters.AddWithValue("$s", stamp);
                    if (has.ExecuteScalar() is null) return null;
                }
                List<WorkItemEvent> events = [];
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT at, by, kind, text, from_id, via, eid FROM events WHERE folder = $p ORDER BY n";
                cmd.Parameters.AddWithValue("$p", rel);
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                    events.Add(new WorkItemEvent(Time(r.GetString(0)), r.IsDBNull(1) ? "" : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? "" : r.GetString(3),
                        r.IsDBNull(4) ? null : (int)r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)));
                return events;
            });
        }
        catch (SqliteException) { return null; }
    }

    /// <summary>
    /// Items and notes that hold every word of <paramref name="query"/> (the last as a prefix), best first by bm25 (a word in the title weighs 10 times one in the text), with a snippet that brackets
    /// the words found. On a read-only connection: never on the window's thread (see <see cref="ItemsCache.Search"/>, which debounces).
    /// </summary>
    internal IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        string match = MatchOf(query);
        if (match.Length == 0) return [];
        Interlocked.Increment(ref searches);
        try
        {
            return Read<IReadOnlyList<SearchHit>>(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = """
                    SELECT 'item', i.id, i.id, i.title, snippet(items_fts, -1, '[', ']', '…', 12), bm25(items_fts, 10.0, 1.0) AS r FROM items_fts JOIN items i ON i.n = items_fts.rowid WHERE items_fts MATCH $q
                    UNION ALL
                    SELECT 'note', o.id, o.item_id, o.title, snippet(notes_fts, -1, '[', ']', '…', 12), bm25(notes_fts, 10.0, 1.0) AS r FROM notes_fts JOIN notes o ON o.n = notes_fts.rowid WHERE notes_fts MATCH $q
                    ORDER BY r LIMIT $n
                    """;
                cmd.Parameters.AddWithValue("$q", match);
                cmd.Parameters.AddWithValue("$n", limit);
                List<SearchHit> hits = [];
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read()) hits.Add(new SearchHit(r.GetString(0), (int)r.GetInt64(1), (int)r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetDouble(5)));
                return hits;
            });
        }
        catch (SqliteException e)
        {
            Log().LogWarning(e, "Searching the index of {Root} for {Query} failed", Name, query);
            return [];
        }
    }

    /// <summary>The FTS5 query of what was typed: each word quoted (no operator gets through), all of them required, the last one a prefix.</summary>
    internal static string MatchOf(string query)
    {
        List<string> words = [.. Regex.Matches(query, @"[\p{L}\p{N}_]+").Select(m => m.Value).Take(16)];
        return words.Count == 0 ? "" : string.Join(' ', words.Select((w, i) => "\"" + w + "\"" + (i == words.Count - 1 ? "*" : "")));
    }

    /// <summary>A hidden check of the real app (#wi254 C8): with RTM_SEARCH_SMOKE set, each idle maintenance searches for it on the pool and logs what it found (no UI and no tool search yet).</summary>
    private void Smoke()
    {
        if (Environment.GetEnvironmentVariable("RTM_SEARCH_SMOKE") is not { Length: > 0 } query) return;
        _ = Task.Run(() =>
        {
            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            IReadOnlyList<SearchHit> hits = Search(query, 5);
            Log().LogInformation("search-smoke {Query}: {Count} hits in {Ms:F1} ms: {Hits}", query, hits.Count, System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds,
                string.Join(" | ", hits.Select(h => $"{h.Kind} {h.Id} ({h.ItemId}) {h.Title}: {h.Snippet}")));
        });
    }

    // ── Maintenance ──

    /// <summary>
    /// The writer's idle work: <c>wal_checkpoint(TRUNCATE)</c> (readers that never stop would otherwise keep the WAL growing), FTS <c>optimize</c> after many searches or index changes (or when
    /// <paramref name="optimizeFts"/>), and <c>PRAGMA optimize</c>. Returns the WAL's size after it (a test reads it).
    /// </summary>
    internal long Maintain(bool optimizeFts, int timeout = 5000)
    {
        lock (gate)
        {
            if (rw is null) return WalSize();
            try
            {
                Exec(rw, $"PRAGMA busy_timeout={timeout};");
                if (optimizeFts || searches >= 20 || ftsChanges >= 500)
                {
                    Exec(rw, "INSERT INTO items_fts(items_fts) VALUES('optimize'); INSERT INTO notes_fts(notes_fts) VALUES('optimize'); INSERT INTO chat_fts(chat_fts) VALUES('optimize');");
                    searches = ftsChanges = 0;
                }
                Exec(rw, "PRAGMA optimize;");   // may write statistics: before the checkpoint, so the WAL ends empty
                Exec(rw, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA busy_timeout=5000;");
                Dirty = false;
                Smoke();
            }
            catch (SqliteException e) { Log().LogWarning(e, "The index maintenance of {Root} failed; the next idle time tries again", Name); }
            return WalSize();
        }
    }

    internal long WalSize()
    {
        FileInfo wal = new(File + "-wal");
        return wal.Exists ? wal.Length : 0;
    }

    public void Dispose()
    {
        lock (gate)
        {
            rw?.Dispose();
            rw = null;
            ClosePool();
            savedItems.Clear();
            noteLooks.Clear();
            rows.Clear();
        }
        All.TryRemove(this, out _);
    }

    /// <summary>A time of this computer's zone is saved in UTC and comes back in the zone the app runs in then; a time with no zone (read from a file's text) is left as it is.</summary>
    private sealed class LocalTimeAsUtc : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            DateTime at = reader.GetDateTime();
            return at.Kind == DateTimeKind.Utc ? at.ToLocalTime() : at;
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value);
    }
}
