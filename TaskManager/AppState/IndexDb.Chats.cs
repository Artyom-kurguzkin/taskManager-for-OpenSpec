using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace TaskManager.AppState;

/// <summary>
/// #wi263: the chat index, in the same database as the board (schema v5). One table of chat turns (<c>chat_turns</c>: prompt, reply, event and tool lines of the chat files, a tool's output cut to
/// <see cref="ToolTextLimit"/> characters with a hash of the whole) with an FTS5 index on its text, and <c>chats</c>, its stamp: how far each file was read (size, mtime, offset) plus the list's summary, so the
/// chats list opens no file. Filled by the board writer's IndexChats (<see cref="IndexChats"/>, under the writer's connection) when a turn ends here, the prune moves a file, or a reconcile
/// lists the folder. Read on the pool's read-only connections (<see cref="Chats"/>, <see cref="SearchChats"/>, <see cref="ChatTurns"/>). The files stay the truth.
/// </summary>
internal sealed partial class IndexDb
{
    /// <summary>How much of a tool's output a row keeps (the whole is hashed, so a reader can tell the snippet is partial and find the full line again).</summary>
    internal const int ToolTextLimit = 512;

    private const string ChatSchema = """
        CREATE TABLE chats(id TEXT PRIMARY KEY, computer TEXT NOT NULL, agent TEXT, session_id TEXT, created TEXT NOT NULL, first_prompt TEXT, prompts INT NOT NULL, items TEXT NOT NULL DEFAULT '',
                           size INT NOT NULL, mtime INT NOT NULL, offset INT NOT NULL, num INT, name TEXT, work_item INT, thread TEXT, anchor TEXT, last_at TEXT) WITHOUT ROWID;
        CREATE TABLE chat_turns(n INTEGER PRIMARY KEY, chat TEXT NOT NULL, turn INT NOT NULL, seq INT NOT NULL, kind TEXT NOT NULL, at TEXT, session_id TEXT, item INT, text TEXT NOT NULL, out_hash INT, data TEXT, UNIQUE(chat, seq));
        CREATE INDEX chat_turns_chat ON chat_turns(chat, turn);
        CREATE VIRTUAL TABLE chat_fts USING fts5(text, content='chat_turns', content_rowid='n', tokenize='porter unicode61 remove_diacritics 2');
        CREATE TRIGGER chat_turns_ai AFTER INSERT ON chat_turns BEGIN INSERT INTO chat_fts(rowid, text) VALUES (new.n, new.text); END;
        CREATE TRIGGER chat_turns_ad AFTER DELETE ON chat_turns BEGIN INSERT INTO chat_fts(chat_fts, rowid, text) VALUES ('delete', old.n, old.text); END;
        """;

    /// <summary>#wi280 B (schema v6): the chat's identity (number, name, work item, thread, feed anchor) and its last activity, added to a v5 in place. The stamps are dropped, so the next IndexChats reads every chat file again and fills them.</summary>
    private const string ChatIdentityColumns = "ALTER TABLE chats ADD COLUMN num INT; ALTER TABLE chats ADD COLUMN name TEXT; ALTER TABLE chats ADD COLUMN work_item INT; ALTER TABLE chats ADD COLUMN thread TEXT; ALTER TABLE chats ADD COLUMN anchor TEXT; ALTER TABLE chats ADD COLUMN last_at TEXT; DELETE FROM chat_turns; DELETE FROM chats;";

    /// <summary>#wi280 D (schema v7): the column of a line's extras, added to a v6 in place.</summary>
    private const string ChatTurnData = "ALTER TABLE chat_turns ADD COLUMN data TEXT;";

    // ── writing (the board writer's IndexChats) ──

