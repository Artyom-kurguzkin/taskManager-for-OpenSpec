# Audit #245: every change that must reach the other computer as an event

Date: 2026-12-01. Read-only research of the main tree; no source, test or openspec file was changed. Statuses and status merges are #244 (not repeated here; #244's design was read only from its feed, not from its worktree).

## 1. How events work today

**Written and read.** Each work item has `events.log` in its change folder: one line per event, `yyyy-MM-ddTHH:mm:sszzz | who | kind | text`, append-only, newlines escaped (EventLog.cs:9-14, :28-37). Commands write a line after the file change succeeded (`Log`, Commands.cs:83-86; `LogEvent`, :151-156), the board tools write them (`board_log`, BoardTools.Write.cs:234-259, kinds `started|found|decision|tests-red|tests-green|verified|blocked|done`), and the sync writes `sync`, `sync-conflict` and `renumbered` lines. The log is an audit trail: the worklog, the analytics (`StatusAt`, WorkItemsApi.cs:~280) and the "changed" filter read it. Nothing writes state from it.

**Carried and replayed.** The board sync walks only `openspec/changes` (SyncOptions root, BoardSyncService.cs:640) and the attachments folder (:786-796). It carries the item's *files*: `.openspec.yaml`, `tasks.md`, notes and `proposal.md` are merged field by field against the last-synced copy (FileMerge.cs:49-52, YamlMerge.cs:5-9), and `events.log` is the union of both sides' lines (EventLogMerge.cs:5-21). So an item edit arrives because the *file* is merged, and its event line arrives beside it. **No event is replayed.** The only things the sync reads from the logs are removal reasons: `renumbered`, `converted`, `spec-removed`, `spec-moved` (FolderWork.cs:442-447), `merged-from` (FolderPass.cs:94) and `attachment-removed` (BoardSyncService.cs:745-760); without such a line a missing file is put back (FolderWork.cs:425-451). Everything outside `openspec/changes` (config.yaml, `openspec/specs/**`) and this computer's `settings.json` is not carried by the board sync at all.

![Four kinds of change and where each chain breaks between the two computers](event-log-audit.excalidraw.svg)

How to read it: each row is one kind of change, left to right: what the user does, where it is written, whether an event line is written, what the sync does with it, what the other computer gets. Green is a working chain, red breaks it, yellow arrives without a replayable event or by choice.

## 2. The table: every action that changes shared state

"Event today": the kind written, `no`, or `partial`. "Carried": `yes` = the state reaches the other computer through the sync (by file merge, not replay); `no`; `partial`. Rows are numbered for the report. "Event it should write" gives kind and fields in the existing line format (`kind | text`); events of the project level go to the project log #244 introduces.

