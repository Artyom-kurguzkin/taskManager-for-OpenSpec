# Embedded store for the index: is SQLite the best choice? (assessment, 3 Dec 2026)

**Status:** research and measurements only, no app code changed. Follows `persisted-index-assessment-2026-12-03.md`, which compared JSON, binary and SQLite for format 2. #wi254. The benchmark code is in the scratchpad `index-bench/StoreBench`, not in the repository.

**The new requirements change that assessment's answer.** The owner now wants three things in future:

- **(a)** full-text search over item titles, descriptions and note bodies;
- **(b)** concurrent edits by many agents, all through the app's MCP server today and possibly from several processes later;
- **(c)** no whole-file load at start: the app paints from partial reads, and memory stays bounded as boards grow.

Requirements (a) and (c) are the two triggers that the first assessment named for moving to SQLite. JSON format 2 fails (c) by construction.

## Candidates and verdicts

Notes on the table:

- **Measured** means measured on this machine. Everything else is cited under Sources.
- **50×** means 83,000 files and 48,750 notes.
- **Native size** is win-x64.
- **Publish** means `dist.pubxml`: self-contained, single file, ReadyToRun, `IncludeNativeLibrariesForSelfExtract=false`.

| Criterion | **SQLite** (Microsoft.Data.Sqlite 11.0.0, SQLite 3.53.4) | LiteDB 5.0.21 | DuckDB 1.5.6 (DuckDB.NET) | LMDB 1.0 (LightningDB 0.24.0) | RocksDB (RocksDB 11.12 NuGet) | Lucene.NET 4.8 beta00018 (beside a store) |
|---|---|---|---|---|---|---|
| Full-text search | **Good.** FTS5 is built in: bm25 ranking, snippets, prefix, phrase, NEAR, and porter or trigram tokenizers. It has no fuzzy or typo matching, and porter stemming is English only. **Measured:** rare word p95 1.8 ms, common word p95 42 ms; adds 27 MB. | **None.** | **Weak.** The FTS extension is downloaded at runtime (22 MB). The index is a static build that does not follow updates; 2.0 adds an `incremental` option. **Measured:** 5 s to build, 43 ms per query. | **None.** A second index is needed. | **None.** | **Best.** Fuzzy matching, analyzers, highlighting and facets. But it is still beta after 10+ years, and it is a second store to keep consistent. |
| Readers in other processes while one process writes | **Yes** (WAL). **Measured:** a second process with 8 readers saw no BUSY and kept p95 at 1.3 ms. Same machine only, no network share. | Only in "shared" mode: a mutex, and the file is closed after each operation. Slow. | **No.** One read-write process, or several processes that are all read-only. | **Yes.** It is the best at this: readers never block. | **No.** One primary; secondary instances must catch up by polling. | One `IndexWriter` per directory. Readers in other processes must reopen to see changes. |
| Crash and power-loss safety | **Strong.** Atomic commit. Survived 20 of 20 kills (first assessment). With `synchronous=NORMAL` in WAL, the last transactions can be lost on power loss, which is fine for a cache whose files win. | Journaled. Has a history of corruption issues. Not measured. | WAL plus checkpoint. Not measured. | **Strong.** Copy-on-write: never corrupt, and a crash loses at most the open transaction. | Strong (WAL). | The commit point is safe. Not measured. |
| Partial load, bounded memory at 50× | **Yes.** **Measured:** 5,875 active item rows read cold in 45 to 56 ms, using 26 MB private memory and 1.8 MB managed. The page cache is bounded (`cache_size`). | Yes. In-process cache. | Yes, but slow for point reads. **Measured:** p95 10 ms. | **Yes.** It is mmap: the OS pages data in, and memory is bounded by the working set. | Yes. | Yes, for search only. |
| Single-file publish | **Verified.** `e_sqlite3.dll` sits beside the exe. | Managed only. | **Verified.** `duckdb.dll` beside the exe. The FTS extension still needs a download or a separately shipped file. | **Verified.** `lmdb.dll` beside the exe. | Not tried. | Managed. |
| Native size and platforms | **2.0 MB.** win, linux and osx for x64 and arm64. | 0 | **35 MB**, plus 22 MB for the FTS extension. | **0.12 MB.** win, linux, osx, ios and android. | 45 MB package for all platforms. Per-platform size not checked. | About 5 MB managed (core plus J2N), plus analyzers. |
| Schema changes | `user_version` plus delete-and-rebuild (it is a cache), or `ALTER TABLE`. | Schemaless documents. | SQL `ALTER`. | No schema: you version your own byte layout. | Your own byte layout. | Rebuild the index. |
| Tools to open the file | **Excellent.** The `sqlite3` CLI, DB Browser for SQLite, DBeaver, VS Code extensions. | LiteDB Studio (Windows). | DuckDB CLI, DBeaver. | `mdb_stat` and `mdb_dump` only. | `ldb` only. | Luke (Java). |
| License | Public domain. | MIT | MIT | OpenLDAP Public License (BSD-style). | GPLv2 or Apache 2.0 (dual); the wrapper is BSD-2. | Apache 2.0 |
| Maintenance risk | **Lowest.** Supported to 2050. The .NET provider ships with every .NET release. | **High.** v5 has had no stable release since July 2024, and v6 is prerelease only. | Low for the engine. The .NET binding is maintained by one person. | Low for LMDB. The .NET wrapper has a single maintainer, and LMDB 1.0 changed the file format. | Medium. A community wrapper. | Medium. Still beta. |
| Fit with `writer.lock` and the single writer | **Natural.** The writer owns the only read-write connection. Others open `Mode=ReadOnly`. `writer.lock` still decides who owns the board files. | Fits in one process. Breaks the "several processes later" requirement. | Its process lock is stricter than ours: a second process cannot even read while the app runs. | Fits: one writer transaction at a time across processes, plus `writer.lock`. | Breaks "several processes later". | Fits only as a derived index that the writer maintains. |

