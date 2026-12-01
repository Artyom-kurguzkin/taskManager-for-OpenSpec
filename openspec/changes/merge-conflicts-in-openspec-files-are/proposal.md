# Proposal

## Why

Owner, 2026-12-01: merging branch 'artyom' of the variable-stiffness repo (Azure DevOps) left 5 conflicted files under openspec/ (REPO-TASKS.md, two .openspec.yaml, a proposal.md, a plan .md) for the user to resolve by hand. The app is supposed to resolve these by itself.

## What Changes

- Find why the app's conflict repair did not run or did not apply to these files (both-modified, add/add, modify/delete).
- Fix it so board files in conflict are resolved without the user.
- Test with a repo in the same merge state.
