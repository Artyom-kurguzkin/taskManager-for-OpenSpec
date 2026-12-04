## ADDED Requirements

### Requirement: A worktree's path reaches the base board
Every board tool SHALL resolve a `repo` path, or the caller's working directory, inside a linked git worktree to the base checkout of that repository (the main worktree of its git common dir), so a repository has one board, one writer and one index; the tools SHALL NOT read or write a worktree's own openspec/. A path in another repository SHALL keep that repository.

#### Scenario: A subagent in a worktree
- **WHEN** a subagent in a worktree calls board_log with its own path as `repo`, or with none
- **THEN** the entry is on the base checkout's board, another subagent sees it with board_get, and the worktree's openspec/ is unchanged

#### Scenario: Another repository
- **WHEN** a tool is called with `repo` inside a worktree of a different repository
- **THEN** it writes that repository's base board, not this one

## MODIFIED Requirements

### Requirement: Tools only, log as you go
The agent guide (v22) and the server instructions SHALL say that when the repo-tasks tools are present they are the only way to touch the board and the hand rules are for when they are absent, and that the supervisor and every subagent write one short `board_log` entry per event while the work is in progress (chunk started, tests red, a blocker, a command and its result, chunk finished, integrated), a subagent in a worktree passing its own path or none.

#### Scenario: Guide refresh
- **WHEN** the app opens a repository whose guide is older than v22
- **THEN** it rewrites `openspec/REPO-TASKS.md` with the tools-only and log-as-you-go rules and the worktree rule
