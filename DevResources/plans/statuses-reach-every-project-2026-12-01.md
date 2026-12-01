# Statuses reach every open project (#wi242)

Owner, 2026-12-01: renamed Planned to Planning "for every open project"; ak-logger and variable-stiffness kept Planned.

## Cause

Statuses are per project: each project's own `openspec/config.yaml` (`x-rtm.statuses`) holds its list (#wi171, decision note n423). "Rename status…" (#wi229) changes **one** project only: from a project's own column it renames that project; from the shared header row of several projects it asks which one (#wi229 scenario "only that project's status is renamed"). Only "+ status" had an "All projects" choice (#wi171 add-status chunk). The app never reaches into a project you did not pick, so the other projects' lists kept Planned.

It is not a sync problem: the sync code (BoardSync) only moves files between machines, it never copies one project's config to another. Checked read-only: the other candidate causes do not apply (no branch or pull brought the old config back; no write was skipped for a project that was loading).

State today (read-only look): ak-logger and variable-stiffness already list `Planning` in their uncommitted `openspec/config.yaml` (statuses `[Backlog, In Progress, Blocked, In Review, Planning, Completed]`), so someone has already edited them by hand. Items there whose file says `status: Planned` show as Backlog until moved (a status outside the project's list reads as Backlog); the app's rename would have moved them.

![Before: one project renamed; after: All projects renames in every project that has the status](statuses-reach-every-project.excalidraw.svg)

How to read it: top is what happened (one arrow, two projects left behind); bottom is the fix (the rename dialog's new "All projects" choice reaches every project that has the status).

## Fix (smallest UI)

`BoardPage.RenameStatus` (Rename status… in a board column, list group or calendar group):

- Shared header row, several projects have the status: the project choice now ends with **All projects**.
- A project's own column (swimlanes), other open projects have the same status: a choice appears first, that project or **All projects**. With no other project having it nothing is asked, as before.
- All projects: for each project that has the status (a project's own custom status, not Backlog / In Progress / Completed, not a merged column) `WorkItemsApi.RenameStatus` runs inside that project: its items and its list take the new name, lanes follow. A project that already has the new name is refused and named in a toast; the others are still renamed.
- The board's saved hidden / merged / ordered columns follow only when no open project still has the old name (as before).

No change to `WorkItemsApi.RenameStatus`, the file format or sync.

## Tests

`RenamingAStatusTests` (3 new, all bUnit against two temp repos):

- "Rename status… on the shared header offers All projects, and every open project that has the status takes the new name with its items"
- "Rename status… in one project's own column offers All projects too, and picking the project leaves the other projects' lists alone"
- "Rename status… in one project's own column, with All projects picked, renames it in every open project that has it, whatever their other statuses"

Run with the existing `RenamingAStatusTests`, `KeepingProjectStatusesTests` and the status tests of `UsingTheBoardTests` (Delete / Add status): Passed 29, Failed 0.

## Not done

- No OpenSpec change, board note or delta spec (the task forbade editing `openspec/` in this tree): #wi229's scenario "Several projects have the status" should be modified to offer All projects; #wi242 needs its change-log note and linked tests.
- Delete status… still asks for one project at a time (a delete moves items, so no bulk option was added).
- Not verified in the real app over CDP (UI change; bUnit only).
