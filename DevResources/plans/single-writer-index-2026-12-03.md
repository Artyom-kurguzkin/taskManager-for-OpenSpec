# One writer owns the index: every board change goes through the sync routine (plan, 3 Dec 2026)

**Status:** plan only, no code changed. It needs a work item to link it to (the owner creates it). It follows #wi247 subtask 1.38 (the hang) and 1.39 (page commands still write on the window thread). Line numbers are at commit `0ab4220` (branch `wi247-hang`). Another agent is changing `OpenSpecStore/IdAllocator.cs`, `Workspace.cs`, the page commands and the watchdog on `wi247-offthread`. Chunk C1 starts after that branch is merged.

## The owner's ruling

> "There are multiple sources that modify the index — that is why they all should talk to the sync routine, which is the only thing allowed to update the index."

The hang in #wi247 1.38 happened because allocating one id read 24,663 note files of 26 worktrees on the window thread. It was a symptom: writers go around the index and work out the truth from disk again. This plan makes one component per repository, the **board writer** (the sync routine), the only thing that changes the board files and the index. Everything else sends it commands or reads its snapshot.

## Part 1: what happens today

![Today: six kinds of writer reach the files by their own paths; the index learns of most of them through the watcher; the id allocator reads every file](single-writer-today.excalidraw.svg)

### 1.1 Who writes board files