**Quickly dismissed:**

- **FASTER:** "no longer actively maintained". Garnet is a server, not an embedded store.
- **ZoneTree:** a key-value LSM store, MIT. It has a separate full-text library, but no SQL, no multi-process story and one maintainer.
- **Realm .NET:** the Atlas Device SDK reached end of life on 30 Sep 2025. It continues only as a community fork.
- **Embedded Postgres** (MysticMind.PostgresEmbed): it downloads about 100 MB of server binaries on first start and runs a server process. That is a server, not embedded.
- **Firebird embedded:** a third-party native package and a niche ecosystem.
- **Turso / libSQL .NET:** prerelease, and FTS5 is not built in.
- **RavenDB Embedded:** AGPLv3, or a commercial licence with a yearly renewal.

## Measurements (this machine, .NET 10.0.203, 3 Dec 2026)

**Data.** The real board's text (147 change folders, 975 notes; proposals, tasks and note bodies) was read without modification and replicated 50 times. That gives 7,350 items and 48,750 notes, 40.7 M characters in all.

**Schema.** `items` and `notes` tables plus two external-content FTS5 tables (`items_fts`, `notes_fts`) kept up to date by triggers. WAL mode, `synchronous=NORMAL`, `busy_timeout=5000`.

**Index build at 50×, one transaction:**

| Variant | Build time | File size |
|---|---|---|
| SQLite without FTS | 1.0 s | 55 MB |
| SQLite + FTS5 porter (with `optimize`) | 8.2 s | 82 MB (FTS adds 27 MB) |
| SQLite + FTS5 trigram | 23 s | 205 MB (FTS adds 150 MB) |

At today's size (1×) a porter rebuild works out to about 0.2 s.

**Search at 50×, quiet.** Each query returns the top 50 across notes and items, ranked by bm25, with a snippet. The first query was dropped and the next 100 timed.

| Query | Porter: hits, p50 / p95 | Trigram: hits, p50 / p95 |
|---|---|---|
| Common word `tests` | 26,800 hits, 36 / 42 ms | 23,450 hits, 34 / 50 ms |
| Rare word `attributes` | 200 hits, 0.9 / 1.8 ms | 350 hits, 12 / 16 ms |
| Prefix `sandb*` | 600 hits, 7.2 / 8.4 ms | 600 hits, 6.6 / 12 ms |
| Phrase `"single writer"` | 50 hits, 0.4 / 0.8 ms | 0 hits (the trigram phrase did not match) |

Ranking a common word costs time in proportion to its hits, because bm25 scores every match before the top 50 are taken.