| # | Area | Action (user words) | Writes today | Event today | Carried | Event it should write | Notes |
|---|---|---|---|---|---|---|---|
| 1 | Item | Create a work item (+) | new folder: yaml, proposal.md, tasks.md (Commands.cs:444-478) | `created` | yes | has it | |
| 2 | Item | Agent creates an item (board_create) | same, plus tasks.md straight (NewItems.cs:72) | `created`, `subtask-added` per step | yes | has it | |
| 3 | Item | Delete (hide) an item on the board | this computer's settings.json `HiddenItems` (SettingsStore.cs:308-313, BoardPage.razor.cs:1274-1279) | no | no | `hidden` / `shown` (owner decides: shared or per computer) | UI says "a view choice, never written into the repository"; the other computer still shows it |
| 4 | Item | Agent hides an item / cancel, duplicate, superseded | yaml `hidden: true` (WorkItemsApi.cs:317) | `resolution` only for a resolution; plain `hidden` no | yes | `hidden` / `shown` with the reason | two meanings of "hidden" exist (rows 3 and 4) |
| 5 | Item | Restore (show again) | UI: settings.json (WorkItemPage.razor:39); agent: yaml (:35, WorkItemsApi.cs:318) | no | UI no / agent yes | `shown` | |
| 6 | Item | Archive (Completed) | CLI moves folder to changes/archive (Commands.cs:203-233) | `status`, `archived` (from -> to) | yes (folder move followed, FolderPass.cs:66-98) | has it | un-archive is refused (Commands.cs:193) |
| 7 | Item | Merge items | new folder, sources deleted, notes moved (Commands.cs:632-697) | `merged-from` per source, sources' lines copied with `from #wiN` | yes | has it | items that waited on a source get `dependsOn` rewritten silently (:693-694): needs `dependency-removed`/`dependency-added` on them |
| 8 | Item | Split subtasks into a new item / a dependency | new folder + tasks.md edits (Commands.cs:548-579) | `subtask-moved`, `made-from-subtask`, `dependency-added`, `status` | yes | has it | |
| 9 | Item | Rename the title | yaml `title` (Commands.cs:103) | `title` old -> new | yes | has it | |
| 10 | Item | Edit the description | proposal.md (Commands.cs:353-361) | `description-edited` (text "proposal.md", no content) | yes (line merge of the file) | has it; add `chars=+/-` | content only travels as a file |
| 11 | Item | Change status (drag, menu) | yaml `status`, `moved`, `started` (Commands.cs:189-201) | `status` old -> new | yes | has it | the list of statuses is #244 |
| 12 | Item | Priority | yaml (Commands.cs:106) | `priority` | yes | has it | |
| 13 | Item | Label, incl. one typed by hand | yaml `label` (Commands.cs:109); typed labels exist only as item values (BoardModel.cs:305) | `label` | yes | has it | no label list exists, so nothing else to sync |
| 14 | Item | Start / due dates (card, roadmap) | yaml (Commands.cs:113-127) | `dates` range before -> after | yes | has it | |
| 15 | Item | Contributors | yaml (Commands.cs:135) | `contributor-added/removed` | yes | has it | |
| 16 | Item | Move to a feature | yaml `features`, `unlinkedFeatures` (Commands.cs:280-292) | `feature` old -> new | yes | has it | |
| 17 | Item | Depends on / stops depending on | yaml `dependsOn` (Commands.cs:582-606) | `dependency-added/removed`, `status` when it blocks | yes | has it | |
| 18 | Item | Link / unlink the plan | yaml `plan` (Commands.cs:143) | `plan-linked/unlinked` | yes (link only) | has it | the plan file itself is a repository file: git only, not the sync |
| 19 | Item | Link documents | yaml `docs` (Commands.cs:177) | `doc-linked/unlinked` | yes (link only) | has it | the document: git only |
| 20 | Item | Link tests | yaml `tests` (Commands.cs:166) | `test-linked/unlinked` | yes | has it | |
| 21 | Item | Link commits | yaml `commits` (Commands.cs:158) | `commit-linked/unlinked` | yes | has it | |
| 22 | Item | Put an item in a column's subgroup (lane) | yaml `lanes`; the lane list is config.yaml `lanes` (Commands.cs:782-812) | no | partial: item yes, list no | `lane-added/removed column=,lane=` (project log), `lane-set column=,lane=` (item) | an item can point at a lane the other computer lacks |
| 23 | Item | "Mark reviewed" / agent stamp | yaml `reviewedAt`, `agentBy`, `agentAt` (Commands.cs:378, :927) | no | yes | `reviewed` (low value) | review state is shared by the file; flag for the owner |
| 24 | Item | Duplicate id repaired after a merge | yaml id, text references (Commands.cs:491-518) | `renumbered` | yes | has it | the sync reads it |
| 25 | Subtask | Add | tasks.md (Commands.cs:389) | `subtask-added` | yes | has it | |
| 26 | Subtask | Edit the text | tasks.md (Commands.cs:371) | **no** | yes | `subtask-edited number, old -> new` | the worklog never shows it |
| 27 | Subtask | Tick / untick | tasks.md (Commands.cs:363) | `subtask-done/reopened` | yes | has it | |
| 28 | Subtask | Remove | tasks.md (Commands.cs:398) | `subtask-removed` | yes | has it | the sync does not read it as a removal reason (tasks.md is merged by its own rule) |
| 29 | Subtask | Reorder / regroup | no action exists in the UI or the tools (only merge and notes make groups) | n/a | n/a | `subtask-moved` when one is added | nothing to sync today |
| 30 | Subtask | Clear the agent mark | tasks.md (Commands.cs:374) | no | yes | none needed | cosmetic |
| 31 | Subtask | Subtask to note / note to subtask | tasks.md + note (Conversions.cs:104-116) | `converted` | yes | has it | the sync reads it (note renumber/convert) |
| 32 | Note | Add a note (UI, board_note) | notes/n<id>.md (Notes/Commands.cs:14-24, Writing.cs:33) | **no** | yes | `note-added n<id> kind= title=` | the sync still carries the file |
| 33 | Note | Edit its text or title | note file (Notes/Commands.cs:26, :47, :208) | **no** | yes | `note-edited n<id>` | |
| 34 | Note | Delete a note | file removed (Conversions.cs:23); no UI or tool calls it today | **no** | **no**: a missing file with no explaining line is put back (FolderWork.cs:425-451, :467-476) | `note-deleted n<id>` (and the sync reads it like `spec-removed`) | latent: becomes a bug the day a Delete button is added |
| 35 | Note | Turn a note into a decision / bug / note | frontmatter `kind` (Notes/Commands.cs:182) | `converted` | yes | has it | |
| 36 | Note | Record a decision | a note with kind decision, or `board_log decision` | `decision` (board_log); none for the note path | yes | `note-added kind=decision` | |
| 37 | Note | Bug resolved / reopened | frontmatter `resolvedAt` (Notes/Commands.cs:195) | **no** | yes | `bug-resolved` / `bug-reopened n<id>` | |
| 38 | Note | Add a link, link commits, mark reviewed | frontmatter (Notes/Commands.cs:122, :135, :305) | no | yes | `note-edited n<id>` covers them | |
| 39 | Note | Attach a file or a link | note frontmatter + file under the attachments folder (Notes/Commands.cs:171, :254, :289) | `attachment-added` | yes (bytes by the attachments sync) | has it | |
| 40 | Note | Remove an attachment | frontmatter, file deleted (Notes/Commands.cs:262-276) | `attachment-removed` | yes (read by the sync, BoardSyncService.cs:745) | has it | |
| 41 | Note | Cancel / duplicate / superseded | hides the item + a decision note (Writing.cs:75-79) | `resolution` | yes | has it | |
| 42 | Note | Agent progress line (board_log) | events.log only | the kind given | yes | has it | the only action that is only an event |
| 43 | Order | Manual order of cards and rows ("my order") | settings.json `Boards[..].Order` (BoardModel.cs:28, SettingsStore.cs:268-290) | no | no | `order-moved item:<id> before=item:<id> column=` (project log) if the owner wants it shared | owner decision: "my" suggests per person |
| 44 | Status | Add a status | config.yaml x-rtm.statuses (Commands.cs:830-843) | no | no | #244 | |
| 45 | Status | Rename a status | every item's yaml `status` + `lanes`, then the list (Commands.cs:877-914); no `Log` call | no (items moved with no `status` line) | no for the list; items yes (silent) | #244 (`status-renamed from,to` + per-item `status` lines) | the other computer sees the new name on the items but not in its list |
| 46 | Status | Delete a status | items moved with `SetStatus`, then the list (Commands.cs:861-871) | `partial`: `status` per item | list no | #244 | |
| 47 | Status | Reorder statuses | config.yaml (Commands.cs:917-925) | no | no | #244 | |
| 48 | Status | Merge statuses (one column across projects) | settings.json `BoardOptions.Merges` (BoardModel.cs:37, "never written into a project") | no | no | #244 decides | a view setting by design today |
| 49 | Status | Unmerge | same | no | no | #244 | |
| 50 | Feature | Add a feature | config.yaml x-rtm.features (Features/Commands.cs:9-22, DeclaredFeatures.cs:52) | no | no | `feature-added path=` (project log) | items that name it arrive pointing at a feature the other computer lacks |
| 51 | Feature | Rename a feature | spec folder moved in `openspec/specs`, config.yaml, each item's delta folder and `features` (Commands.cs:332-351, Features/Commands.cs:38-57) | `partial`: `spec-moved` per item delta folder only | partial (item folders yes; main spec and list no) | `feature-renamed from=,to=` (project log) | item link rewrites at :348 are silent |
| 52 | Feature | Delete a feature | spec folder deleted, config.yaml, items' deltas and links (Commands.cs:302-329) | `partial`: `spec-removed` per delta spec | partial | `feature-removed path=` (project log) | item unlinking at :313-314 is silent |
| 53 | Feature | Edit an item's delta spec text | `specs/<cap>/spec.md` in the change (Commands.cs:930-940) | no (only the removal, :325) | yes | `spec-edited cap=` | |
| 54 | Setting | Plans folder (settings, "Move plans") | config.yaml `plansDir`; links rewritten (SettingsStore.cs:359-367, Commands.cs:33-46 "Silent: no event") | no | no (git only) | `plans-dir-set from=,to=` (project log) + `plan-moved` per rewritten link | the owner's brief said REPO-TASKS.md: the code keeps it in config.yaml; REPO-TASKS.md only repeats it for agents (AgentGuide.cs:57) |
| 55 | Setting | Attachments folder | config.yaml `attachmentsDir` (SettingsStore.cs:407-415) | no | no (git only; a pulled change is followed, BoardSyncService.cs:821) | `attachments-dir-set from=,to=` | |
| 56 | Setting | Board storage address (provider, endpoint, bucket, path) | config.yaml `boardStorage` (BoardStorage.cs:227, :372) | no | no (git only) | `storage-address-set` as a proposal the other computer must allow | keys, secrets and approval stay per computer (BoardStorage.cs:13, :220); that must not change |
| 57 | Setting | Test-result file globs | config.yaml `testResults` (LinkedTestRuns/Queries.cs:25); hand edit, no UI | no | no | none needed until a UI exists | |
| 58 | Setting | Agent guide file | openspec/REPO-TASKS.md rewritten by the app (AgentGuide.cs:57) | no | no (git only) | none: derived from 54 and 55 | |
| 59 | Item | Agent or sync repair of conflict markers | yaml / tasks / notes / events rebuilt (BoardSyncService.cs:664-715) | `sync-conflict` | yes | has it | |
| 60 | Order | Reordering columns of the list (grid) | settings.json `ListSettings` (BoardModel.cs:29) | no | no | none | per computer by design, see section 3 |

