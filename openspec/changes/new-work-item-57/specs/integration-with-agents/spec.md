## ADDED Requirements

### Requirement: The owner creates and moves work items
The board tools MUST NOT let an agent create a work item or change a work item's status. The server's instructions and the generated guide SHALL tell agents to work inside the item they were given and to ask the owner when an item should move or a new item is needed. Agents SHALL still be able to add and tick subtasks.

#### Scenario: An agent tries to move an item
- **WHEN** an agent calls `board_update` with a `status`
- **THEN** the call is refused with a message saying that the owner moves items and to ask the owner
- **AND** nothing in the call is written and the item's status is unchanged

#### Scenario: An agent tries to create an item
- **WHEN** an agent lists the tools or calls `board_create`
- **THEN** `board_create` is not offered and the call is answered as an unknown tool

#### Scenario: An agent adds a subtask
- **WHEN** an agent calls `board_update` with a new subtask, or writes a note with an unticked `- [ ]` line
- **THEN** the subtask is added to the item

#### Scenario: Guide refresh
- **WHEN** the app opens a repository whose guide is older than v20
- **THEN** it rewrites `openspec/REPO-TASKS.md` without any instruction to create or move items

## MODIFIED Requirements

### Requirement: Hand-off in one call
`board_note` SHALL return the item's new revision. `board_update` SHALL accept an inline `note`, and `testsAdd`, `testsRemove`, `docsAdd`, `docsRemove` and `commitsAdd` that change a list without re-sending it. A test link whose suite is wrong SHALL be corrected when its display name is unique in the latest results, with a warning saying so.

#### Scenario: Finish a chunk
- **WHEN** an agent calls `board_update` with a ticked subtask, `testsAdd` and a `note`
- **THEN** all three are written in that call and the result carries the note id and the new revision

### Requirement: Resolution, folder and log
`board_update` SHALL accept `resolution` (cancelled, duplicate of #wiN, superseded by #wiN), which hides the item, writes a decision note and logs the resolution; the item's status stays. `board_log` SHALL append one one-line event to the worklog without a note file.

#### Scenario: Cancel an item
- **WHEN** an agent calls `board_update` on #wi140 with `resolution: "superseded by #wi137"`
- **THEN** #wi140 is hidden, has a decision note titled "Superseded by #wi137" and a `resolution` event

### Requirement: Agents keep the worklog current
What an agent changes through the MCP tools SHALL be recorded in the item's worklog under the agent's name. `board_get` SHALL return the worklog (notes and events, newest first), `board_update` SHALL link documents, and `board_note` SHALL write a worklog entry with an optional title. The server's instructions and the generated guide SHALL tell agents to write an entry for what the tools cannot see, and the guide SHALL give the `events.log` line format for agents that edit files by hand.

#### Scenario: An agent moves an item
- **WHEN** an agent named Codex calls `board_update` with status In Review
- **THEN** the call is refused and the item's worklog has no status event by Codex

#### Scenario: An agent ticks a subtask
- **WHEN** an agent named Codex calls `board_update` ticking a subtask
- **THEN** the item's worklog has a subtask event by Codex

#### Scenario: An agent logs a command
- **WHEN** an agent calls `board_note` with only a body that starts "Ran the migration against dev"
- **THEN** a note titled "Ran the migration against dev" is written and `board_get` lists it in the worklog

#### Scenario: An agent without the tools
- **WHEN** an agent reads the guide in a session where the tools are not loaded
- **THEN** the guide tells it to append `yyyy-MM-ddTHH:mm:ss | <who> | <kind> | <text>` lines to `events.log`

## REMOVED Requirements

### Requirement: Tools use the project's statuses
**Reason**: The tools no longer take a status from an agent (#wi248: the owner moves items), so there is no status for them to check against the project's list.
**Migration**: Agents ask the owner to move an item; the owner sets any status of the project's list in the app.