    /// <summary>
    /// Brings the chat rows up to date with the files in <paramref name="folder"/>: <paramref name="changed"/> ids are read from where the last read stopped (whole when the file shrank; null: the folder is
    /// listed and every file whose size or mtime moved is read, the rows of files gone dropped), <paramref name="replaced"/> ids are read again whole, <paramref name="removed"/> ids lose their rows. One
    /// transaction per chat; a half-written last line (no newline yet) waits for the next read. True when any row changed. Under <see cref="gate"/>, on the writer's connection.
    /// </summary>
    internal bool IndexChats(string folder, IReadOnlyCollection<string>? changed, IReadOnlyCollection<string>? removed, IReadOnlyCollection<string>? replaced)
    {
        if (disabled) return false;
        lock (gate)
        {
            SqliteConnection c;
            try { c = Rw(); }
            catch (SqliteException) { return false; }
            bool any = false;
            try
            {
                Dictionary<string, (long Size, long Mtime, long Offset)> held = [];
                using (SqliteCommand cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT id, size, mtime, offset FROM chats";
                    using SqliteDataReader r = cmd.ExecuteReader();
                    while (r.Read()) held[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));
                }
                HashSet<string> drop = new(removed ?? [], StringComparer.Ordinal), whole = new(replaced ?? [], StringComparer.Ordinal);
                IEnumerable<string> ids;
                if (changed is null)
                {
                    string[] files = Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, "*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>()] : [];
                    drop.UnionWith(held.Keys.Except(files, StringComparer.Ordinal));
                    ids = files;
                }
                else ids = changed.Concat(whole);
                foreach (string id in drop) any |= DeleteChat(c, id);
                foreach (string id in ids.Distinct(StringComparer.Ordinal).Except(drop))
                {
                    FileInfo file = new(Path.Combine(folder, Path.GetFileName(id) + ".jsonl"));   // a name only: an id never walks out of the folder
                    if (!file.Exists) { any |= DeleteChat(c, id); continue; }
                    long size = file.Length, mtime = file.LastWriteTimeUtc.Ticks;
                    bool known = held.TryGetValue(id, out var stamp) && !whole.Contains(id);
                    if (known && stamp.Size == size && stamp.Mtime == mtime) continue;
                    long from = known && size >= stamp.Offset ? stamp.Offset : 0;
                    try { any |= ReadChat(c, id, file.FullName, from, size, mtime); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { Log().LogWarning(e, "Chat {Chat} of {Root} could not be indexed; the next look tries again", id, Name); }
                }
                if (any) { ftsChanges++; Dirty = true; }
            }
            catch (SqliteException e) { Log().LogWarning(e, "Indexing the chats of {Root} failed; the next look tries again", Name); }
            return any;
        }
    }