**Counts.** 60 rows, 59 actions audited (row 29, reordering subtasks, is not an action today). An event line is written today for 30 of the 59, for part of the change in 4 more (rows 4, 46, 51, 52), and for 25 none. The state reaches the other computer through the sync (by file merge) for 39, partly for 6 (rows 5, 22, 45, 46, 51, 52) and not at all for 14 (rows 3, 34, 43, 44, 47-50, 54-58, 60). **0 are replayed**: the sync merges files and never applies events.

## 3. What stays per computer on purpose

All in settings.json (`AppSettings`, SettingsStore.cs:7-24; "Host-only, never repository data, never synced", :35-37).

- Theme, name (actor), editor, keyboard hints, logs folder, settings file location, panel widths: personal and machine specific.
- Open project tabs, their order, last repository, hidden projects, collapsed projects, open menu sections: window state.
- Board and list view: view, grouping, rows, colour, sort, compact, show empty, hidden columns, period/who/commit/changed filters, category filter, list grid settings, analytics charts (BoardModel.cs:13-39): a view of the data, not the data.
- Credentials, approval of a storage, device id, sync memory (last-synced copy, stat cache): a secret or a cache (BoardStorage.cs:220).
- Caches (items, notes, rendered): derived.

**Flag: the owner might expect these to follow them.**
1. Hidden items (row 3): called "delete" on the board, but only this computer forgets the item.
2. "My order" (row 43): a hand arrangement of cards and rows.
3. Saved arrangements (SettingsStore.cs:231-266): named snapshots of a whole board view, per computer.
4. Status merges across projects (row 48): #244 decides.
5. Analytics charts the owner built (BoardOptions.Charts).
6. Name used as the actor: the other computer writes the same person as another `who` unless set the same.

