## ADDED Requirements

### Requirement: A write updates the index in place
Every write made by the app or by an agent's tool call SHALL run as one command of its repository's single board writer, in the order asked and never on the window's thread, and SHALL update its own item in the app's index from what it wrote before the command returns, without re-reading other items. A burst of writes SHALL raise one change after the burst. The file watcher's echo of the app's own write SHALL change nothing.

#### Scenario: A status change
- **WHEN** the user or an agent changes an item's status
- **THEN** the board shows the new status with no pass over the other items' folders

#### Scenario: A burst of writes
- **WHEN** five subtasks are ticked in a row
- **THEN** the board is told once, after the burst

### Requirement: Outside edits are found by stamps, not by re-reading
Outside edits SHALL enter the index only through a Reconcile command of the repository's board writer: one listing of the board compared to the size and modified time it holds, re-reading only the folders that differ; the app's own writes SHALL be no news. It SHALL reconcile after a watcher signal or error, every 5 s while a window is focused and every 60 s otherwise, after a git change, at start, and before an agent tool call when the last is older than 2 s.

#### Scenario: An outside edit
- **WHEN** an item's file is edited in another editor
- **THEN** the board shows the change after the next reconcile and only that item's folder is read

#### Scenario: Calls in quick succession
- **WHEN** an agent makes two tool calls within 2 seconds of a verification
- **THEN** the second call lists nothing and reads nothing

#### Scenario: No window focused
- **WHEN** an item's file is edited while no window has focus and the watcher misses it
- **THEN** the board shows the change within 60 seconds

### Requirement: Notes and events are read per item
A change to one item SHALL re-read only that item's notes and events; the feed SHALL read the notes of the item it shows.

#### Scenario: A note added
- **WHEN** a note is added to one item
- **THEN** only that item's notes folder is listed and read

### Requirement: The index survives a restart
The app SHALL keep its index of each repository in a local SQLite database, written only by the repository's board writer in one transaction per command and readable by other processes meanwhile. At start it SHALL paint the open items and their notes from it before reading any board file, then verify it by stamps; another version or a damaged file SHALL be built again from the files. Settings SHALL offer Rebuild index per open project.

#### Scenario: A second start
- **WHEN** the app starts with a saved index
- **THEN** the board shows the open items and their notes before any board file is read, and only files changed while the app was closed are re-read

#### Scenario: Rebuild index
- **WHEN** the user presses Rebuild index for a project
- **THEN** that project is read again in full and a fresh index is written

#### Scenario: A damaged index
- **WHEN** the index file is truncated or of another version
- **THEN** the next start builds it again from the files and paints nothing from it

### Requirement: Merge, archive and fold write their event first
A merge, an archive or a fold SHALL append its event to the project's event log before it moves any file, and its end (done or refused) after; one whose event cannot be written SHALL move nothing. A reconcile, at start or a minute after the event, SHALL complete one whose event has no end while its source folders remain and write its end; the next command on its item SHALL log a warning naming it.

#### Scenario: A merge that cannot make its folder
- **WHEN** a merge's new folder cannot be written
- **THEN** the project's log holds the merge's event and its refusal, no file was moved and the merged items are kept

#### Scenario: A merge interrupted by a crash
- **WHEN** the app was killed after a merge wrote its event, with both items' folders still there
- **THEN** the next start completes the merge, writes its end in the project's log and the board shows one merged item

### Requirement: The index is ready for search
The index SHALL hold every item's title and description and every note's title and body in full-text tables updated in the same transaction as their rows, and SHALL answer a search of words, off the window's thread, with the items and notes that hold them, best first, each with a snippet marking the words.

#### Scenario: A word in a note's body
- **WHEN** a search asks for a word that only one note's body holds
- **THEN** that note is found with the word marked in its snippet

### Requirement: One instance, one writer per board
A second start of the app SHALL bring the running instance's window to the front and exit. While a repository is open the app SHALL hold its board's writer lock, one per repository shared by its worktrees and released by the OS on a crash; an app that cannot take it SHALL open the board read-only, name the holder, refuse every write and take the lock within 5 seconds of its release.

#### Scenario: A second launch
- **WHEN** the app is started again while it runs
- **THEN** the running window comes to the front and the new process exits

#### Scenario: Another holder
- **WHEN** another app instance holds the board's writer lock as the repository opens
- **THEN** a banner names the holder and says read-only, page and agent writes are refused naming it, and reads work

#### Scenario: The holder goes away
- **WHEN** the other instance closes or crashes
- **THEN** within 5 seconds the banner goes and writes work
