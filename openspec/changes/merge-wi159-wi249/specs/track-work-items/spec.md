## ADDED Requirements

### Requirement: A renumbered duplicate id is logged

When two work items, or two notes, hold the same id after a merge and the app renumbers one of them, it SHALL record a `renumbered` event in the worklog of the renumbered work item (for a note: of its work item), naming the old id, the new id and the item that kept the id.

#### Scenario: The renumbering is in the worklog

- **WHEN** a work item was renumbered because another item held its id
- **THEN** its worklog shows a `renumbered` event with the old id, the new id and the title of the item that kept the id

#### Scenario: Nothing to repair

- **WHEN** no two items and no two notes share an id
- **THEN** the repair writes nothing

### Requirement: A renumbered item's own references follow it

The app SHALL rewrite references to the old id inside the renumbered item's own files, and SHALL leave references in other items as they are.

#### Scenario: Own references follow, others stay

- **WHEN** the renumbered item's description or notes mention its old id, and another item mentions that id too
- **THEN** the renumbered item's own mentions show the new id and the other item's mention is unchanged

### Requirement: The board tools repair duplicate ids before reading

The board tools SHALL see duplicate ids repaired before they read: when the reconcile queued ahead of a tool call finds the board's shape changed outside the app, it SHALL queue the duplicate-id repair in the repository's board writer and the call SHALL run after it, so an id is never listed twice. A call with no outside change SHALL NOT run the repair.

#### Scenario: A duplicate made outside the app

- **WHEN** two change folders hold the same id and a board tool lists the items
- **THEN** each item is listed once, under its own id

## MODIFIED Requirements

### Requirement: Note ids, subtask numbers and subgroups never collide

A new note SHALL take the next id from the shared counter. Two notes with one id, or a frontmatter id that disagrees with its file name, SHALL be shown by file name and repaired by a command of the board writer, never by a read: the newer note takes the next free id and its file follows; the frontmatter follows the file name. Duplicate subtask numbers SHALL read as the next free number and be renumbered on the next write. Adding a subgroup that exists SHALL be a no-op.

#### Scenario: Agent wrote a stale note number

- **WHEN** an agent adds `notes/n40.md` to a change while `n40.md` already exists in an archived change
- **THEN** the newer note becomes `n<next free>.md` with matching frontmatter and nothing else changes

### Requirement: A connected board syncs at start, at exit and after a quiet time

For a connected project the app SHALL sync the board when the project is opened, when the app closes, two minutes after the last change to the board (each further change restarts the wait), and on request, and SHALL NOT sync on a periodic timer; closing SHALL NOT wait past a fixed limit. The sync's writes SHALL be commands of the repository's board writer, its apply queued only once the app's writes paused for a settle window, at most 5 minutes later.

#### Scenario: A change reaches the storage

- **WHEN** the board is changed and no further change follows for two minutes
- **THEN** the board syncs once

#### Scenario: Changes in a row

- **WHEN** another change arrives during the wait
- **THEN** the wait starts again and one sync follows it

#### Scenario: Closing the app

- **WHEN** the app closes while a change has not been synced yet
- **THEN** the board syncs before the app exits, and the app exits within the limit even if the storage does not answer

#### Scenario: Idle

- **WHEN** nothing changes and the app stays open
- **THEN** no sync runs

#### Scenario: An agent writes while the sync applies

- **WHEN** an agent's write is queued while a pass is about to write what another computer changed
- **THEN** both land in order; a file the agent changed meanwhile keeps the agent's write and the next pass brings the other change

#### Scenario: An agent's burst

- **WHEN** an agent keeps writing as a pass comes to its apply
- **THEN** the apply waits until a settle window passes with no write, and never more than 5 minutes; this queue order replaces the separate store lock of #wi170