## 4. Gaps ranked by harm, and the follow-up items

Rank 1 is data the other computer never sees, 2 data shown wrong or traceless, 3 cosmetic.

1. **Project settings never reach the other computer** (rows 22, 50-56): features, lanes, plans and attachments folders, storage address. Items arrive naming a feature or lane the list lacks. (Statuses: #244.)
2. **Hide/delete is a local setting** (rows 3-5): the item is deleted here and alive there; two meanings of hidden.
3. **A deleted note would be put back, and notes leave no trace** (rows 32-34, 37): the sync cannot tell a deletion from a missing file; adds, edits and bug resolution are invisible in the worklog.
4. **Silent edits** (rows 26, 30, 45 items, 7 dependents, 51-52 link rewrites, 54 rewrites, 53): the file changes, no line says who or when, nothing for a later replay.
5. **My order and saved arrangements stay on one computer** (rows 43, 60 and section 3): data the owner arranged by hand is lost on the other computer.
6. **Events are not replayed at all**: the owner's rule ("replayed in order, never a copied snapshot") is met by none of the 59 actions. Item state is a merged file. This is a design decision, not a bug (see the end).

Proposed work items (after #244, which is first):

| # | Title | Events it adds | One-line test (two computers, through the log) |
|---|---|---|---|
| F2 | Features, lanes and folders travel as events | `feature-added/renamed/removed`, `lane-added/removed`, `lane-set`, `plans-dir-set`, `attachments-dir-set`, `storage-address-set` (a proposal the other computer must allow) in the project log #244 builds | On A add a feature, a lane, change the plans folder; sync both; B lists the feature and lane and reads the new folder, and the storage address shows as a proposal, never as allowed. |
| F3 | Notes are events: add, edit, delete, bug resolved | `note-added`, `note-edited`, `note-deleted`, `bug-resolved/reopened`, `subtask-edited`, `spec-edited`; the sync reads `note-deleted` as a removal reason | On A delete a note and edit a subtask text; sync; B has no note, the subtask text matches, and both worklogs show who and when; the note is not put back. |
| F4 | Delete (hide) means the same on every computer | `hidden`/`shown` item events; the owner decides whether the board's hide stays personal | On A hide an item with the board's delete; sync; B no longer shows it, and Restore on B brings it back on A. |
| F5 | My order and arrangements follow the owner | `order-moved item=,before=,column=`; an `arrangement-saved/deleted` pair if wanted | On A drag a card above another and save an arrangement; sync; B shows the same order and lists the arrangement. |
| F6 | No silent rewrites | `status` per item on a rename (with #244), `dependency-added/removed` on dependents of a merge, `plan-moved`/`doc-moved` on a folder move, `feature` link lines on a feature rename/delete, `reviewed` | Rename a feature and merge two items on A; sync; B's worklog of each touched item says what changed and why, with the same lines on both computers. |

Owner decision before F2-F6: the sync can stay as it is (files merged, events as a worklog), with these events added so every change leaves a line and project-level state is rebuilt by replay as in #244; or item state itself becomes replayed from the log. The second is a large change (every field, ordering, dedup by event id, a clock that survives clock skew; see `git-event-log-sync-research-2026-11-26.md`) and none of the follow-ups above needs it. The follow-ups should share the event id and replay order that #244 builds for the project log, so a second engine is not written.

## 5. Sources (file:line, main tree)

- Event format, append, parse, merge text: WorkItems/Infrastructure/EventLog.cs:9-14, :28-44, :64-72; BoardSync/Merge/EventLogMerge.cs:5-21.
- Commands that log or do not: WorkItems/Commands.cs:83-86 (Log), :103-127 (title, priority, label, dates), :135-186 (contributors, plan, commits, tests, docs), :189-234 (status, archive), :280-292 (feature), :302-351 (feature delete, rename; events :325, :345; silent updates :313-314, :348), :353-361, :363-412 (subtasks), :414-478 (create, event :476), :491-518 (renumber), :548-606 (split, dependencies), :611-697 (merge; events :682-683; silent :693-694), :33-46 (silent link rewrite), :782-812 (lanes), :814-925 (statuses, rename :877-914), :927-940 (agent stamp, delta spec).
- Hide/unhide in yaml: WorkItems/WorkItemsApi.cs:317-318. UI hide and restore: TaskManager/Components/Pages/Board/BoardPage.razor.cs:1274-1279; WorkItemPage.razor:35, :39; SettingsStore.cs:298-313.
- Notes: Notes/Commands.cs:14-24, :26, :47, :122, :182, :195, :208, :254, :262-276, :289, :305; Notes/Conversions.cs:23 (Delete), :49 (converted), :104, :116; Notes/Writing.cs:33, :75-79; Notes/Feed.cs:83, :100, :109 (sync-conflict).
- Features: Features/Commands.cs:9-22, :24-36, :38-57; Features/Infrastructure/DeclaredFeatures.cs:20, :52.
- Settings and per-computer state: TaskManager/AppState/SettingsStore.cs:7-24, :35-37, :105-123, :220-290, :344-367, :388-415; TaskManager/Components/Pages/Board/BoardModel.cs:13-39 (Order :28, ListSettings :29, Merges :37); TaskManager/AppState/BoardStorage.cs:13, :220, :227, :372.
- What the sync walks, carries, reads: TaskManager/BackgroundJobs/BoardSyncService.cs:628, :640-641, :664-715, :720-742, :745-760, :786-796, :821; BoardSync/Merge/FileMerge.cs:13-17, :49-52; BoardSync/Merge/YamlMerge.cs:5-9; BoardSync/Sync/FolderWork.cs:425-476; BoardSync/Sync/FolderPass.cs:66-98; BoardSync/Sync/SyncPlanner.cs:119-125.
- Tools: TaskManager/Mcp/BoardTools.Write.cs:25-55 (board_create), :57-205 (board_update steps; hidden :157), :207-227 (board_note), :230-259 (board_log, kinds); WorkItems/NewItems.cs:72.
- Event kinds the worklog groups: WorkItems/BusinessRules/ItemRules.cs:212-219.
- Intended behaviour: work items #244 (feed 2026-12-01 11:13-11:22: cause and decision "rename is an event"), #245; research: DevResources/plans/git-event-log-sync-research-2026-11-26.md.

**Not determined.** (a) How #244 will finally name its project log and event ids. (b) Whether the owner's other computer has uncommitted config.yaml edits (the R2 storage was not opened). (c) Row 34's "put back" is read from FolderWork.cs, not run; no UI calls note delete today. (d) The app was not run: nothing here was verified in the real app. (e) Row 59 and the git-conflict repair are listed for completeness; their events are written by the sync itself.
