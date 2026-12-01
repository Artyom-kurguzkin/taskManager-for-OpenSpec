# Proposal

## Why

Owner, 2026-12-01 (decision on #wi245): every board change is an event; the sync carries events and each computer rebuilds the board files by replaying them. The audit found 59 kinds of change: 14 never reach the other computer, many leave no event, and the sync merges files instead of replaying events.

## What Changes

- Every action in the audit table writes one event (kind, id, time, computer, fields).
- The sync carries the event logs only; files under openspec/ are rebuilt by replaying them in order on each computer.
- Project settings (features, lanes, plans and attachments folders, storage address as a proposal), notes (add/edit/delete), hide/unhide (everywhere), subtask edits and saved arrangements become events.
- Status events from #wi244 are the first part and stay as built.
- Migration: existing boards get a seed of events once; the file merge is retired step by step.
