# Proposal

## Why

Owner, 2026-12-01: status rename, create and merge did not sync between computers because they wrote files or local settings, not events. Audit every action that changes shared board state, find which ones write an event that the sync carries, and list the gaps, so all of them sync through the event log.

## What Changes

- A table of every board action (items, subtasks, notes, statuses, merges, features, labels, contributors, links, tests, attachments, archive, project settings that belong to the repo) with: what it writes today, whether an event is written, whether the sync carries it, and the event it should write.
- What stays local on purpose (view options, window layout) and why.
- The gaps split into follow-up work items, #wi244 first.
