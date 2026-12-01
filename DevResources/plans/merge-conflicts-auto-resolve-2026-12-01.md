# Merge conflicts in board files are resolved by the app (bug #241)

Owner, 2026-12-01: a merge started in VS Code (remote `artyom` into local `artyom`, variable-stiffness) listed 5 conflicted board files: both-modified `REPO-TASKS.md` and a `.openspec.yaml`, a plan file added by both, a `.openspec.yaml` and a `proposal.md` modified on one side and deleted on the other. "The app is supposed to auto resolve this."

![before and after](merge-conflicts-auto-resolve.excalidraw.svg)

Left: why nothing happened. Right: what the app does now.

## Cause

The earlier repair (#wi168, `MarkerRepairer`, called from `BoardSyncService.RepairMarkers`) is narrower than the merge states git produces:

1. **It only runs inside a board-storage sync pass.** `RepairMarkers` is called from `RunOnce`, which exists only for a project with a connected storage (`Configure` creates a link only when `config.yaml` names one). variable-stiffness has none, so the repair never ran there at all.
2. **It only looks at files with conflict markers** (`GitGuard.ConflictedFiles`). A file modified on one side and deleted on the other has no markers; git just lists it as unmerged and leaves the edited file.
3. **It only covers `openspec/changes/**` and four kinds of file** (`.openspec.yaml`, `tasks.md`, notes, `events.log`). `proposal.md`, `openspec/REPO-TASKS.md` and plan files under `DevResources/plans` were never in scope.
4. **It never stages.** Even a repaired file stays "unmerged" for git until the user runs `git add`.
5. Nothing reacted to the merge starting: the pass runs on a quiet wait after a board file changes, not on git's index changing.

## Fix

`TaskManager/BackgroundJobs/MergeResolver.cs`, run from `Workspace.ResolveMerge` when a project opens (and in the load's git step) and on every `GitHistoryApi.Changed` (git's index or HEAD moved). It needs no storage. It costs one file check while no merge is open.

- `GitHistoryApi.UnmergedFiles()` (new, `GitHistory/UnmergedReader.cs`): only while `MERGE_HEAD` exists with one parent; `git ls-files -u -z`, and for each path the blobs of stages 1, 2, 3 (base, ours, theirs; null where a side has no file) and whether the merged-in commit is newer.
- `GitHistoryApi.Stage(paths)` (new): `git add -- paths`. The app never commits; the user finishes the merge.
- Rules, per unmerged file under `openspec/` or the plans folder with a text extension (`.md .yaml .yml .log .json .excalidraw .svg .txt`):

| Kind | Rule |
|---|---|
| both modified or added by both, `.openspec.yaml`, `tasks.md`, note, `events.log` | the board's own field-wise merge (`BoardSyncApi.RepairMarkers`): lists combine, a field both changed goes to the newer commit; each loss is logged on the work item as a sync-conflict event; a result that is not valid yaml is left to the user |
| both modified or added by both, any other `.md`, plan files | line merge (`BoardSyncApi.Merge`, `Diff3`), the newer commit wins what both changed; added by both with different text means the newer file wins whole |
| `openspec/REPO-TASKS.md` when both sides are the app's own guide | rewritten from the app's text (`AgentGuide.Text`); a user's file under that name is merged like any `.md` |
| modified on one side, deleted on the other | kept as edited (git leaves the edited file in the folder); nothing is lost, the user can delete it |
| any other file, binary files, octopus merges, rebase / cherry-pick / revert in progress | untouched |

- A toast names what was resolved and staged, and says how many files are still the user's.
- `GitCli.Run` now decodes git's output as UTF-8 (it used the system code page), so file text read with `git show :N:path` and written back keeps its non-ASCII characters.

Known limit: when the other side deleted a whole change folder (archived) and one side edited only some of its files, only those files come back, in the old folder. The user still sees the item in two places and can delete the stub.

## Tests

`TaskManager.Tests/ResolvingGitMergeConflictsTests.cs`, real git in a temp repository, fixed commit dates, no storage connected. The class was written first and did not compile until `MergeResolver` existed.

- A work item's yaml both branches changed is merged field by field with the newer commit winning, staged, and the loss is logged on the item
- A plan file both branches added, and one both branches edited, is merged with the newer side winning and staged
- A file one branch deleted and the other edited is kept as edited and staged
- REPO-TASKS.md is written again from the app's own text, and a file outside the board stays for the user; nothing is committed
- Opening the project in the app resolves a merge already in progress, and a merge that starts while it is open is resolved when git's files change

Also run, as the classes of the files changed: `RepairingMergeMarkersTests`, `GuidingAgentsTests`, `NoticingGitChangesTests`, `ReadingGitHistoryTests`, `SwitchingProjectsTests`, `SyncingBesideGitTests`.

## Not done

UI check in the real app (toast text) over CDP: left to the supervisor.