    private static bool DeleteChat(SqliteConnection c, string id)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM chat_turns WHERE chat = $c; DELETE FROM chats WHERE id = $c";
        cmd.Parameters.AddWithValue("$c", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>Reads the file from <paramref name="from"/> up to its last newline and writes the rows of the lines read, in one transaction with the chat's stamp. True when a row was written.</summary>
    private bool ReadChat(SqliteConnection c, string id, string path, long from, long size, long mtime)
    {
        byte[] bytes;
        using (FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.Seek(from, SeekOrigin.Begin);
            using MemoryStream rest = new();
            stream.CopyTo(rest);
            bytes = rest.ToArray();
        }
        int end = Array.LastIndexOf(bytes, (byte)'\n');
        if (end < 0 && from > 0) return false;   // nothing whole yet: the stamp stays, the next look reads again
        string text = end < 0 ? "" : Encoding.UTF8.GetString(bytes, 0, end + 1);
        long offset = from + (end < 0 ? 0 : end + 1);

        using SqliteTransaction tx = c.BeginTransaction();
        string computer = "", agent = "", sessionId = "", created = "", firstPrompt = "";
        bool hasAgent = false, hasSession = false, hasFirst = false;
        int chatNo = 0;
        string? name = null, thread = null, anchor = null;
        int? workItem = null;
        long prompts = 0;
        SortedSet<int> items = [];
        Dictionary<int, string?> turnAt = [];
        if (from == 0) Exec(c, $"DELETE FROM chat_turns WHERE chat = '{id.Replace("'", "''")}'; DELETE FROM chats WHERE id = '{id.Replace("'", "''")}'", tx);
        else
        {
            using SqliteCommand cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT computer, agent, session_id, created, first_prompt, prompts, items, num, name, work_item, thread, anchor FROM chats WHERE id = $c";
            cmd.Parameters.AddWithValue("$c", id);
            using SqliteDataReader r = cmd.ExecuteReader();
            if (r.Read())
            {
                computer = r.GetString(0);
                if (!r.IsDBNull(1)) { agent = r.GetString(1); hasAgent = true; }
                if (!r.IsDBNull(2)) { sessionId = r.GetString(2); hasSession = true; }
                created = r.GetString(3);
                if (!r.IsDBNull(4)) { firstPrompt = r.GetString(4); hasFirst = true; }
                prompts = r.GetInt64(5);
                foreach (string part in r.GetString(6).Split(',', StringSplitOptions.RemoveEmptyEntries)) if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) items.Add(i);
                chatNo = r.IsDBNull(7) ? 0 : (int)r.GetInt64(7);
                name = r.IsDBNull(8) ? null : r.GetString(8);
                workItem = r.IsDBNull(9) ? null : (int)r.GetInt64(9);
                thread = r.IsDBNull(10) ? null : r.GetString(10);
                anchor = r.IsDBNull(11) ? null : r.GetString(11);
            }
        }
        using SqliteCommand insert = c.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT OR REPLACE INTO chat_turns(chat, turn, seq, kind, at, session_id, item, text, out_hash, data) VALUES ($c, $t, $s, $k, $a, $sid, $i, $x, $h, $d)";
        SqliteParameter pTurn = insert.Parameters.Add("$t", SqliteType.Integer), pSeq = insert.Parameters.Add("$s", SqliteType.Integer), pKind = insert.Parameters.Add("$k", SqliteType.Text),
            pAt = insert.Parameters.Add("$a", SqliteType.Text), pSid = insert.Parameters.Add("$sid", SqliteType.Text), pItem = insert.Parameters.Add("$i", SqliteType.Integer),
            pText = insert.Parameters.Add("$x", SqliteType.Text), pHash = insert.Parameters.Add("$h", SqliteType.Integer), pData = insert.Parameters.Add("$d", SqliteType.Text);
        insert.Parameters.AddWithValue("$c", id);
        string? AtOf(int turn)
        {
            if (turnAt.TryGetValue(turn, out string? at)) return at;
            using SqliteCommand cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT at FROM chat_turns WHERE chat = $c AND turn = $t AND kind = 'prompt' ORDER BY seq DESC LIMIT 1";   // the owner's prompt follows its injected line
            cmd.Parameters.AddWithValue("$c", id);
            cmd.Parameters.AddWithValue("$t", turn);
            return turnAt[turn] = cmd.ExecuteScalar() as string;
        }
        bool wrote = false;
        long seq = from;
        foreach (string line in text.Split('\n'))
        {
            long at = seq;
            seq += Encoding.UTF8.GetByteCount(line) + 1;
            if (line.Length == 0) continue;
            JsonObject o;
            try { if (JsonNode.Parse(line) is not JsonObject parsed) continue; o = parsed; }
            catch (JsonException) { continue; }   // a line that does not read is skipped, as the store skips it
            string kind = (string?)o["k"] ?? "";
            int n = o["n"] is JsonValue nv && nv.TryGetValue(out int number) ? number : 0;
            int? item = o["item"] is JsonValue iv && iv.TryGetValue(out int it) ? it : null;
            string? rowText = null, extras = null, own = null;
            long? hash = null;
            switch (kind)
            {
                case "chat":   // the stamp's summary: the last chat line wins (a chat begun before its session was known says it again)
                    computer = (string?)o["computer"] ?? computer;
                    if ((string?)o["agent"] is { } a) { agent = a; hasAgent = true; }
                    if ((string?)o["sessionId"] is { } s) { sessionId = s; hasSession = true; } else if (o.ContainsKey("sessionId")) hasSession = false;
                    if ((string?)o["created"] is { Length: > 0 } made) created = made;
                    if (o["no"] is JsonValue nov && nov.TryGetValue(out int no) && no > 0) chatNo = no;   // #wi280 B: the chat line again says it all, as the store reads it
                    if ((string?)o["name"] is { Length: > 0 } called) name = called;
                    workItem = o["item"] is JsonValue wiv && wiv.TryGetValue(out int wi) ? wi : null;
                    thread = (string?)o["thread"];
                    anchor = (string?)o["anchor"];
                    continue;
                case "name":   // a rename: the latest name wins
                    if ((string?)o["name"] is { Length: > 0 } renamed) name = renamed;
                    continue;
                case "prompt":
                    rowText = (string?)o["text"] ?? "";
                    if (TaskManager.Agents.ChatStore.Injected(o)) { own = (string?)o["at"]; extras = new JsonObject { ["inj"] = true }.ToJsonString(); break; }   // #wi280 C: the feed hint is a row with its own time, no prompt of the chat's count, never its first prompt
                    prompts++;
                    turnAt[n] = (string?)o["at"];
                    if (!hasFirst) { firstPrompt = rowText; hasFirst = true; }
                    if (o["injected"] is JsonValue inj && inj.TryGetValue(out bool injected) && injected) extras = new JsonObject { ["inj"] = true }.ToJsonString();   // #wi280 D: the app's own line (the feed hint)
                    break;
                case "reply":
                    rowText = (string?)o["text"] ?? "";
                    break;
                case "tool":
                    string head = string.Join(" · ", new[] { (string?)o["title"], (string?)o["kind"], string.Join(", ", (o["paths"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>()) }.Where(p => !string.IsNullOrEmpty(p)));
                    if ((string?)o["out"] is { } output) { rowText = head + "\n" + (output.Length > ToolTextLimit ? output[..ToolTextLimit] : output); hash = Hash(output); }
                    else rowText = head;
                    extras = new JsonObject   // #wi280 D: what the feed draws a command from (the text above is for the search: head, a line break, the output's start)
                    {
                        ["id"] = (string?)o["id"], ["title"] = (string?)o["title"], ["kind"] = (string?)o["kind"], ["status"] = (string?)o["status"], ["hl"] = head.Length,
                        ["paths"] = new JsonArray([.. (o["paths"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>().Select(p => (JsonNode)p)]),
                    }.ToJsonString();
                    break;
                case "run":   // #wi280 I: a command the owner ran from the feed: its text for the search is the command and its whole (capped) output
                    string runOut = (string?)o["out"] ?? "";
                    rowText = runOut.Length > 0 ? (string?)o["cmd"] + "\n" + runOut : (string?)o["cmd"] ?? "";
                    if (runOut.Length > 0) hash = Hash(runOut);
                    extras = new JsonObject { ["id"] = (string?)o["id"], ["title"] = (string?)o["cmd"], ["kind"] = "run", ["hl"] = ((string?)o["cmd"] ?? "").Length, ["where"] = (string?)o["where"], ["exit"] = o["exit"]?.DeepClone() }.ToJsonString();
                    break;
                case "perm":   // #wi280 D: a permission with no answer (written pending) is a row of the feed; an answered one is already told by the command after it
                    if ((string?)o["answer"] is { Length: > 0 }) continue;
                    rowText = (string?)o["title"] ?? "";
                    extras = new JsonObject { ["options"] = new JsonArray([.. (o["options"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>().Select(p => (JsonNode)p)]) }.ToJsonString();
                    break;
                case "event":
                    if (item is int ev) items.Add(ev);
                    rowText = $"#wi{item} {(string?)o["kind"]}: {(string?)o["say"]}";
                    break;
                case "note":
                    if (item is int noted) items.Add(noted);
                    continue;
                default:
                    continue;   // end: not indexed
            }
            pTurn.Value = n;
            pSeq.Value = at;
            pKind.Value = kind;
            pAt.Value = (object?)own ?? (object?)(o["at"] is JsonValue lineAt && lineAt.TryGetValue(out string? lat) && lat.Length > 0 ? lat : AtOf(n)) ?? DBNull.Value;   // #wi280 D: a line's own time, else its prompt's (lines of before)
            pData.Value = (object?)extras ?? DBNull.Value;
            pSid.Value = hasSession ? sessionId : DBNull.Value;
            pItem.Value = (object?)item ?? DBNull.Value;
            pText.Value = rowText;
            pHash.Value = (object?)hash ?? DBNull.Value;
            insert.ExecuteNonQuery();
            wrote = true;
        }
        if (created.Length == 0) created = id.Length >= 15 && DateTime.TryParseExact(id[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t) ? t.ToString("o", CultureInfo.InvariantCulture) : "";
        if (chatNo == 0) chatNo = TaskManager.Agents.ChatNumbers.Of(Path.GetDirectoryName(path)!, id);   // a chat of before numbers: the number the first listing gave it
        using (SqliteCommand stamp = c.CreateCommand())
        {
            stamp.Transaction = tx;
            stamp.CommandText = "INSERT OR REPLACE INTO chats(id, computer, agent, session_id, created, first_prompt, prompts, items, size, mtime, offset, num, name, work_item, thread, anchor, last_at) VALUES ($id, $co, $ag, $sid, $cr, $fp, $pr, $it, $sz, $mt, $of, $no, $nm, $wi, $th, $an, $la)";
            stamp.Parameters.AddWithValue("$no", chatNo > 0 ? chatNo : DBNull.Value);
            stamp.Parameters.AddWithValue("$nm", (object?)name ?? TaskManager.Agents.ChatStore.FallbackName(chatNo));
            stamp.Parameters.AddWithValue("$wi", (object?)workItem ?? DBNull.Value);
            stamp.Parameters.AddWithValue("$th", (object?)thread ?? DBNull.Value);
            stamp.Parameters.AddWithValue("$an", (object?)anchor ?? DBNull.Value);
            stamp.Parameters.AddWithValue("$la", new DateTime(mtime, DateTimeKind.Utc).ToLocalTime().ToString("o", CultureInfo.InvariantCulture));
            stamp.Parameters.AddWithValue("$id", id);
            stamp.Parameters.AddWithValue("$co", computer);
            stamp.Parameters.AddWithValue("$ag", hasAgent ? agent : DBNull.Value);
            stamp.Parameters.AddWithValue("$sid", hasSession ? sessionId : DBNull.Value);
            stamp.Parameters.AddWithValue("$cr", created);
            stamp.Parameters.AddWithValue("$fp", hasFirst ? firstPrompt : DBNull.Value);
            stamp.Parameters.AddWithValue("$pr", prompts);
            stamp.Parameters.AddWithValue("$it", items.Count == 0 ? "" : "," + string.Join(",", items) + ",");
            stamp.Parameters.AddWithValue("$sz", size);
            stamp.Parameters.AddWithValue("$mt", mtime);
            stamp.Parameters.AddWithValue("$of", offset);
            stamp.ExecuteNonQuery();
        }
        tx.Commit();
        return wrote || from == 0;
    }

    // ── reading (the pool's read-only connections) ──

    /// <summary>The chats, newest first (with <paramref name="item"/>: those whose events or notes touch it), up to <paramref name="limit"/>.</summary>
    internal IReadOnlyList<ChatRow> Chats(int? item, int limit)
    {
        try
        {
            return Read<IReadOnlyList<ChatRow>>(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT id, created, computer, agent, session_id, first_prompt, prompts, items, num, name, work_item, thread, anchor, last_at FROM chats" + (item is null ? "" : " WHERE instr(items, $i) > 0 OR work_item = $w") + " ORDER BY created DESC, id DESC LIMIT $n";   // a chat of the item's feed belongs to it, whatever its events touched
                if (item is int i) { cmd.Parameters.AddWithValue("$i", $",{i},"); cmd.Parameters.AddWithValue("$w", i); }
                cmd.Parameters.AddWithValue("$n", limit);
                List<ChatRow> rows = [];
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                    rows.Add(new ChatRow(r.GetString(0), DateTime.TryParse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime made) ? made : DateTime.MinValue, r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), (int)r.GetInt64(6),
                        [.. r.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => int.Parse(p, CultureInfo.InvariantCulture))],
                        r.IsDBNull(8) ? 0 : (int)r.GetInt64(8), r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : (int)r.GetInt64(10), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12),
                        !r.IsDBNull(13) && DateTime.TryParse(r.GetString(13), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime active) ? active : null));
                return rows;
            });
        }
        catch (SqliteException e) { Log().LogWarning(e, "Listing the chats of {Root} from the index failed", Name); return []; }
    }

    /// <summary>The turns (prompt, reply, tool and event rows) that hold every word of <paramref name="query"/> (the last as a prefix, stemmed), best first by bm25, in one chat or in all; snippets bracket the words.</summary>
    internal IReadOnlyList<ChatHit> SearchChats(string query, string? chat, int limit)
    {
        string match = MatchOf(query);
        if (match.Length == 0) return [];
        Interlocked.Increment(ref searches);
        try
        {
            return Read<IReadOnlyList<ChatHit>>(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT t.chat, t.turn, t.kind, t.at, snippet(chat_fts, 0, '[', ']', '…', 12), bm25(chat_fts) AS r FROM chat_fts JOIN chat_turns t ON t.n = chat_fts.rowid WHERE chat_fts MATCH $q"
                    + (chat is null ? "" : " AND t.chat = $c") + " ORDER BY r LIMIT $n";
                cmd.Parameters.AddWithValue("$q", match);
                if (chat is not null) cmd.Parameters.AddWithValue("$c", chat);
                cmd.Parameters.AddWithValue("$n", limit);
                List<ChatHit> hits = [];
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read()) hits.Add(new ChatHit(r.GetString(0), (int)r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : Time(r.GetString(3)), r.GetString(4), r.GetDouble(5)));
                return hits;
            });
        }
        catch (SqliteException e) { Log().LogWarning(e, "Searching the chats of {Root} for {Query} failed", Name, query); return []; }
    }

    /// <summary>One chat's rows, turns <paramref name="fromTurn"/> to <paramref name="toTurn"/>, in the file's order.</summary>
    internal IReadOnlyList<ChatTurnRow> ChatTurns(string chat, int fromTurn, int toTurn)
    {
        try
        {
            return Read<IReadOnlyList<ChatTurnRow>>(c =>
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "SELECT turn, seq, kind, at, session_id, item, text, out_hash, data FROM chat_turns WHERE chat = $c AND turn >= $f AND turn <= $t ORDER BY seq";
                cmd.Parameters.AddWithValue("$c", chat);
                cmd.Parameters.AddWithValue("$f", fromTurn);
                cmd.Parameters.AddWithValue("$t", toTurn);
                List<ChatTurnRow> rows = [];
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                    rows.Add(new ChatTurnRow(chat, (int)r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : Time(r.GetString(3)), r.IsDBNull(4) ? null : r.GetString(4),
                        r.IsDBNull(5) ? null : (int)r.GetInt64(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8)));
                return rows;
            });
        }
        catch (SqliteException e) { Log().LogWarning(e, "Reading chat {Chat} of {Root} from the index failed", chat, Name); return []; }
    }
}
