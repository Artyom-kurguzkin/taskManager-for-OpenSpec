# Board state is replayed from the event log (#wi246)

**Status:** built 2026-12-01, staged; regression 1613 passed, 0 failed (#wi246 In Review). It depends on #wi244 (status events, built and staged) and #wi245 (the audit and the owner's decisions). Research: [board-from-event-log-research-2026-12-01.md](board-from-event-log-research-2026-12-01.md), with numbers [n] below. Audit: [event-log-audit-2026-12-01.md](event-log-audit-2026-12-01.md), row numbers "row n".

## Owner's decisions, 2026-12-01 (they override the text below where it differs)

1. **Concurrent edits are two separate change events; the later one takes precedence.** No sync-conflict note and no line merge for long text: both events stay in the log, the fold shows the later.
2. **One editing session is one event, for everything.** When the same computer edits a thing, pauses and edits it again (a note, a description, a title, a subtask, any field), that is one event, not one per keystroke or save: the writer replaces its own latest event for that target and field while no other event for it came in between and the session is still open (same origin, same actor, within the session window). Generalised to every kind.
3. **A file changed by hand or by a git pull with no event becomes an event** from this computer.
4. **Replay writes the item files right away.** No two-week shadow period and no per-project gate: the comparison (step 3) only reports; C8 follows C6 directly.

## Why

The owner, 2026-12-01: "Rename is an EVENT. why aren't you using event log for syncing", "same with creating new status or merge", "do an audit and figure out all the useful events you should keep track of". The decision on #wi245 (note n941) follows from that:

- Every board change is an event. The sync carries events, and each computer rebuilds the files by replaying them in order. The file merge goes away step by step.
- Hide (the board's delete) is an event and applies on every computer.
- Saved arrangements and status merges follow the owner. My order, filters, view options and widths stay on each computer.

Today, 30 of the 59 audited actions leave an event line, 14 never reach the other computer, and **none is replayed**. The sync merges files field by field, and events.log is only a worklog (audit section 1).

## What the industry does

- **Record-style data (a board of items with fields)** is synced as per-field changes, and the highest clock wins per field. Actual [21], cr-sqlite [24] and PowerSync [10] all do this. Concurrent edits of different fields both survive, and only edits of the same field compete.
- **Order** comes from a logical or hybrid clock, never from the wall clock alone. git-bug uses Lamport clocks [17]. Fossil replays by timestamp and warns that a clock that is wrong by months breaks it [18]. A hybrid logical clock is the standard fix [19][20].
- **Deletes** are tombstones that outlive the data and win over a concurrent edit [7][10].
- **Idempotency:** an event id is the dedup key, and replay is safe to repeat [14][10].
- **Old and new versions** read events by field and keep unknown kinds and fields untouched [22][16].
- **Projections** are rebuildable caches. A new projection runs beside the old one until it agrees with it [15][26].
- **Migration** writes one conversion event per record, not a burst of fake edits [27].
- **Logs in git** (git-bug [17], git-annex, earlier research) are append-only lines that readers sort and dedup. `merge=union` gives no order [23].

## Design

![Action, event, log, sync, replay, files: one change on computer A rebuilt on computer B](board-from-event-log.excalidraw.svg)

How to read it: the top row is computer A. An action writes one event line to a log in `openspec/changes`, and the files are written in the same step. The storage (and git) carries the logs down to computer B, which unions them and replays them into its files. The box on the left lists what never becomes an event.

### 1. The event envelope

Every event is one line in the existing events.log format, so the worklog, analytics and the union merge keep working:

```
2026-12-01T19:31:23+11:00 | Artyom | title | {"id":"a1b2c3-9f0e7d6c5b","c":"2026-12-01T08:31:23.412Z/0000/a1b2c3","t":"wi:246","f":{"title":"Board state is replayed"},"say":"Old title -> Board state is replayed","v":1}
```

| Field | Meaning |
|---|---|
| line time, who, kind | As today. `who` is the actor and `kind` the event kind, so the worklog groups and filters still work. |
| `id` | `origin-random10`, exactly #244's id (`StatusLog.NewId`). It is the dedup key. |
| `c` | The hybrid clock: UTC ms time `/` 4-digit counter `/` origin. It sorts as plain text and is the only thing that orders events. |
| `t` | The target: `wi:<id>`, `st:<subtask id>`, `n:<note id>`, `proj`, `feat:<path>`, `lane:<column>/<lane>`, `arr:<name>`. |
| `f` | The fields set by the event, by name. A field it does not mention is untouched. |
| `say` | The human line the worklog shows today (`old -> new`). `EventLog.Parse` returns it as the event's text, so nothing that reads the worklog changes. |
| `v` | The schema version, 1. |

**The clock.** Each new event takes `max(now, newest clock in the log it goes to + 1 tick)`. This is read inside the same folder lock that `EventLog.Write` already holds for the append (`OpenSpecStoreApi.UpdateText`), so the app, the MCP server process and the CLI can never write an older clock into one log, even at the same moment. Conflicts only compare events of the same target, and those always live in the same log, so a clock that is monotonic per log is enough. No clock state has to be shared between processes.

A clock more than 24 hours ahead of this computer is accepted but does not push the local clock, and the sync report says "an event from the future". Fossil's failure mode [18] is the reason.

**Upcasting [16].** #244's status lines (JSON with `id` but no `c`) read as `c = line time / 0000 / origin`. Old plain lines (`Backlog -> In Progress`) stay worklog only and are never replayed; the seed (section 8) covers them.

### 2. Where the logs live: per-item logs plus the project log (both, as today)

- **Item events** go to `openspec/changes/<item>/events.log`, the log the item already has. **Project events** (statuses, features, lanes, folders, arrangements, status merges) go to `openspec/changes/events.log`, the log #244 introduced.
- **Why not one log per computer** (Scuttlebutt [28])? It would end write contention, but every reader of the worklog, the analytics and git history would have to change. The item's log would also stop moving with its folder when it is archived, merged or renumbered (FolderPass already follows those moves). Contention is already solved: appends go through the folder lock, and the sync unions lines (EventLogMerge).
- **Why not one project log for everything?** It would be a hot file that every edit and every agent writes. A git conflict there would touch the whole board, not one item.
- **git.** The logs are committed by the user with the files. A git merge of a log is fine in any line order, because readers sort by `c` and dedup by `id` [23]. A conflict marker in a log is rebuilt by the existing marker repair (RepairMarkers, EventLogMerge as a union). Nothing is written to the user's `.gitattributes`.
- **Concurrent agents over MCP.** They write through the same commands and the same folder lock, and they use the same origin, because `repo` is the main repository path. Their events are local events: they are written to the files directly and never replayed on the same computer.

### 3. The event catalogue: every row of the audit

Kinds keep today's names wherever one exists, so the worklog does not change. New kinds are in **bold**. "Rule" names the conflict rule (section 5): **L** = last writer wins per field (highest `c`), **S** = set of elements (add/remove per element, highest `c` per element), **T** = tombstone (final, wins over concurrent edits), **W** = worklog only (never replayed), **P** = per computer (no event).

| Rows | Action | Kind(s) | Target | Fields | Rule |
|---|---|---|---|---|---|
| 1, 2 | Create (UI, board_create) | `created` | wi | all header fields, `folder`, `description`, `subtasks[{sid,text}]` | first create wins; a second create of the same id is #24's renumber |
| 3, 4, 5, 41 | Hide, show, cancel/duplicate/superseded | **`hidden`**, **`shown`**, `resolution` | wi | `reason`, `resolution` | L on `hidden`; shared on every computer (owner) |
| 6 | Archive | `archived` | wi | `folder` | T for status edits after it (un-archive is refused today) |
| 7 | Merge items | `merged-from` (new item), **`removed`** (each source, `into`), `dependency-removed`/`-added` on dependents | wi | `from[]`, `into` | T on the sources; S on dependents |
| 8 | Split subtasks out | `subtask-moved`, `made-from-subtask`, `dependency-added`, `status` | st, wi | `sid`, `to` | as their kinds |
| 9, 11, 12, 13 | Title, status, priority, label | `title`, `status`, `priority`, `label` | wi | the field (`status` sets `moved`, `started` too) | L |
| 10 | Description | `description-edited` | wi | `text` (whole proposal.md) | L, the loser kept as a sync-conflict note [6] |
| 14 | Dates | `dates` | wi | `started`, `due` | L per end |
| 15, 17, 19, 20, 21 | Contributors, dependencies, docs, tests, commits | `contributor-*`, `dependency-*`, `doc-*`, `test-*`, `commit-*` | wi | `value` | S |
| 16 | Move to a feature | `feature` | wi | `features[]`, `unlinked[]` | L |
| 18 | Plan link | `plan-linked`/`-unlinked` | wi | `path` | L on `plan` |
| 22 | Lane of an item; the lane list | **`lane-set`** (item), **`lane-added`**/**`lane-removed`** (project) | wi, lane | `column`, `lane` | L per column; S for the list |
| 23 | Mark reviewed, agent stamp | **`reviewed`**, **`agent-stamped`** | wi, st, n | `at`, `by` | L |
| 24 | Duplicate id repaired | `renumbered` | wi | `from`, `to` | applied first: an alias from the old id to the new |
| 25, 26, 27, 28, 29 | Subtask add, edit, tick, remove, move | `subtask-added`, **`subtask-edited`**, `subtask-done`/`-reopened`, `subtask-removed`, `subtask-moved` | st | `sid`, `after`, `text`, `done` | add creates; L on text, done, place; T on remove |
| 30 | Clear the agent mark | **`agent-stamped`** with `by: null` | st | | L (was cosmetic and silent) |
| 31, 35 | Subtask to note, note kind | `converted` | st, n | `from`, `to`, `kind` | T on the source plus an add of the target |
| 32, 36 | Add a note, record a decision | **`note-added`** | n | `nid`, `kind`, `title`, `body` | create once |
| 33, 38 | Edit a note's text, title, links, commits, review | **`note-edited`** | n | the fields changed | L per field, body as text (L, loser kept) |
| 34 | Delete a note | **`note-deleted`** | n | | T; the sync reads it as a removal reason, like `spec-removed` |
| 37 | Bug resolved or reopened | **`bug-resolved`**, **`bug-reopened`** | n | `at` | L on `resolvedAt` |
| 39, 40 | Attach, remove an attachment | `attachment-added`, `attachment-removed` | n | `path`, `sha256`, `size` | S; bytes stay in the attachments sync |
| 42, 59 | Agent progress (board_log), sync conflict | `started` ... `done`, `sync-conflict` | wi | as today | W |
| 43, 60 | My order, list columns | none | | | P (owner) |
| 44-47 | Status add, rename, remove, move | `status-added`/`-renamed`/`-removed`/`-moved` (#244, as built) | proj | as #244 | #244's replay, now ordered by `c` |
| 48, 49 | Status merge, unmerge | `status-merged`, `status-unmerged` (#244) | proj (each open project) | as #244 | folded as #244 (StatusMergesOf) |
| 50, 51, 52 | Feature add, rename, remove | **`feature-added`**, **`feature-renamed`**, **`feature-removed`**, plus `feature` on each linked item | feat | `path`, `to` | rename moves the folder; T on remove |
| 53 | Delta spec text | **`spec-edited`**, `spec-removed`, `spec-moved` | wi | `cap`, `text` | L per capability (loser kept); T on remove |
| 54 | Plans folder | **`plans-dir-set`**, **`plan-moved`** per rewritten link | proj, wi | `from`, `to` | L |
| 55 | Attachments folder | **`attachments-dir-set`** | proj | `from`, `to` | L |
| 56 | Storage address | **`storage-address-proposed`** | proj | `provider`, `endpoint`, `bucket`, `path` | L, never applied without this computer's approval; keys never in a log |
| 57 | Test-result globs | **`test-globs-set`** (only once a UI exists; a hand edit is adopted, section 9) | proj | `globs[]` | L |
| 58 | Agent guide | none: derived from 54 and 55 | | | rebuilt |
| (new) | Saved arrangement | **`arrangement-saved`**, **`arrangement-deleted`** | arr (project log of the board's project) | `name`, `options` (BoardOptions) | L per name; T until saved again |
| (new) | Seed | **`imported`** | wi, proj | every field the files hold | the lowest-ranked writer: any later event wins |

### 4. Replay and projection

- **What is projected.** Projected from the item log: `.openspec.yaml` (`x-rtm` fields), `proposal.md`, `tasks.md`, notes (`notes/n<id>.md`) and delta `specs/`. Projected from the project log: `config.yaml` `x-rtm` keys (statuses, lanes, features, plansDir, attachmentsDir, boardStorage as a proposal), `openspec/specs/<feature>` folder moves, and arrangements and merges in this computer's settings, as a cache.
- **The fold is pure.** `Projection.Fold(events)` gives an `ItemState` or `ProjectState` from events in any order: it sorts by `c`, dedups by `id` and applies the rules in section 5. The result does not depend on arrival order. That is the convergence test.
- **When.** After every sync pass that ended Synced or NothingToDo (where #244 replays now), only for logs whose length or tail hash changed since this computer's cursor. Also at app start for logs git changed (the cursor no longer matches). Never on a timer.
- **Local writes are write-through.** A command appends its event and writes the file in one step under the folder lock. Its own computer never replays its own events; the projection only confirms them.
- **Writing.** The projected state is compared with the files, and only differing fields are written, through the existing `Update`/`WriteText` with `Replaying = true`, so a replay writes no new events. Writes count as the app's own edits, so the next pass does not mistake them for outside edits (NoteSyncWrites).
- **Per-computer memory.** `board-events.json` in the project's data folder holds the cursor per log (byte length and a hash of the last line), the projection cache (the last projected state per target, the snapshot [26]) and `seeded`. It replaces #244's `status-events.json`, whose applied ids are read once. Deleting the file only costs one full replay.

### 5. Conflict rules per field

- **Scalar fields** (title, status, priority, label, dates, feature, plan, lane per column, hidden, review stamps, note fields, folders): the highest `c` wins, and ties break by origin, as part of `c`. Field-level, not file-level: a title edit on A and a status edit on B both survive.
- **Long text** (description, note body, delta spec): last writer wins on the whole text. When two edits are concurrent (neither had seen the other: the loser's clock is newer than the last event of that target the winner's log had), the loser's text is kept as a `sync-conflict` note on the item, as the marker repair does today [6].
- **Sets** (contributors, dependencies, docs, tests, commits, attachments, lanes, features): per element, the latest add or remove wins.
- **Subtasks** get a stable `sid` (the id of their `subtask-added` event) and an `after` anchor [4]. The order is the anchor chain, and ties between subtasks inserted after the same anchor break by `c`. The sid is kept in the projection cache, mapped to the line, and not written into tasks.md, so the file the user reads and commits does not change shape.
- **Status rename on a project** (#244) moves the items. Each moved item also gets its own `status` event, from #245 F6, so the item log tells the whole story.

### 6. Deletion, hide and tombstones

- **Hide is a field, not a deletion.** `hidden`/`shown` with L: a later `shown` on any computer restores the item everywhere. The board's delete, the item page's Restore, an agent's hide and a resolution all write it. This computer's `HiddenItems` setting is written as `hidden` events once (C7) and is then only a cache.
- **Removal is a tombstone [7][10].** `removed` (a merged source), `note-deleted`, `subtask-removed`, `feature-removed`, `spec-removed` and `arrangement-deleted` are final for that target. A later edit of a removed target stays in the log, is skipped by the fold, and is reported once in the sync report. Tombstones are never compacted.
- **The sync's "put back a missing file" rule** (FolderWork) learns the new removal reasons `note-deleted` and `removed`. Until the file merge is retired (C8), a missing file with no reason is still put back.

### 7. What stays per computer

My order, filters, view options, grouping, rows, colour, sort, hidden columns, list columns, panel widths, theme, the open tabs, analytics charts, credentials and storage approval, the device id, the sync's memory, caches, and the projection cache (rebuildable). Of the audit's flags (section 3): hide and arrangements now follow the owner, and status merges already do (#244). Charts and the actor name stay per computer; see the open questions.

### 8. Migration

![Five steps from merged files to replayed events, each with a switch](board-from-event-log-migration.excalidraw.svg)

How to read it: steps run top to bottom, and each is behind a switch in the project's settings. Turning a step off returns to the step above, because the files stay complete the whole time. The red box is the gate the owner opens before replay writes item files.

1. **Events beside the files (C1-C5).** Every command writes its JSON event as well as its file. The file merge still carries the state, so nothing can be lost while events are incomplete.
2. **Seed once per computer (C6).** The seed runs after a sync pass that ended Synced, so both computers seed the same merged state. It writes one `imported` event per item that has no replayable event yet (all fields, `c` = the time of its newest log line, so any real later event wins) and one `imported` for the project's config keys. #244's status seed stays, and this extends it. This computer's hidden items become `hidden` events (C7).
3. **Shadow replay (C6).** The projection is built and compared with the files. A difference is written as `projection-drift` to this computer's sync log, not to the board. What the file merge cannot carry is written for real: project settings (rows 22, 50-57), tombstones (note delete), hide and arrangements.
4. **Replay writes item files (C8),** one file kind at a time: `.openspec.yaml` header fields, then `tasks.md`, then notes and `proposal.md`. For a kind that is switched over, the sync no longer merges the file. The storage copy is ignored, and the log decides.
5. **The log is the board.** The storage carries the logs and attachments only. The files are the projection, and git commits both.

### 9. Files edited by hand or changed by a git pull

- **With their events** (a git pull of a commit that has the logs): the projection already matches, and nothing happens.
- **Without an event** (a hand edit in an editor, or a commit made outside the app): the replay sees a file that differs from the projection cache while the log's winner has not changed. It adopts the edit as events of this computer, with the current clock and `src: "file"` in the fields, per changed field. A hand edit is the latest act of the owner, so it wins. This is the same rule the app follows for outside edits today (SeeingOutsideEditsLive), now recorded.
- **A file that cannot be parsed** (bad YAML, conflict markers) is never adopted. The marker repair runs first, as today; otherwise the item shows its parse problem and replay leaves it alone.

### 10. Failure modes

| Failure | Behaviour |
|---|---|
| A corrupt or half-written line | Skipped by the reader and never rewritten; counted once in the sync report ("1 unreadable event in #wi12"). |
| An unknown kind or field from a newer version [22] | Kept in the log and passed on by the sync, skipped by the fold. Unknown fields of a known kind are ignored. The sync report says "events from a newer version: update the app". |
| An event for a target that does not exist yet (the item's folder arrives later) | Left for the next pass; the cursor does not move past it. |
| An event for a removed target | Skipped (tombstone) and reported once. |
| A clock far in the future | Accepted and flagged; it does not move this computer's clock (section 1). |
| Projection write fails (a locked file) | That target stays dirty in the cache and is retried next pass. A replay is idempotent. |
| The projection cache is lost or corrupt | Full replay from the logs. |
| A git merge conflict in a log | Rebuilt by the marker repair as a union of lines; order does not matter. |

## Chunks

Each chunk gets its own worktree and branch, a new test class with 2-4 DisplayNames written first, a two-computer test through the log (two `TestRepo`s and one folder storage, as SyncingWithConnectedStorageTests does) where the chunk carries data, and a black-box check. Regions of `WorkItems/Commands.cs` are named by method so two chunks never edit the same lines.

| Chunk | What | Owns (files / regions) | Depends on | New test class (DisplayNames) | Black-box check |
|---|---|---|---|---|---|
| C1 | Envelope, clock, reader, upcast | new `WorkItems/Infrastructure/BoardEvent.cs`, `Hlc.cs`; `EventLog.cs` (append with clock under the lock, `say` in Parse); `StatusLog.cs` (upcast only) | none | `WritingBoardEventsTests`: "Every event gets an id and a clock newer than the log's last"; "Two writers at once never write an older clock"; "A worklog shows the human line of a JSON event"; "An unknown kind and a corrupt line are kept and skipped" | `board_log` over MCP while the app edits the same item: `board_get` shows both lines, with increasing clocks |
| C2 | The pure fold | new `WorkItems/Projection/` (`Fold.cs`, `ItemState.cs`, `ProjectState.cs`, `Rules.cs`) | C1 | `FoldingEventsIntoTheBoardTests`: "The same events in any order give the same item"; "Different fields edited on two computers both survive"; "A tombstone beats a later edit"; "Subtasks keep their order by anchor when added on both computers" | none (pure); covered by C6 |
| C3 | Item commands emit field events | `Commands.cs`: SetTitle ... SetStatus (103-278), MoveFeature (280-292), SetDescription ... Create (353-478), ResolveDuplicateIds ... Merge (491-737), StampAgent, SetDeltaSpec (1030-1043); `WorkItemsApi.cs` hide (≈317) | C1 | `EveryItemChangeIsAnEventTests`: "Each item action writes one replayable event"; "Subtask text edit and merge dependents are no longer silent"; "An agent's hide writes hidden with its reason" | In the hidden app, edit a title, tick a subtask, hide an item; the worklog shows each with who and when |
| C4 | Notes emit events | `Notes/Commands.cs`, `Notes/Conversions.cs`, `Notes/Writing.cs` | C1 | `NotesAreEventsTests`: "Adding, editing and resolving a note writes events"; "A deleted note writes note-deleted"; "A converted note keeps one id across both sides" | `board_note` over MCP, then edit the note in the app; both show in the worklog |
| C5 | Project settings emit events | `Features/Commands.cs`; `Commands.cs`: RewritePaths (33-51), DeleteFeature, RenameFeature (302-351), AddLane ... EditLanes (782-829); `SettingsStore.cs` plansDir/attachmentsDir setters (344-415); `BoardStorage.cs` address write (≈227, 372) | C1 | `ProjectSettingsAreEventsTests`: "Adding a feature and a lane writes project events"; "Moving the plans folder writes plans-dir-set and plan-moved per link"; "A storage address is written as a proposal, never as approved" | Settings: add a feature and change the plans folder in the hidden app; `openspec/changes/events.log` has both lines |
| C6 | Replay into files, seed, adoption, sync wiring | new `WorkItems/Projection/Replay.cs`, `Seed.cs`, `Adopt.cs`; `WorkItemsApi.cs` (new methods at the end); `BoardSyncService.cs` status region (663-710) and the calls at 637 and 652; `FolderWork.cs` removal reasons (425-451) | C2, C3, C4, C5 | `ReplayingTheBoardOnTheOtherComputerTests`: "A feature, a lane and a deleted note made on A are on B after both sync"; "A title on A and a status on B both survive on both"; "A hand edit without an event is adopted as one"; "Seeding twice writes nothing the second time" | Two hidden apps on two demo repos, one folder storage: add a feature and delete a note on A, sync both; B's screenshots show them |
| C7 | Hide and arrangements follow the owner (UI) | `BoardPage.razor.cs` hide (≈1274-1279), `WorkItemPage.razor` restore (35-39), `SettingsStore.cs` HiddenItems and Arrangements (231-313) | C1 (C6 for its two-computer test) | `HidingAndArrangementsFollowTheOwnerTests`: "The board's delete writes hidden and hides it on the other computer"; "Restore on B shows it again on A"; "A saved arrangement on A is listed on B" | CDP on two hidden apps, light and dark: delete a card on A, sync, the card is gone on B; Restore on B, sync, it is back on A |
| C8 | Retire the file merge per file kind | `BoardSync/Merge/FileMerge.cs`, `YamlMerge.cs`, `TasksMerge.cs`, `NoteMerge.cs`; `BoardSync/Sync/SyncPlanner.cs`; `BoardSync/PublicDTOs/SyncOptions.cs` (a `Projected` set); `BoardSyncService.cs` options line (641-642) | C6, plus the owner's gate | `LettingTheLogDecideTests`: "A projected file is rebuilt from the log, not merged"; "A storage copy without events changes nothing"; "Turning the switch off goes back to the file merge" | Two hidden apps: edit the same item's title on both offline, sync; both show the later title, and the earlier one is kept as a sync-conflict note |

**Order.** C1 first, alone. Then C2, C3, C4 and C5 in parallel (disjoint files and regions), and C7's single-computer part with them. Then C6. Then C7's two-computer test. C8 comes last, after the gate in the migration diagram.

## Test plan

Each chunk agent runs only the named classes. The full suite runs once, at the end, through the merge agent.

| Chunk | Run |
|---|---|
| C1 | `WritingBoardEventsTests`, `UsingTheWorklogTests`, `KeepingProjectStatusesTests`, `RenamingAStatusTests`, `MergingBoardFilesTests`, `WritingTheBoardConcurrentlyTests` |
| C2 | `FoldingEventsIntoTheBoardTests` |
| C3 | `EveryItemChangeIsAnEventTests`, `EditingWorkItemsTests`, `KeepingEveryChangeTests`, `HidingWorkItemsTests`, `RepairingDuplicateIdsTests`, `UsingTheBoardOverMcpTests` |
| C4 | `NotesAreEventsTests`, `KeepingNotesTests`, `NavigatingFromBugsToTheirNotesTests`, `MovingAttachmentsTests` |
| C5 | `ProjectSettingsAreEventsTests`, `BrowsingFeaturesTests`, `ReadingProjectSettingsFromConfigTests`, `FollowingMovedFoldersTests`, `CheckingTheStorageProjectTests` |
| C6 | `ReplayingTheBoardOnTheOtherComputerTests`, `SyncingWithConnectedStorageTests`, `KeepingProjectStatusesTests`, `KeepingWhatSyncDeletesTests`, `SyncingTheBoardTests`, `SeeingOutsideEditsLiveTests` |
| C7 | `HidingAndArrangementsFollowTheOwnerTests`, `HidingInTheAppTests`, `SavingNamedArrangementsTests`, `KeepingMyArrangementsTests` |
| C8 | `LettingTheLogDecideTests`, `SyncingTheBoardTests`, `SyncingBesideGitTests`, `MergingBoardFilesTests`, `RepairingMergeMarkersTests`, `ResolvingGitMergeConflictsTests` |
| End | One regression run by the merge agent: `dotnet test TaskManager.Tests --filter "Category!=OpenSpecCli"`. After it, an exploratory CDP pass on two hidden apps over realistic data (mixed statuses, notes, hidden items). |

## Open questions for the owner

1. **Concurrent edits of long text** (description, note body, spec): the last writer wins and the other text is kept as a sync-conflict note, or the two are merged line by line (the current 3-way merge)? **Recommended:** last writer wins with the loser kept. It is simple, nothing is lost, and concurrent edits of one description are rare with one owner.
2. **A file changed by hand or by a git pull with no event:** adopt it as a new event from this computer, or reject it and restore the file from the log? **Recommended:** adopt it. The owner and git are trusted writers, and rejecting would undo the owner's own edit.
3. **When to switch replay on for item files (step 4):** automatically after the shadow replay reports no drift, or by the owner's switch? **Recommended:** the owner flips it per project after two weeks with no drift reported on any computer. Analytics charts and the actor name stay per computer unless the owner says otherwise.

## Files

- This plan, [board-from-event-log-research-2026-12-01.md](board-from-event-log-research-2026-12-01.md), `board-from-event-log.excalidraw(.svg)`, `board-from-event-log-migration.excalidraw(.svg)`.
- Earlier work: [statuses-sync-between-computers-2026-12-01.md](statuses-sync-between-computers-2026-12-01.md) (#244), [event-log-audit-2026-12-01.md](event-log-audit-2026-12-01.md) (#245), [git-event-log-sync-research-2026-11-26.md](git-event-log-sync-research-2026-11-26.md).
