# Proposal

## Why

Owner, 2026-12-01: added status Research to variable-stiffness on another computer, synced the project on both computers; this laptop still has no Research. Here openspec/config.yaml x-rtm.statuses is [Backlog, In Progress, Blocked, In Review, Planning, Completed] (uncommitted local edit); git has nothing newer (local artyom = origin/artyom). The board sync carries work items but not the project's status list.

## What Changes

- The board sync carries the project's status list (x-rtm.statuses in openspec/config.yaml) between computers, like the items.
- Two computers that changed the list in different ways get a merge (union in a sensible order, a rename/removal by the newer change), not one side lost.
- An item whose status arrives before its status (or the other way) is not shown as Backlog.