| Writer | What it writes | Thread or process | Index in memory | Persisted index | How the others learn of it |
|---|---|---|---|---|---|
| **Store primitive** `OpenSpecStore/Commands.cs:131` `WriteText` -> `WriteLocked` :157 | One file: temp file, then rename. Refused when stale (`LastSeen` differs from disk). | The caller's thread. Uses a per-path `SemaphoreSlim` (:117 `HoldPath`) and the cross-process `FolderLock` (`OpenSpecStore/FolderLock.cs`, a lock file under `<git common>/rtm/locks`). | Indirectly. `Touch` (`OpenSpecStoreModule.cs:212`) records the path and bumps `Version`. `Remember` keeps the written text, and the next reader patches that folder (`ItemsCache.WriteThrough.cs` `Patched`). | Marked `Dirty`. Saved at the next `SaveIndex`. | `Version` bump. The reader that comes next does the work. |
| `DeleteFile` :235, `MoveFolder` :247 | Delete a file, move a folder (archive, rename). | Caller. **No `FolderLock`.** | `Touch`, so the next read does a full pass (a move is not patchable). | Dirty. | As above. |
| **Pages** (`TaskManager/Components/**`) | Every item, note, status and feature command through the module Apis. | About **25 calls run on the window thread**: `Run(WorkItemsApi.X(...))` evaluates the command before `Run` (`RepoPage.cs:150`). Examples: `WorkItemPage.razor:59,149,205,306`, `NotePage.razor:172,198,227,245`, `BoardPage.razor.cs:1113,1164,1188,1213,1225,1262,1288,1308,1325`, `StatusesSection.razor:75`. **18** go through `RunInBackground`/`Write` -> `Workspace.DoLater` (`Workspace.cs:480`), one at a time behind `writes` (:506). | Through the store (write-through). | Dirty. | `Workspace.Do` -> `Notify` (:545) at once, or `NotifyWritten` after 300 ms of quiet (`Workspace.WriteThrough.cs:32`). Then `Changed` fires, and a duplicate scan starts on the pool. |
| `Workspace.CreateItem` `Workspace.cs:643` | New item, including id allocation. | Window thread (#wi247 1.39). | Store. | Dirty. | `Notify`. |
| **MCP board tools** `TaskManager/Mcp/BoardTools*.cs` | Every board_* write. | In the app process, from HTTP on the pool. Serialised by **their own** `Gate` (`BoardTools.cs:34`), which is separate from the pages' `writes` queue. | Store (write-through). | Dirty. | `host.AfterWrite` = `Workspace.NotifyWritten` (`Program.cs:160`, `BoardTools.cs:100`). |
| MCP call plumbing `BoardTools.cs:83,87` | Before every call: `Verify(2 s)`, then **`NotesApi.RepairDuplicates()`**, which can renumber and rewrite files. | Pool, inside the tool `Gate`. | Store. | Dirty. | Same. |
| **Duplicate scan** `WorkItems/Commands.cs:705` `ResolveDuplicateIds`, `Commands.Copies.cs` (`FoldInto`, :82) | Renumbers or folds twin items, moves notes and rewrites yaml and logs. | Started from `Workspace.Notify` -> `Resolve` (`Workspace.cs:565`) on the pool after **every** change, under `scanGate`, which neither the pages' queue nor the tool `Gate` holds. | Store. | Dirty. | `Changed` again. |
| **Notes settle on read** `Notes/Queries.cs:89-120`, called from `NotesCache.cs:100` | When a note's frontmatter id differs from its file name, or two notes share an id: rewrites the note, writes `n<new>.md`, and `File.Delete`s the old file (:113). | **Whoever reads the notes**, inside `NotesCache`'s lock. That can be the window thread. A reader that writes. | Store for the rewrite. The `File.Delete` goes around the store (`MarkOwnChange` only). | Dirty. | Version bump. |
| **Id allocation** `OpenSpecStore/IdAllocator.cs:18-41` | Counter file and `.seen` in `<git common>/rtm`. | Caller's thread, under a file lock with a 5 s poll and `Thread.Sleep` (:59-79). It reads every `.openspec.yaml` (`WorkItems/Queries.cs:123`) or every `notes/n*.md` (`Notes/Queries.cs:166`) of this worktree on **every** allocation (:28). Other worktrees are read again only when their git index changed (the 0ab4220 fix). | No. It ignores the index. | No. | Nobody. |
| `WorkItems/Commands.cs:938` `NextNoteId` (used by merge :921, archive-without-specs :329, `Commands.Copies.cs:82`) | Note numbers for merge and fold notes. | Caller. **Bypasses the counter**: it scans and *opens* every note under `changes/` of this worktree, so it can collide with a number another worktree took through the counter. This is the 5.4 s merge in 1.39. | No. | No. | Nobody. |
| **Board sync engine** `BoardSync/Sync/SyncEngine.cs:219` -> `LocalTree.WriteAtomic` (`LocalTree.cs:184`) | Downloads and merges into `openspec/changes`, and moves files to the trash. | Pool (sync pass). **Around the store**: no `FolderLock` and no `Touch`, so the store's `LastSeen` goes stale. | No. The watcher sees it as an outside edit, then `Verify`, then the next reader re-reads. | Dirty after that. | Watcher (300 ms) or the 5 s focused timer. `sync.Touched += Notify`. The sync's own echo is suppressed by `NoteSyncWrites` (`BoardSyncService.cs:327`). |
| Sync note numbers `BoardSync/Sync/FolderWork.cs:616` | Ids of sync-written clash and carry notes. | Pool. Derived from the manifests, **not the counter**. | No. | No. | As above. |
| Sync replay and adoption `BoardSyncService.cs:755` `AdoptBoardEdits`, :769 `ReplayBoard` | Folds the event logs into item files and turns hand edits into events (#wi246). | Pool, in the project scope, **not serialised** with pages or tools. | Store (write-through). | Dirty. | `Changed`, `Touched`. |
| Marker repair `BoardSyncService.cs:823-840`, `TaskManager/BackgroundJobs/MergeResolver.cs:92` | Rewrites files git left with conflict markers. | Pool, git watcher. Uses `DataFile.WriteAtomic`, **around the store**. Followed by `OpenSpecStoreApi.Refresh()`, which is a blanket "everything is stale". | No, until the blanket refresh. | Dirty. | `Notify`. |
| Attachments `Notes/Commands.cs:184,189,252,291`, `Notes/AttachmentsFolder.cs:168`, `WorkItems/Commands.cs:1015` | Images and plans. Not board items, but notes link to them. | Caller. | Not indexed. | No. | Attachment sync. |
| `openspec/` set-up `OpenSpecStore/Commands.cs:21` | `config.yaml` on first open. | Caller. | Version. | n/a | n/a |
| Chat store `TaskManager/Agents/ChatStore.cs` | `%LOCALAPPDATA%\RepoTaskManager\chats\…`, append only. | Its own lock. | **Not board files**, not indexed. | n/a | Synced as whole files after the board (`BoardSyncService.cs:658`). Out of scope. |
| Agent sandbox `SandboxLauncher.cs:260` | Mounts `openspec/` as an empty read-only folder: the sandboxed agent writes only through the board tools. | n/a | n/a | n/a | Already single-path. |
| Agents in worktrees | Through MCP. The `repo` argument resolves to the **nearest folder that has `openspec/`** (`OpenSpecStoreApi.cs:50`). An agent that does not pass the main path writes the **worktree's own copy** of the board as a "guest" repository. The PreToolUse hook `.claude/hooks/deny-board-edits.js` blocks hand edits. | App process. | Guest repos have their own store state. The main board's index never sees those writes until git merges the branch. | No. | git merge, then the watcher. |
| Humans, git (pull, checkout, merge, stash) | Anything. | Other processes. | Watcher -> `Verify` (`Verification.cs`) -> `Changed`, or the 5 s focused timer (`Workspace.cs:657`). | Dirty. | Watcher. **No `Error` handler and the default 8 KB buffer** (`OpenSpecStoreModule.cs:243-258`). An overflow is lost until the 5 s timer, which runs only while a window has focus. |

Summary: three different serialisations (the pages' `writes` semaphore, the tools' `Gate`, the scan's `scanGate`) plus the sync, none of them shared. Five writers go around the store (sync engine, marker repair, merge resolver, the notes-settle delete, attachments). Three id paths ignore the index (`IdAllocator` with its file scans, `WorkItems.Commands.NextNoteId`, `FolderWork.NextNoteId`). Two readers write (notes settle, and the duplicate repair per tool call).

### 1.2 The index today

- **In memory:** `TaskManager/AppState/ItemsCache.cs` (items, per change folder, with a fingerprint of `relative path|size|mtime ticks` per file and git's racy rule, `ItemsCache.cs:251`) and `NotesCache.cs` (notes per `notes/` folder). `TaskManager/AppState/BoardStorage.cs` is **not** the index: it holds the connected-storage settings (S3 or folder, credentials, approval).
- **Pull model:** the index is rebuilt **by whichever reader asks first** after the store's `Version` moved (`ItemsCache.Board()` :161, under `s.Gate`). A write-only patch is used when only own writes happened (`Patched`). Otherwise it does a full pass: one fingerprint walk of every folder, re-parsing the ones that differ (`ReadFolders`/`Fresh` :212-247). The reader can be the window thread.
- **Verification:** the store's `Verify` (`Verification.cs`) does one listing of `changes/`, `specs/` and `config.yaml` against the held stamps, with the racy set. It runs after a watcher debounce (300 ms), on a tool call older than 2 s (`BoardTools.cs:83`), and every 5 s while focused (`Workspace.cs:657`). The cache does its **own second walk** to fingerprint folders. The #wi249 hand-off already lists "a changed tree is walked twice" as a leftover.
- **Persisted:** `TaskManager/AppState/IndexFile.cs` (format 1, JSON, one file per repository under `%LOCALAPPDATA%\RepoTaskManager\index`, 567 KB for this repository). It holds **items and stamps only, no notes, no max ids, no sequence number, no git HEAD**. At start the board is painted from it (`TryLoadIndex` :304), then verified (`Verify` :351, step `headers`, `Workspace.cs:325`). It is saved after a load and on exit (`SaveIndex` :363) through temp + rename. Rebuild is a Settings action (:405).
- **Second window:** the same process, the same static caches (`AppMode.cs:31-60`, `Workspace.AttachWindow`). **Second app instance:** finds the port taken and does not serve agents (`AgentEndpoint.cs:32`), but its windows still write the same files with their own caches and watcher. **MCP server:** in the app process (`AgentEndpoint.cs:64`). The stdio relay `--mcp` (`McpShim.cs`) answers "The Repo Tasks app is not running" when no app listens. So **nothing writes the board through the tools while the app is closed**: only humans and git do.

### 1.3 The sync routine today

- `BoardSyncService` runs a pass two quiet minutes after `BoardChanged` (`Workspace.Notify`), capped at 15 min (#wi170). It also runs an idle manifest check every 60 s focused or 5 min unfocused (#wi169).
- A pass: follow the attachments folder, then marker repair, then seed status and board events, then adopt hand edits as events, then `Engine` (scan with a stat cache `BoardSync/Sync/StatCache.cs`, plan, transfer, apply at `SyncEngine.cs:219`), then attachments, then chats, then replay status events, then `ReplayBoard` (`BoardSyncService.cs:636-668`).
- The **settle window** (10 s, #wi170, #wi234): a file written within it is left for the next pass, and a folder with any settling file is held back whole.
- The **store lock** (#wi170) is the per-change-folder `FolderLock` used by `WriteText`. The sync engine does not take it.
- **Event log:** every change that must sync is an event in the item's `events.log` or the project's `openspec/changes/events.log` (`WorkItems/Infrastructure/EventLog.cs`, #wi245 decision #n941, #wi246). The logs are unioned by the sync, and each computer replays them into the files (`ReplayBoard`). Statuses are events too (#wi244).
- **Remote changes reach the local index only through the files:** the engine writes, the watcher sees an outside edit, then `Verify`, then the next reader re-reads. The sync is a second writer that the index does not hear from directly.

### 1.4 Git worktrees

- Each worktree has its own checked-out `openspec/` (28 worktrees here). Its board is a branch-local copy.
- What crosses worktrees today: the id counters and `FolderLock`s in `<git common>/rtm` (`IdAllocator.CommonDir`). Agents that pass `repo` = the main path write the main board.
- What does not cross: an agent that leaves `repo` out writes its worktree's copy, which reaches main only by `git merge`. That is why numbers can collide and why the allocator scans other worktrees. The index of one worktree knows nothing of another's.

### 1.5 Design history from the board

- **#wi169** (sync passes): one walk with a stat cache (size, mtime, hash, git's racy rule), a pooled connection, no echo pass, the idle check. Left: tombstone pruning.
- **#wi170** (sync while agents work): settle window, deferral cap, the per-folder OS **store lock**, unique temp names, `events.log` appended under the lock, the PreToolUse hook. Rejected: leases and holding items back until an agent is done.
- **#wi233 / #wi234** (sync deleted 48 of 77 files; half-uploaded merged folder): the sync follows folders by id and never deletes what nothing explains. A folder still settling is held back whole, and the close guard warns. Left: "an outside edit seen by the watcher within 300 ms lands in the app-edit set and can bypass the stale rule".
- **#wi244** (statuses): status edits are events in the project log, replayed in time order.
- **#wi245** (audit), decision #n941: **the event log is the truth for every change**. The sync carries events and each computer rebuilds the files by replaying them.
- **#wi213 merged into #wi249** "The index is the truth: write-through, cheap verification, incremental notes, a persisted index", decision #n882 and plan `index-is-the-truth-2026-11-21.md`. Built: write-through patch, stamp verification instead of blanket refresh, per-item notes, a persisted index, Rebuild index. Startup headers-read went from 1401 to 566 ms. Ruled out: the NTFS journal (it must be portable) and SQLite "for now". **Left** (#n891): `Notify()`/`Do()` not debounced, the tree walked twice, items with a warning not indexed, and the owner's missing-card symptom (a tool call resolving to another root) not reproduced.
- **#wi247** 1.38: the hang, fixed in 0ab4220 by caching other worktrees' maxima in `.seen`. 1.39 is open: page commands on the window thread, a 5 s id-lock wait with `Thread.Sleep`, a 5.4 s merge.

### 1.6 Measured (3 Dec 2026)

| | |
|---|---|
| Board files under `openspec/changes` | 1,665 (6.2 MB) |
| Change folders | 148, of which 72 archived |
| Notes in this worktree | 966. Across all 28 worktrees: 26,562 (#wi247 counted 24,663 in 26) |
| Counters | `work-item` 253, `note` 967 |
| Persisted index for this repository | 567 KB |
| Startup with the index (run 08:48:05) | index painted +297 ms, headers read +450 ms, repo loaded +569 ms, scan-done +5,043 ms (`load repo-task-manager stop 4666ms`) |
| Full `load` of this repository | 2.2 to 11.5 s across recent runs. Business Intelligence: up to 28 s |
| A board pass (`board read … pass`) | median tens of ms, worst 879 ms. A patch: about 3 ms |
| Tool calls | `BoardUpdate` usually 1.5 to 4.7 s. One took **78,606 ms** (the hang). `BoardList` 2.3 s |

### 1.7 Tests

`df95b08` ("commit message") removed 101 test classes from `TaskManager.Tests`. The tree now holds 15 files. The classes the chunks below extend are in `df95b08^`: `CachingTheRepoTests`, `CachingInAppStateTests`, `KeepingAnIndexBetweenRunsTests`, `WritingThroughTheCacheTests`, `WritingTheBoardConcurrentlyTests`, `WritingWithoutBlockingTests`, `RepairingDuplicateIdsTests`, `RepairingMergeMarkersTests`, `ServingAgentsFromTheAppTests`, `AgentsAndTheAppFollowTheSameRulesTests`, `ScanningWithAStatCacheTests`, `SyncingWithConnectedStorageTests`, `SyncingBesideGitTests`, `KeepingNotesTests`, `StartingTheAppTests`. In the tree: `NumberingWithoutReadingEveryWorktreeTests`, `SyncingWithoutDuplicateItemsTests`, `AgentsWorkInsideItemsTests`. See open decision 8.

## Part 2: how others do it

Sources are linked inline. Details marked unverified in the research were left out.

| System | One writer | Outside or offline writers | Cheap verification | What maps here |
|---|---|---|---|---|
| **SQLite WAL** ([wal](https://www.sqlite.org/wal.html), [transactions](https://www.sqlite.org/lang_transaction.html)) | "there can only be one writer at a time". Apps keep one writer connection behind a queue plus a pool of readers (for example [qwr](https://pkg.go.dev/github.com/jpl-au/qwr)). `BEGIN IMMEDIATE` takes the write lock at the start. | Same host only. | Checkpoint folds the WAL back. | **One serialised writer per repository; readers never block it.** |
| **Event sourcing, single projector** ([Fowler](https://martinfowler.com/eaaDev/EventSourcing.html), [Marten async daemon](https://martendb.io/events/projections/async-daemon.html)) | One projector per projection, held by an advisory lock. | Events appended by anyone. The projector applies them in order. | A high-water mark stored **in the same transaction** as the projected rows. Rebuild by replay is routine. | The index is a projection of the files (themselves a projection of the event logs, #wi246). Persist the index with its checkpoint. Rebuild is a normal operation. |
| **Linear sync engine** ([reverse-engineered study](https://github.com/wzhudev/reverse-linear-sync-engine), [talk](https://www.youtube.com/watch?v=WxK11RsLqp4)) | The server puts every transaction in one total order and stamps a monotonic `lastSyncId`. | Clients queue transactions offline and resend them. Deltas are broadcast to all, the sender included. | Compare `lastSyncId`. Behind means catch up or re-bootstrap. | **A sequence number on every applied command, kept in the index.** A reader that is behind knows it. |
| **Replicache / Zero** ([how it works](https://doc.replicache.dev/concepts/how-it-works), [mutators](https://zero.rocicorp.dev/docs/mutators)) | "the server is authoritative" and re-runs each named mutator. It tracks the last mutation id per client. | The client rewinds to server state, applies the patch, and replays pending mutations. A "poke" only prompts a pull. | A cookie as a version. | **Writes are named commands with arguments, not file diffs**, so the writer can re-apply them on fresh state after a pull. |
| **Automerge / Yjs** ([Automerge storage](https://automerge.org/docs/reference/under-the-hood/storage/), [Yjs updates](https://docs.yjs.dev/api/document-updates)) | None: every replica writes, and merges are commutative. | Same. | Content-addressed chunks. Compaction deletes only what it loaded. | Only the storage trick (append-only, compaction that removes what it read). Full CRDTs do not fit hand-edited markdown. |
| **Obsidian** ([MetadataCache](https://docs.obsidian.md/Reference/TypeScript+API/MetadataCache), [data storage](https://obsidian.md/help/data-storage)) / **Logseq** ([external edits](https://discuss.logseq.com/t/external-editor-and-conflicts/16995), [DB version](https://raw.githubusercontent.com/logseq/docs/master/db-version.md)) | The app indexes, with a `changed` event per indexed file. | Vault watcher. Logseq shows "modified on the disk", and Re-index rebuilds. | Startup check against the persisted cache, watcher while running, manual re-index. Obsidian admits the cache "can get out of sync". | Our Rebuild index button and stamp check already exist. Logseq's lesson: **timestamp-wins conflict handling lost data**. |
| **git** ([racy-git](https://git-scm.com/docs/racy-git), [lockfile](https://git-scm.com/docs/api-lockfile), [pack-refs](https://git-scm.com/docs/git-pack-refs), [update-index](https://git-scm.com/docs/git-update-index)) | `<file>.lock` with O_EXCL, write, then atomic rename. Readers see the old or the new file. | Any process takes the lock. | Stat cache per entry. An entry whose mtime is at or after the index's own mtime is "racy" and compared by content. The untracked cache skips unchanged directories by mtime, and fsmonitor avoids lstat of every file. | **Per-file (size, mtime) stamps with the racy rule (we have it), the index written by lock + rename, directory mtimes to skip unchanged folders.** |
| **Jujutsu op log** ([concurrency](https://docs.jj-vcs.dev/latest/technical/concurrency/), [working copy](https://docs.jj-vcs.dev/latest/working-copy/)) | Lock-free: each command writes an operation, and concurrent ones become several heads that the next command merges. | The working copy is **snapshotted before every command**. A workspace rewritten elsewhere becomes "stale". | n/a | **Snapshot outside edits before applying a command.** Keep conflicts visible instead of letting the last writer win silently. |
| **Figma multiplayer** ([blog](https://www.figma.com/blog/how-figmas-multiplayer-technology-works/)) | "our server is the central authority". Last writer wins **per property**. | The client keeps unacknowledged local edits and discards conflicting server echoes. On reconnect it reapplies offline edits. | n/a | Last-writer-wins per field (status, a subtask), not per file, once one writer orders the writes. This matches the owner's #wi246 decision 1. |
| **File watchers** ([FileSystemWatcher](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher), [buffer size](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher.internalbuffersize), [Watchman cookies](https://meta.github.io/watchman/docs/cookies)) | n/a | Default 8 KB buffer (max 64 KB). On overflow the watcher "will lose track of changes" and raises `Error`. Watchman re-crawls on overflow. | Every serious system pairs the watcher with a full rescan. | **The watcher is a hint. A periodic and overflow-triggered stat walk is the guarantee.** |

The three patterns this plan borrows:

1. **One serialised writer that applies named commands and stamps a sequence number** (SQLite's single writer queue, plus Linear's and Replicache's authoritative server). It removes the three unshared locks by construction. The sequence number tells every reader and the persisted index how current they are. Named commands let the sync re-apply them on fresh state instead of merging text.
2. **git's stat cache with the racy rule, and the index written by lock + rename, with its checkpoint** (git, event-sourcing checkpoints). Verification stays one listing with no file reads. The persisted index can be trusted at start when its stamps and sequence number agree with the disk, and thrown away when they do not: the files stay the truth.
3. **Watcher as a hint, periodic and overflow-triggered reconcile as the guarantee, and a snapshot of outside edits before every command** (Watchman's recrawl, the .NET watcher docs, jj's snapshot-before-command). This is how git pulls, human edits and sync downloads enter through the same writer, without a global lock across processes.

## Part 3: the plan

### 3.1 Target architecture

![Target: pages, MCP tools, the board sync and reconcile send commands to one board writer per repository, which writes the files, patches the index snapshot and saves the persisted index; readers read the snapshot](single-writer-target.excalidraw.svg)

**The board writer** (the "sync routine" of the ruling) is one object per open repository in the app process (`TaskManager/AppState/BoardWriter.cs`, new):

- **A queue and one consumer.** A `Channel<BoardCommand>` drained by one long-running task. A command is a named mutation with its arguments (`SetStatus(id, status)`, `AddNote(...)`, `Merge(ids, keep)`, `ApplyRemote(plan)`, `Reconcile(paths | all)`, `RepairDuplicates`). It returns a `Task<CommandResult>` with the new sequence number. Every module command that exists today (`WorkItemsApi.*`, `NotesApi.*`, `FeaturesApi.*`) runs **inside** the writer unchanged at first. The writer is a funnel, not a rewrite.
- **Per command, in order:**
  1. *Snapshot outside edits* for the folders the command touches: re-stat them, and if a stamp differs, ingest first (jj). This replaces the store's "stale, your edit was not saved" refusal for the common case.
  2. Run the command. Its file writes go through the store as today (temp + rename under `FolderLock`, so a process outside the writer, such as a git hook or an old app, still cannot interleave).
  3. Patch the index from what was written (today's write-through `Patched`, but run by the writer, not by the next reader).
  4. Increment `Seq` and publish a new **immutable snapshot** (`BoardSnapshot { Seq, Items, Notes, MaxItemId, MaxNoteId, Stamps }`) with `Volatile.Write`.
  5. Mark the persisted index dirty. It is saved by the writer debounced (2 s after the last command, and on exit).
  6. Raise one coalesced `Changed` (today's 300 ms burst, `Workspace.WriteThrough.cs`), then `sync.BoardChanged()`.
- **Readers** (pages, tool reads, the allocator) call `Board.Snapshot(root)`, which is one volatile read. A reader never walks folders, never parses, and never writes. Bodies (description, events, note text) stay lazily read per item with their stamps (`BodyCache`), which is read-only IO. A page that needs it off the window thread asks through `Task.Run` as today.
- **Threading:** nothing board-related runs on the window thread. Page commands `await writer.Do(...)`, and the window shows the optimistic `show` projection it already has (`RunInBackground(command, show)`). One writer thread per repository. Different repositories write in parallel.

**How each source reaches the writer:**

| Source | Today | Target |
|---|---|---|
| Pages, every window (same process) | `Run(Api…)` on the window thread, or `DoLater` | `await Workspace.Writer(root).Do(cmd)`. `Do`, `Run` and the 25 synchronous call sites are removed. |
| MCP tools (agents, chat panel, sandbox) | `BoardTools.Run` with its own `Gate`, `Verify(2 s)` and `RepairDuplicates` per call | `BoardTools.Run` reads the snapshot and sends writes as commands. No `Gate`, no per-call repair. Verification is the writer's reconcile (the 2 s rule becomes "reconcile if the last one is older than 2 s", queued, not inline). |
| Agents in worktrees | resolve to the worktree's own `openspec/` | `ResolveRoot` maps any path inside a worktree to the **main worktree** of that git common dir (`IdAllocator.CommonDir`'s parent), unless the caller names a different repository explicitly. One board per repository, one writer. Open decision 1. |
| Board sync | Engine writes files directly. Replay and adopt run beside everything | The engine keeps scanning, hashing and transferring off the writer (network IO must not hold the queue). The **apply** step (`SyncEngine.cs:200-222`) becomes an `ApplyRemote(plan)` command: the writer re-checks each file's hash (it already does: "it changed meanwhile: left as it is"), writes, and patches the index. `ReplayBoard`, `AdoptBoardEdits`, `RepairMarkers`, `ReplayStatusEvents` and the seeds become writer commands. The settle window and the hold-back-whole rule stay. |
| Merge resolver (git merge) | `DataFile.WriteAtomic` on the git watcher | A `ResolveMerge` command. |
| Duplicate scan, notes settle | After every `Notify` on the pool, on every tool call, inside readers | A `RepairDuplicates` command, queued by reconcile only when a folder appeared, moved or came from outside (`FolderStamp` changed) or a note file name and id disagree. Readers stop calling `Settle`. |
| Humans, git, other processes | Watcher to `Verify` to the next reader | The reconcile loop below. |
| App not running | Tools refuse ("The Repo Tasks app is not running") | Unchanged (open decision 2). Outside edits made meanwhile are found by the start-up reconcile. |
| Second app instance | Writes beside the first | Single instance: the second launch activates the first window and exits. The writer also holds `<git common>/rtm/writer.lock` (FileShare.None) while a repository is open, so any second owner refuses to write instead of racing (open decision 3). |

**Ids become a read of the index plus the counter.** `IdAllocator.Allocate(root, counter, indexMax)` does this: take the counter lock, compute `next = max(counter, indexMax) + 1`, write the counter, release. `indexMax` is `snapshot.MaxItemId` or `snapshot.MaxNoteId`. Both come free from the index: items carry their stored id, and note numbers come from the **stamp paths** (`notes/n123.md`). A note whose frontmatter disagrees with its name is settled by the repair, where the file name wins. No file is opened. Other worktrees are not scanned. Every allocation in every worktree and process already goes through the shared counter. Numbers made without it (another computer, a hand-made folder, an old version) reach this index through git or the sync. When they do, the writer **raises the counter to the index's maximum** (a high-water write under the same lock), and the existing duplicate repair settles any twin. `WorkItems/Commands.cs:938` `NextNoteId` and `FolderWork.cs:616` use the allocator. The lock wait moves off the window thread with the writer. Open decision 4.

**The reconcile loop: outside edits enter the same way**

![Reconcile: a watcher event, an overflow, the timer, a git HEAD or index change, or the start queue a Reconcile command; the writer stat-walks against the index stamps, re-parses only what differs or is racy, runs repairs as commands, then patches the index](single-writer-reconcile.excalidraw.svg)

- **Triggers:**
  - the watcher, debounced 300 ms (it carries the paths it saw);
  - the watcher's `Error` event, or a buffer overflow: an "all" walk (add the handler, and set `InternalBufferSize = 64 KB`);
  - a timer: 5 s while a window has focus, 60 s otherwise (today it stops entirely when unfocused);
  - a change of git HEAD or `.git/index` (pull, checkout, merge, stash; `GitHistoryApi.Changed` already fires);
  - a tool call when the last reconcile is older than 2 s;
  - the app's start.
- **The walk:** one listing of `changes/`, `specs/` and `config.yaml` with (size, mtime) per file, against the snapshot's stamps. This merges `Verification.List` and `ItemsCache.Fingerprint` into **one** walk (the #wi249 leftover). Unchanged folders can later be skipped by directory mtime, like git's untracked cache, if the walk ever costs more than the 20 to 100 ms it costs today.
- **Racy rule:** a file whose mtime is within 20 ms of the walk is re-checked next time (as `Verification.Slack` and `Stamps.Racy` already do).
- **What differs:** re-parse those folders only. The files win, because they are the durable truth.
- **Then:** if a folder appeared, moved or disappeared, or a note's name and id disagree, queue `RepairDuplicates`. If an item file changed with no event, queue `AdoptEdits` (#wi246 decision 3: a hand edit becomes an event of this computer).
- **Echo suppression is simpler:** the writer knows every path and stamp it wrote. A walk that finds exactly that stamp is not news. This replaces `OwnWrites`, `Written`/`Holds` and the sync's own echo (`IsEchoOfTheSync`).

**The persisted index (format 2).** It stays JSON (567 KB for 1,665 files; SQLite was ruled out in #n882 and there is still no case for it). It adds:

- `seq`: the writer's sequence number at save;
- `gitHead`;
- the stamps of `specs/` and `config.yaml`;
- a per-folder **notes summary** (id, title, kind, by, created, and the stamp it came from), so the feed and the bug counts paint at start without reading 966 notes;
- `maxItemId` and `maxNoteId`;
- items that carry a warning (dropped today).

It is written only by the writer, by temp + rename (as today). **At start:** load it, paint, and queue `Reconcile(all)`. The stamps decide what is re-read. Only a format change, a corrupt file, another repository path, or the Rebuild action trigger a full rebuild. A crash between a file write and the save simply shows up as stamps that differ at the next start. The files win, so no journal is needed for the index itself.

### 3.2 Failure modes

| Case | What happens |
|---|---|
| Crash during one file write | Temp + rename: the old or the new file, never half of one. The index is ahead of nothing, because it is patched after the rename. |
| Crash in the middle of a multi-file command (merge, archive, fold) | Today some files are written and others are not. Target: the command **appends its event(s) first** (the event log is the truth, #wi246), then projects the files. At start, the reconcile finds folders whose log is ahead of their files, and the writer replays them (`ReplayBoard` already does this for synced events). Open decision 7. |
| Persisted index stale or corrupt | Its stamps differ, so those folders are re-read. Unreadable, another version or another repository: rebuild. It is a cache, as today. |
| Two app instances | Single-instance launch, plus the `writer.lock` lease. A process without the lease cannot write and says so. |
| App not running while an agent works | The tools refuse, as today. A human or git edit made meanwhile is caught by the start-up reconcile. |
| App not running while a worktree branch with board edits is merged | The merge rewrites files. The start-up reconcile re-reads them, the repair settles twin numbers, and the counter is raised to the index maximum. |
| Sync conflict (same field changed on two computers) | Unchanged from #wi246: two events, the later one wins per field. The writer applies the merged result as `ApplyRemote`. A local file that changed after the plan was made is skipped and retried next pass. |
| A command arrives while a 2-minute sync is transferring | The transfer runs off the writer. Only `ApplyRemote` queues. A page waits at most for the commands ahead of it, never for the network. |
| The watcher drops events | The `Error` handler forces a full walk, and the timer catches the rest within 5 s (focused) or 60 s. |
| The writer throws on a command | The command's task faults and the page shows the message. The writer loop continues. The snapshot is not published for that command (patch after success only). |
| A long command (merge 5 s) | The window stays responsive because it awaits. Other commands of the same repository wait their turn. That is the point of one writer, and the burst coalescing keeps redraws to one. |

### 3.3 What is kept and what is removed

**Kept:**

- the store's file primitives (temp + rename, `FolderLock`, the per-path gate inside the writer);
- write-through `Patched`;
- `Verification`'s stamps and racy rule;
- `IndexFile` (bumped to format 2);
- the 300 ms burst coalescing;
- the shared counter in the git common dir;
- the event log and `ReplayBoard`;
- the sync's settle window, hold-back-whole rule, plan, transfer and trash;
- the PreToolUse hook;
- the read-only `openspec/` mount in the sandbox;
- the Rebuild index action.

**Removed or rerouted:**

| Bypass today | Goes to |
|---|---|
| ~25 `Run(Api…)` window-thread writes (`RepoPage.cs:150` and the call sites in 1.1), `Workspace.Do` :466, `Workspace.CreateItem` :643 | `await writer.Do(cmd)` |
| `Workspace.DoLater` queue and `writes` (:480-506) | The writer's queue (`DoLater` becomes a thin wrapper, then goes) |
| `BoardTools.Gate` :34, per-call `Verify` :83 and `RepairDuplicates` :87 | Writer commands. Reads go to the snapshot. |
| `Workspace.Notify` -> `Resolve` scan on every change (:545-605) | `RepairDuplicates` queued by reconcile when folders moved |
| `Notes/Queries.cs:89-120` settle inside reads, including its raw `File.Delete` :113 | A writer command. Readers only read. |
| `ItemsCache.Board()` passes on the reader's thread (:161-200) and `NotesCache` loads | Snapshot read. The pass is part of the writer's reconcile. |
| `IdAllocator` file scans (`maxUnder`, `.seen`, `Others`) | `indexMax` from the snapshot |
| `WorkItems/Commands.cs:938` `NextNoteId` (opens every note, no counter) | The allocator |
| `FolderWork.cs:616` `NextNoteId` (manifest-only) | The allocator, through a hook in `SyncOptions` |
| `SyncEngine.cs:219` `LocalTree.WriteAtomic` into the board | `ApplyRemote` in the writer (the engine hands over the plan) |
| `BoardSyncService.cs:823-840` marker repair and `MergeResolver.cs:92` (`DataFile.WriteAtomic`), plus `OpenSpecStoreApi.Refresh()` blanket invalidation | `ResolveMarkers` command, with paths |
| `OpenSpecStore/Commands.cs:235,247` delete and move without `FolderLock` | Take the lock (inside the writer anyway) |
| Watcher without `Error` handling (`OpenSpecStoreModule.cs:243-258`) | `Error` and overflow cause a full reconcile, with a 64 KB buffer |
| Two walks (store `Verify` plus cache fingerprint) | One walk in reconcile |
| `OwnWrites` window and `Written`/`Holds` echo checks, the sync's `Echo` stamp | The writer's own stamp record |

### 3.4 Chunks

Each chunk starts with tests that fail. Run only the named classes while building, and the full suite once at the end of each chunk. One build at a time.

**C1. Ids and id reads come from the index (smallest step; writers not rerouted yet).** Scope:

- `ItemsCache` exposes `MaxItemId(root)` (max of stored ids, archived included) and `MaxNoteId(root)` (max `nN` over the stamp paths of every folder's `notes/`), both from the held entries, with no file read.
- `IdAllocator.Allocate` takes `int indexMax` in place of `Func<string,int> maxUnder`. It keeps the lock and the counter, and drops the scans of this and other worktrees.
- All five allocation sites use it: `WorkItems/Commands.cs:663`, :724, `NextNoteId` :938 (so :329 and :921 follow), `Commands.Copies.cs:82`, `Notes/Commands.cs:18`.
- `FolderWork.NextNoteId` asks the counter through a `SyncOptions` hook.
- After every board pass, the counter is raised to the index maximum when it is lower (pool thread).
- `WorkItems/Queries.MaxIdUnder` and `Notes/Queries.MaxNoteIdUnder` are deleted.

Files: `OpenSpecStore/IdAllocator.cs`, `OpenSpecStoreApi.cs`, `WorkItems/Commands.cs`, `WorkItems/Commands.Copies.cs`, `WorkItems/Queries.cs`, `Notes/Commands.cs`, `Notes/Queries.cs`, `BoardSync/Sync/FolderWork.cs`, `SyncModels.cs` (hook), `TaskManager/AppState/ItemsCache.cs`.

Confirmed by tests:

- extend `NumberingWithoutReadingEveryWorktreeTests`: "a new note number opens no note file"; "a merge's notes take numbers from the counter, not from a scan"; "a number pulled in by git above the counter raises the counter";
- restore and extend `RepairingDuplicateIdsTests` and `WritingTheBoardConcurrentlyTests` from `df95b08^`: "two processes allocating at once never share a number";
- `SyncingWithoutDuplicateItemsTests`: "a sync clash note takes its number from the counter".

Measure: the merge time (5.4 s before) and the note-add time in the log.

Risk: low to medium. The correctness of ids now rests on every allocator using the counter. Old app versions on another computer do not, and the duplicate repair remains the safety net. **Coordinate with `wi247-offthread`, which edits `IdAllocator.cs` and `Workspace.cs`: start after it merges.**

**C2. Readers never build the index.** Scope:

- `ItemsCache.Board()` and `NotesCache.Get()` return the last published snapshot.
- The pass (today run by the first reader after a `Version` change) runs on one background task per repository, triggered by `Version` changes, which coalesce.
- A snapshot has `Seq`.
- Own writes still patch synchronously on the writing thread before the call returns, so a page reads its own write.
- A test seam (`Board.WaitFor(seq)`) replaces readers' implicit refresh in tests.

Files: `ItemsCache.cs`, `ItemsCache.WriteThrough.cs`, `NotesCache.cs`, `CacheState.cs`, `Workspace.cs` (load steps).

Tests: restore `CachingTheRepoTests`, `CachingInAppStateTests` and `ReadingOnlyWhatIsNeededTests`, then add "a read on the window thread after an outside edit does no listing" and "a write is visible to the next read without a pass". Also `WritingThroughTheCacheTests`.

Risk: medium. Staleness windows: a test that edited a file and read at once now waits on the snapshot.

**C3. The board writer: one queue per repository.** Scope:

- Add `BoardWriter` (`Channel`, one consumer, `Seq`, publish, coalesced `Changed`).
- `Workspace.Writer(root)`; `DoLater` and `Do` become wrappers, then go.
- `BoardTools.Run` sends writes to the writer, and `Gate` is removed.
- The ~25 window-thread `Run(Api…)` sites become `RunInBackground`/`Write` with a `show` projection.
- `CreateItem` is awaited.

This closes #wi247 1.39.

Files: new `TaskManager/AppState/BoardWriter.cs`; `Workspace.cs`, `Workspace.WriteThrough.cs`, `RepoPage.cs`, `BoardPage.razor(.cs)`, `WorkItemPage.razor`, `NotePage.razor`, `Worklog.razor`, `StatusesSection.razor`, `SideNavOptions.razor`, `SettingsPage.razor`, `ExaminePanel.razor`, `Mcp/BoardTools*.cs`.

Tests: restore `WritingWithoutBlockingTests` and `ServingAgentsFromTheAppTests`, then add "a page write and a tool write to one item are applied in order, neither lost" and "no board command runs on the window thread" (assert the thread in a fake command). `AgentsWorkInsideItemsTests` stays green.

Risk: medium to high. This is the widest change and touches every page. Do it page by page behind the wrapper.

**C4. Repairs move into the writer; readers stop writing.** Scope:

- `Notes/Queries.Settle` becomes pure: it returns the renumbering it would do.
- The writer's `RepairDuplicates` command does the writes (including the `File.Delete` through the store).
- `Workspace.Resolve` runs only when reconcile or a command reports a folder change.
- `BoardTools` no longer repairs per call.

Files: `Notes/Queries.cs`, `Notes/Feed.cs`, `NotesCache.cs`, `WorkItems/Commands.cs` (`ResolveDuplicateIds`), `Workspace.cs`, `BoardTools.cs`.

Tests: `RepairingDuplicateIdsTests` (restored): "reading notes with two equal ids writes nothing until the writer repairs" and "a tool call does not repair". `KeepingNotesTests`.

Risk: medium. A window where a duplicate shows until the repair lands (within one reconcile).

**C5. Reconcile owned by the writer.** Scope:

- One stat walk serves both the store's verification and the cache's fingerprints.
- Triggers: the watcher (with paths), `Error`/overflow forcing a full walk with a 64 KB buffer, the 5 s / 60 s timer, a git HEAD/index change, a tool call older than 2 s, and start.
- The writer's stamp record replaces `OwnWrites`/`Holds`.
- The merge resolver and marker repair become commands.

Files: `OpenSpecStore/OpenSpecStoreModule.cs`, `Verification.cs`, `ItemsCache.cs`, `Workspace.cs` (`StartVerifying`, `ResolveMerge`), `BackgroundJobs/MergeResolver.cs`.

Tests: restore `ScanningWithAStatCacheTests` and `RepairingMergeMarkersTests`, then add "a watcher overflow leads to a full walk", "an edit while unfocused is seen within 60 s", "a git checkout is reconciled without a watcher event", and "a racy file is re-checked".

Risk: medium. Timers and the watcher are flaky in tests, so use the existing `TimeProvider` seams only.

**C6. The sync enters through the writer.** Scope:

- `SyncEngine` returns the plan's writes as an apply callback, and the service runs it as `ApplyRemote` in the writer.
- `ReplayBoard`, `AdoptBoardEdits`, `RepairMarkers`, `ReplayStatusEvents` and the seeds become commands.
- `NoteSyncWrites`' echo stamp goes.
- `BoardChanged` comes from the writer.

Files: `BoardSync/Sync/SyncEngine.cs`, `LocalTree.cs`, `BoardSyncApi`, `TaskManager/BackgroundJobs/BoardSyncService.cs`.

Tests: restore `SyncingWithConnectedStorageTests`, `SyncingBesideGitTests` and `ReportingWhatTheSyncDidTests`, then add "a page write during a pass's transfer is applied before the pass's apply and not overwritten" and "a downloaded file patches the index without a watcher event". `SyncingWithoutDuplicateItemsTests`.

Risk: high. The sync has the most edge cases (#wi233, #wi234). Keep the engine's plan and checks unchanged and move only where it writes.

**C7. Worktree agents write the main board.** Scope:

- `BoardTools.ResolveRoot` maps a path inside a linked worktree to its main worktree (git common dir's parent) unless `repo` names another repository.
- Update the tool help and AgentGuide.
- The worktree's `openspec/` copy is read by git only.

Files: `TaskManager/Mcp/BoardTools.cs`, `OpenSpecStoreApi.FindRepoRoot` (or a new `BoardRoot`), `AgentGuide`.

Tests: restore `AgentsAndTheAppFollowTheSameRulesTests`, then add "a tool call from a worktree with no repo writes the main board" and "an explicit other repository is kept".

Risk: low. It can go before C3 if the owner wants it first. It is independent.

**C8. Persisted index format 2 and one owner.** Scope:

- Add `seq`, `gitHead`, specs/config stamps, the notes summary, max ids, and items with warnings.
- Only the writer saves (debounced).
- Start paints items **and notes** from it.
- Add the `writer.lock` lease in the git common dir and single-instance launch.

Files: `IndexFile.cs`, `ItemsCache.cs`, `NotesCache.cs`, `Program.cs`/`MainWindowLauncher.cs`, `Api/AgentEndpoint.cs`.

Tests: restore `KeepingAnIndexBetweenRunsTests` and `StartingTheAppTests`, then add "a start with a valid index reads no note file", "a format-1 index is rebuilt", and "a second instance does not write".

Measure: startup `headers-read` and `scan-done` before and after (`tests/startup-time.ps1`).

Risk: medium. A format bump drops every saved index once, which costs one slow start.

**C9 (only if open decision 2 says so). Writes while the app is closed.** The relay appends commands to `<git common>/rtm/inbox/*.json` instead of refusing. The writer drains them in order at start, as Linear and Replicache replay queued transactions. Risk: medium. Agents would act on a board they cannot read back until the app opens.

**Order:** C1, C2, C3, C4, C5, C6, C8. C7 can go anywhere after C1. C9 is optional.

### 3.5 Open decisions for the owner

1. **Worktrees: one board per repository?** Recommendation: **yes**. Tool calls from a worktree write the main board (C7), and the worktree copies are just git's. Today an agent that forgets `repo` writes a copy the board never shows until a merge (likely the #n891 "missing card").
2. **App not running:** keep refusing, run a headless writer, or queue to an inbox (C9)? Recommendation: **keep refusing**. Every agent today runs from the app (chat panel, sandbox) or beside it, and a closed app means nobody sees the board anyway. Revisit if an agent ever needs to work unattended.
3. **Second app instance:** single-instance launch, or a lease with forwarding to the owner? Recommendation: **single instance plus the `writer.lock` lease** as a guard. Forwarding adds a protocol for a case that has no use.
4. **Stop scanning other worktrees for ids?** Recommendation: **yes**. The shared counter covers every allocation made by this app in any worktree. Numbers from elsewhere raise the counter when the index sees them, and the duplicate repair is the safety net. The `.seen` cache from 0ab4220 then goes.
5. **Index storage:** JSON or SQLite? Recommendation: **JSON** (format 2). At 1,665 files and about 600 KB, a load is tens of ms. Revisit past about 20,000 files.
6. **Writer scope:** one per repository or one for the app? Recommendation: **per repository**. Repositories never share files, and a slow merge in one should not hold another.
7. **Multi-file commands write their events first** (journal before files) so a crash mid-merge is finished by replay at start. Recommendation: **yes**, as part of C3 for merge, archive and fold. It follows #n941 ("the event log is the truth").
8. **The 101 test classes removed in `df95b08`.** Was that deliberate? Recommendation: **restore the classes these chunks extend** (listed per chunk). Without them the chunks have no regression net for the cache, the sync or concurrency.

### 3.6 Verification at the end

- The full suite, once, after each chunk.
- After C3: the real app on the owner's repository (hidden desktop, `tests/hidden-app.ps1`). Add a note in the feed and merge two items while an agent writes through the tools. The window never stops answering (the watchdog logs nothing), and the log shows one `write` per command with increasing `seq`.
- After C8: startup timings against section 1.6.
- After C6: two computers on one folder storage (as for #wi234). Edit on both, sync, and check that both boards agree and nothing was lost.

## Files

- Plan: `DevResources/plans/single-writer-index-2026-12-03.md`
- Diagrams: `single-writer-today.excalidraw(.svg)`, `single-writer-target.excalidraw(.svg)`, `single-writer-reconcile.excalidraw(.svg)`
- Earlier plans this builds on: `index-is-the-truth-2026-11-21.md`, `board-from-event-log-2026-12-01.md`, `event-log-audit-2026-12-01.md`, `sync-cost-and-agent-safety-2026-11-16.md`, `half-uploaded-folder-2026-11-27.md`, `statuses-sync-between-computers-2026-12-01.md`
