# Statuses sync between computers (#wi244)

Owner, 2026-12-01: added the status Research to variable-stiffness on another computer, synced both computers; this laptop still says there is no Research. Direction after the first plan: "Rename is an EVENT. why aren't you using event log for syncing", and "same with creating new status or merge".

## Cause

The board sync (`BoardSyncService` -> `BoardSyncApi.Sync`) syncs the files under `openspec/changes` (and the attachments folder). The status list is `x-rtm.statuses` in `openspec/config.yaml`, outside that folder, so it is never sent to or taken from the storage; git had nothing newer either (local branch equals origin). An item whose status this computer lacks reads as Backlog (`Queries.Present`). The status merges (columns shown as one) were worse: they live in the user's own settings file, never in any repository.

The storage of variable-stiffness is S3 (Cloudflare R2, bucket `repo-tasks`, prefix `var-density`): not a local folder and it needs the secret key, so it was not opened. The old version never uploaded a list, so the other computer's Research is in the storage only inside an item whose status is Research, if there is one.

![Before: nothing about statuses crosses; after: status events in events.log, replayed on the other computer](statuses-sync-between-computers.excalidraw.svg)

How to read it: the top row is the cause (the list is outside what the sync carries); the bottom is the fix (every status edit is an event in a log the sync already carries, and each computer replays the other's events once).

## Fix: status edits are events

- **Where.** One project-level log, the `events.log` at the top of the project's changes folder, in the same line format as the items' logs (`time | who | kind | text`). The engine already merges any `events.log` as a union of lines (each once, ordered by time), keeps git's union rule and conflict repair, and the idle check sees it because the manifest moves. No engine change was needed.
- **What.** `status-added` (name, after which status), `status-renamed` (old, new), `status-removed`, `status-moved` (name, after which status), `status-merged` (merged name, the columns folded, the statuses it stands for), `status-unmerged`. The text is a small JSON object with an event id: this computer's six-digit origin (hash of machine name and repository path) and ten random hex digits.
- **Writing.** `WorkItemsApi.AddStatus`, `RenameStatus` (the one "All projects" in #wi242 calls per project), `RemoveStatus`, `MoveStatus` append their event after the config write succeeded. The board page's Merge, Merge with Completed and Unmerge append `merged` / `unmerged` to the log of every open project that has one of the statuses (one id, same in each).
- **Replaying.** After the items of a sync pass arrive, each foreign event (id not starting with this computer's origin) that this computer has not applied yet is replayed in time order on the list: an added status already there stays; a rename takes the work items along as it does when made here (or moves them into the new name when it exists); a removed status's open items go to the first status; a move puts the status after the one it followed (a status that is gone here leaves it where it is). Applied ids are remembered in the computer's own data folder (`status-events.json`), so an event applies once and a status removed here later is not brought back by the old "added" line. A replay is safe to repeat.
- **Merges** are derived, not mutated: `WorkItemsApi.StatusMergesOf` folds the merge/unmerge events (and status renames) of every open project's log in time order, an id seen twice counting once. The board page uses that result for its columns. Merges an older version kept in the user's settings (`BoardOptions.Merges`) are written to the logs once (`MergesInLogs` marks it done), then the settings copy only caches what the logs said.
- **Before the log existed.** The first pass after the update on a computer that has a list of its own and wrote no event yet writes the list's difference from the built-in list as events (added / removed), before the engine runs so they go up in the same pass. That is how Research added on a computer that has not had the fix before still reaches the others, once the fix is on both.

Never clobbers: local-only additions are events of their own and go up; the replay only adds, renames, removes and moves what other computers' events say.

## Tests (first, in SyncingWithConnectedStorageTests; two computers, one folder storage)

- Every status edit is an event: add, rename, move, remove, each with its own id.
- A status added on A is on B after both sync, and in B's config.yaml.
- A renames Planned to Planning while B adds Review: both end with both; the work item follows the rename on both.
- Adds meet on both computers, and a removal on A removes it on B with B's item moved to Backlog.
- An item in a status the other computer added arrives in that status, not in Backlog.
- An event seen again applies once (a status B removed after applying A's add stays removed).
- A list set before the log existed is written as events once and reaches the other computer.
- An idle computer sees another one's status event with no other change.
- A merge made on A is shown merged on B; unmerging on B reaches A.

## What the owner does after installing the fix

Install on both computers, open the project and let it sync once on each (the first pass on a computer writes its pre-log statuses as events; the other computer replays them on its next pass). Research added on the other computer before it has the fix is only in the storage as an item's status, so it needs the fix on that computer too (it then writes it as an event); without that, add it again.

## Limits

- A rename made before this version cannot be told from a remove plus an add; the first sync after the update sends the net difference from the built-in list.
- Two computers that rename one status to two different names: the first event replayed wins here; the other finds its old name gone and does nothing (the items still carry the name the sender gave them).
- `lanes` and `features` in config.yaml are not part of this.