**Concurrency: 8 reader threads and 1 writer at 50 writes/s, for 30 s.**

- **Reads:**
  - 70% read one item plus its note headers;
  - 20% list 100 items of one status;
  - 10% run an FTS search (top 20, ranked) for one of 10 common words.
- **Writes:** each transaction updates one item's status, description and JSON (re-indexing its FTS row) and adds one 450-character note.

| | Writes ok / BUSY | Write txn p50 / p95 / max | Point read p50 / p95 / p99 | List 100, p95 | Search, p95 | WAL at end |
|---|---|---|---|---|---|---|
| SQLite, readers in-process (own connections) | 1,501 / **0** | 2.3 / 4.8 / 30 ms | 0.12 / 0.92 / 1.6 ms | 2.0 ms | 103 ms | **128 MB** |
| SQLite, readers in a **second process** | 1,501 / **0** | 1.3 / 4.5 / 89 ms | 0.15 / 1.17 / 1.9 ms | 2.6 ms | 141 ms | **125 MB** |
| The same, plus `wal_checkpoint(TRUNCATE)` every 250 writes | 1,501 / **0** | 1.4 / 5.4 / 449 ms | 0.17 / 1.35 / 2.3 ms | 3.0 ms | 161 ms | **0.1 MB** |
| LMDB, readers in-process (no search) | 1,501 / n/a | 1.2 / 3.2 / 25 ms (fsync per commit) | 0.002 / 0.004 ms | 0.27 ms (cursor scan) | n/a | 71 MB file |
| DuckDB, readers in-process (no search) | 1,501 / 0 errors | 4.5 / 8.3 / 47 ms | 4.6 / 10.4 ms | 8.8 ms | n/a | 70 MB file |

- **WAL growth is the one surprise.** With readers always active, the automatic checkpoint can never reset the WAL, so it grew to 125 MB in 30 s, exactly as `wal.html` warns. A `TRUNCATE` checkpoint every 5 s keeps it at 0.1 MB. It costs the writer one stall of up to 450 ms while it waits for readers, which is acceptable when the writer runs it while idle.
- **Search p95 rises from about 40 to 100–160 ms under write load.** New FTS segments are not merged until automerge or `optimize` runs. Search should be debounced and run off the window thread, and the writer should run `optimize` when idle.
- **LMDB's reads are 50 to 300 times faster than SQLite's**, but SQLite's are already at or below 1 ms, so that never shows on screen.

**Cold partial read** (SQLite, read-only, ReadyToRun single-file, 50× database): 5,875 non-done items (id, title, status) arrive in 45 to 56 ms. Adding 40,922 note headers brings that to 115 to 128 ms. Memory: 24 to 27 MB private, 1.8 MB managed. For comparison, the whole-snapshot load of the first assessment took 823 ms and 80 MB managed.

## Recommendation: SQLite (Microsoft.Data.Sqlite + bundle_e_sqlite3), porter FTS5, WAL

It is the only candidate that meets (a), (b) and (c) **in one store**:

- **Search:** FTS5, with good enough relevance and highlighting, rare words under 2 ms and common words about 40 ms at 50×.
- **Processes:** other processes can read and search while the one writer commits. Measured: 0 BUSY, point reads p95 at or below 1.4 ms.
- **Partial reads:** bounded memory, demonstrated at 50×.
- **Practical:** crash-safe, a 2 MB native file already verified in the publish, a public-domain licence, support to 2050, and a file the owner can open in DB Browser for SQLite.

**What this rules out:**

- **JSON format 2.** It fails (c) and has no search.
- **LiteDB.** No search, a stalled release line, and a mutex-based multi-process mode.
- **DuckDB.** A 35 MB native file plus an extension downloaded at runtime; one process can open the file read-write, and while it does no other process can read it; point reads are 10 ms; it is an analytics engine.
- **RocksDB.** Single process, a large native file, no search.
- **Everything in the dismissed list** above.
- **A Lucene.NET index as the first search solution.** FTS5 is already inside the store, and the writer updates it in the same transaction, so it can never drift.

**Runner-up: LMDB plus Lucene.NET.** It wins only if one of these comes true:

- reads must cost microseconds, for example a reader hammering the index from many processes;
- search needs fuzzy or typo-tolerant matching, language analyzers or facets that FTS5 cannot give.

It costs two stores to keep consistent (two crash domains, so reconcile must check both), a hand-made byte format and secondary indexes in place of SQL, a beta search library, and on Windows a map size to manage.

If only the search requirement outgrows FTS5, the cheaper step is to **add Lucene.NET beside SQLite** as an index derived from it, not to replace the store.

## What changes in the single-writer plan (format-2 chunk C8)

The plan's §3.1 says "It stays JSON ... there is still no case for [SQLite]". Requirements (a) and (c) are that case. Open decision 5 becomes **SQLite**.

**File.** `%LOCALAPPDATA%\RepoTaskManager\index\<name>-<hash12>.db`, plus `-wal` and `-shm`. Local disk only: WAL does not work on a network share, and `%LOCALAPPDATA%` is local.

**Schema sketch.** `PRAGMA user_version = 2`.

```sql
meta(key TEXT PRIMARY KEY, value)            -- repo, seq, git_head, max_item_id, max_note_id, saved_at
folders(path TEXT PRIMARY KEY, item_id INT, archived INT, racy INT, stored_id INT)
stamps(folder TEXT, path TEXT, size INT, mtime INT,  -- UTC ticks; folder '' = specs/ and config.yaml
       PRIMARY KEY(folder, path)) WITHOUT ROWID
items(id INTEGER PRIMARY KEY, folder TEXT UNIQUE, title, status, priority, archived INT,
      created, modified, warning, description TEXT, json TEXT)   -- json = the whole WorkItem; index (archived, status)
notes(id INTEGER PRIMARY KEY, folder TEXT, item_id INT, title, kind, by, created, path,
      size INT, mtime INT, body TEXT)                            -- index (item_id)
events(item_id INT, n INT, at, agent, kind, text, PRIMARY KEY(item_id, n)) WITHOUT ROWID  -- the feed, optional at first
items_fts  USING fts5(title, description, content='items', content_rowid='id', tokenize='porter unicode61 remove_diacritics 2')
notes_fts  USING fts5(title, body,        content='notes', content_rowid='id', tokenize='porter unicode61 remove_diacritics 2')
-- AFTER INSERT/UPDATE/DELETE triggers keep both FTS tables in step (as benchmarked)
```

**Who writes.** Only the board writer thread, through one read-write connection that it owns. Each command does its file writes first, exactly as today, then **one transaction**: patch the rows, set `meta.seq`, commit. Consequences:

- The debounced 2 s whole-file save disappears.
- The writer also runs `PRAGMA optimize`, the FTS `optimize` and `wal_checkpoint(TRUNCATE)` when it is idle.

**Who reads.** The in-memory `BoardSnapshot` stays for what the board paints. With (c), it holds non-archived items and note headers. At 50× that is about 6,000 rows read in about 50 ms. The rest is read on demand through a small pool of read-only connections, off the window thread:

- archived items;
- descriptions and note bodies (which replaces `BodyCache`'s file reads once their stamps match);
- search.

**Other processes.** A CLI, an MCP relay while the app is closed, or a second window process opens `Mode=ReadOnly` and can read and search while the app writes. Board writes still go through the owner of `writer.lock`. SQLite's write lock serializes transactions, not ownership of `openspec/`, so the lease stays exactly as planned.

**Reconcile.** The walk compares the (size, mtime) it lists against `stamps`. At 50× that is 83,000 rows, streamed once per walk, or later skipped per folder by directory mtime. Folders that differ are re-parsed, and their `items`, `notes`, `stamps` and FTS rows are replaced in one transaction. The files win, as before.

A crash between a file write and the row commit shows up as stamps that differ at the next walk. That makes `synchronous=NORMAL` safe here: a transaction lost to a power cut is simply derived again from the files.

**Rebuild from files.** It applies to a format change (`user_version` differs), `SQLITE_CORRUPT`, a failed `quick_check` at start, another repository path, or the Rebuild action:

- build into `<name>.db.new`, then swap it in while no connection is open;
- or close the connections and delete the three files.

There are no SQL migrations: it is a cache, and delete-and-rebuild is the migration.

Rebuild cost: about 0.2 s of database work at today's size; 8.2 s at 50×, of which 7 s is FTS (run on the writer thread, while the app paints from the files as it does on a first start today). Measured at 50×. A rebuild also reads every note body, not just headers, since bodies now live in the index.

**Migration cost.** C8 grows from about 1 day (JSON) to about **4 to 5 days**:

- the package and per-RID native file;
- the schema, `user_version` and the rebuild path;
- the writer's transactions in place of the debounced save;
- `ItemsCache` and `NotesCache` paint from queries;
- the read-only connection pool;
- the idle checkpoint and optimize;
- Rebuild deletes three files;
- tests: the plan's C8 list, plus "a second process reads while the writer commits" and "the WAL stays bounded under readers".

The search UI and an MCP `board_search` tool are separate items. Each costs about 1 to 2 days, because the index is already there. The one-time cost to users is unchanged: the format bump drops every format-1 index once.

## What was not measured

- Power loss. Only process kills were tested, in the first assessment.
- Several writing **processes**. The design has one.
- macOS and Linux.
- LiteDB, RocksDB and Lucene.NET. These are from the literature only.
- A fully cold OS file cache.
- FTS quality on real queries: relevance as judged by a person, and non-English text.
- The DuckDB 2.0 incremental FTS option.
- Search latency after an idle `optimize` under load.
- Whether `PRAGMA mmap_size` helps reads.

The synthetic 50× copies repeat the same text 50 times. Real text would have more distinct terms, which means a slightly larger FTS index and cheaper rare-word queries.

## Sources

- **SQLite:**
  - WAL: https://www.sqlite.org/wal.html
  - synchronous: https://www.sqlite.org/pragma.html#pragma_synchronous
  - atomic commit: https://www.sqlite.org/atomiccommit.html
  - FTS5: https://www.sqlite.org/fts5.html
  - long-term support: https://www.sqlite.org/lts.html
  - licence: https://www.sqlite.org/copyright.html
  - news: https://www.sqlite.org/news.html
  - async in Microsoft.Data.Sqlite: https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async
  - packages: https://www.nuget.org/packages/Microsoft.Data.Sqlite and https://github.com/ericsink/SQLitePCL.raw/releases
- **LiteDB:** https://www.nuget.org/packages/LiteDB , https://github.com/litedb-org/LiteDB , https://www.litedb.org/docs/connection-string/
- **DuckDB:**
  - releases: https://github.com/duckdb/duckdb/releases
  - concurrency: https://duckdb.org/docs/2.0/connect/concurrency.html
  - full-text search: https://duckdb.org/docs/2.0/core_extensions/full_text_search.html
  - .NET: https://www.nuget.org/packages/DuckDB.NET.Data.Full , https://www.nuget.org/packages/DuckDB.NET.Bindings.Full
- **LMDB:** https://www.nuget.org/packages/LightningDB , https://github.com/CoreyKaylor/Lightning.NET , https://www.openldap.org/its/index.cgi/show_bug.cgi?id=8324
- **RocksDB:** https://www.nuget.org/packages/RocksDB , https://github.com/facebook/rocksdb/wiki/Read-only-and-Secondary-instances
- **Lucene.NET:** https://www.nuget.org/packages/Lucene.Net/4.8.0-beta00018 , https://lucenenet.apache.org/docs/4.8.0-beta00018/api/core/Lucene.Net.Index.IndexWriter.html
- **Tantivy:** https://github.com/quickwit-oss/tantivy (no maintained .NET binding)
- **Dismissed:**
  - FASTER: https://github.com/microsoft/FASTER
  - ZoneTree: https://github.com/koculu/ZoneTree
  - Realm: https://www.mongodb.com/docs/atlas/device-sdks/deprecation
  - PostgresEmbed: https://github.com/mysticmind/mysticmind-postgresembed
  - Turso: https://www.nuget.org/packages/Turso.Data.Sqlite
  - RavenDB: https://docs.ravendb.net/licensing/overview
- **Local measurements:**
  - native sizes from the restored packages: `e_sqlite3.dll` 1,972,224 B, `lmdb.dll` 125,952 B, `duckdb.dll` 36,697,896 B;
  - the DuckDB FTS extension as downloaded: 22,642,710 B;
  - publish layout verified with the `dist.pubxml` properties.
