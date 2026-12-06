## ADDED Requirements

### Requirement: Author and time on the entry's header line
A worklog entry's author and time SHALL sit at the right end of its header line, a wrapping row that holds the tag, the title and them, and nowhere else. The entry's text and pictures SHALL be blocks below that line, the entry's whole width, whatever size the pictures are.

#### Scenario: A long note
- **WHEN** a note with several lines of text is shown in the feed
- **THEN** its author and time share the title line, and the text runs the full width under it with no empty column beside it

#### Scenario: A note with a picture
- **WHEN** a note with a wide attached picture is shown in the feed
- **THEN** its tag, title, author and time are on one line, the picture sits below that line, and the text is not squeezed beside it

### Requirement: Remove a picture while editing
While a note is edited in the feed, each attachment shown under the text box SHALL have a Remove control that removes the attachment from the note. While the description is edited, each previewed image SHALL have a Remove control that takes its image link out of the text, saved with the rest.

#### Scenario: Remove a note's picture
- **WHEN** the user edits a note with an attached picture and clicks its Remove control
- **THEN** the picture leaves the editor and the note's attachments no longer list it

#### Scenario: Remove a description's picture
- **WHEN** the user edits a description that embeds a pasted picture, clicks the picture's Remove control and leaves the editor
- **THEN** the saved description no longer contains the image link

### Requirement: A text that repeats the title shows once
A note whose text, trimmed, is its title again (case aside) SHALL show its title line only in the feed, with its tag and tick box; the text SHALL not be repeated below it. A note whose text differs SHALL show both.

#### Scenario: Subtask written as one line
- **WHEN** a subtask note's title and text are both "Fix the lamp"
- **THEN** the feed shows the Subtask tag and "Fix the lamp" once

### Requirement: A promoted bug is its subtask in Linked tasks
The Subtasks panel of the Linked tasks view SHALL list an unresolved bug note once: a bug promoted to a subtask SHALL appear only as that subtask, whose box is the subtask's done state (what the feed's tick box reads and writes); a bug that is no subtask SHALL keep its own Bug row.

#### Scenario: Promoted bug ticked in the feed
- **WHEN** a bug note was promoted to subtask 2.3 and 2.3 is ticked
- **THEN** Linked tasks shows no Bug row for the note, and 2.3 is listed as done

### Requirement: Promote a feed entry to a work item
The menu of a bug or subtask entry in the worklog SHALL offer "Promote to a work item", which SHALL create a Backlog work item the way New work item does, tick the subtask (resolve the bug) in the old item, keep the note where it is, and record a `note-promoted` event in the old item's feed and a `made-from-note` event in the new one. A plain note or a decision SHALL not offer it.

#### Scenario: Promote a subtask
- **WHEN** the user opens the menu of the subtask entry "still to do" (#n7 of #wi123, in feature billing) and picks Promote to a work item
- **THEN** a Backlog item titled "still to do" exists in billing with the user as contributor, its description holds the note's text followed by "from #wi123 #n7", the subtask is ticked in #wi123, #wi123's feed shows "promoted subtask #n7 to #wi130" (the item a link) and the new item's "made from #n7 of #wi123"

#### Scenario: Promote a bug
- **WHEN** the user promotes the open bug "it breaks" of #wi123
- **THEN** the new item is titled "it breaks" and labelled bug, and the bug in #wi123 is resolved

#### Scenario: Title from the text
- **WHEN** the promoted entry's title is still the default (New note, Bug)
- **THEN** the first line of its text is the new item's title

### Requirement: Move a note to another work item
The menu of a note, decision or bug entry that is not a subtask's SHALL offer "Move to another work item…": a picker of the other open work items (number, title, status) with a search box at its top. Picking one SHALL move the note into that item under the same number, together with the files copied for it, and SHALL record a `note-moved` event in the old item's feed and a `note-moved-in` event in the new one. A note made a subtask SHALL not offer the move.

#### Scenario: Search and move
- **WHEN** the user opens the menu of note #n12 in #wi123, picks Move to another work item…, types "other" and picks #wi130 "Other home"
- **THEN** #n12 is in #wi130's feed with its text, its attachment is under wi130/n12/ of the attachments folder and named so in the note, it is no longer in #wi123's feed, #wi123's feed shows "moved #n12 to #wi130" and #wi130's "moved here #n12 from #wi123"

#### Scenario: The picker's keys and search
- **WHEN** the picker opens
- **THEN** the search box has the focus, typing filters the list by number, title and status as you type ("wi130" leaves #wi130 alone), Down goes into the list, Up/Down move, Enter picks and Esc closes

#### Scenario: What is offered
- **WHEN** the picker opens on a note of #wi123
- **THEN** #wi123 itself and archived items are not listed

### Requirement: Question and pending decision notes
A note MAY have the kind `question` or `pending-decision` (frontmatter `kind:`). The worklog SHALL show it like a decision, in a colour of its own, with a QUESTION or PENDING DECISION label. Add entry and the day menu SHALL offer both kinds, and the menu of a note of another kind SHALL offer "Make it a question" and "Make it a pending decision".

#### Scenario: Make a note a question
- **WHEN** the user double-clicks a plain note and picks "Make it a question"
- **THEN** the entry shows the QUESTION label and its note file has `kind: question`, and its menu no longer offers "Make it a question"

#### Scenario: Add a pending decision
- **WHEN** the user picks Pending decision from Add entry
- **THEN** a new note with `kind: pending-decision` opens in place at the top of the feed

### Requirement: A note with no title of its own shows no title line
A plain note whose title is still the default "New note" SHALL show no title line in the feed, only its text. A decision or a bug keeps its own rule, and a note with a title of its own SHALL show that title as before.

#### Scenario: Note saved without a title
- **WHEN** a work item's feed holds a note saved with no title, so its title is "New note", and the user opens the item
- **THEN** the note shows its text with no bold title line above it, and a note with a title of its own still shows that title

### Requirement: The collapsed menu adds worklog entries from an icon
While a work item's worklog is open and the side menu is collapsed, the rail SHALL show an Add entry icon, the same size and centring as the rail's other icons, that opens the same list of entries as the expanded menu's Add entry button.

#### Scenario: Adding a note from the collapsed rail
- **WHEN** the side menu is collapsed on a work item and the user clicks the Add entry icon
- **THEN** the menu lists Note, Decision, Bug, Subtask, Link document, Link test and Link commit, and picking Note opens the note editor

### Requirement: The collapsed menu stays on screen
On a desktop-wide window the collapsed side menu SHALL stay in the layout as a narrow column beside the page, never hidden off the window's edge.

#### Scenario: Collapsing the menu
- **WHEN** the user collapses the side menu
- **THEN** the rail stays at the left edge and the page starts at its right edge

### Requirement: Add entry's Subtask is written like a note
Add entry's Subtask SHALL work as its Note does: a new entry SHALL open at the top of the feed in the note editor, with a line for the subtask and a text for its description, marked green. Leaving the editor SHALL save the entry and promote it to a subtask in one step (the subtask ends in the note's #nN; the note keeps the text). With no line written, the text's first line SHALL be the subtask and the entry's title; with nothing written the entry SHALL be removed, never kept as a plain note.

#### Scenario: Add entry's Subtask opens a green note editor at the top of the feed; on save its title becomes a subtask and its text stays in the note
- **WHEN** the user picks Add entry, Subtask, types "Write the guide" in its line and a description below, and clicks outside
- **THEN** the item has the subtask "Write the guide #nN" and note #nN holds the description

#### Scenario: Add entry's Subtask saved with no title takes the text's first line as its title and keeps the text as its description
- **WHEN** the user picks Add entry, Subtask, leaves its line empty, writes "Check the export" and a second line in the text, and clicks outside
- **THEN** the item has the subtask "Check the export #nN", the entry is titled "Check the export" with the Subtask tag, and note #nN keeps both lines

#### Scenario: Add entry's Subtask saved with nothing written is discarded, never kept as a note
- **WHEN** the user picks Add entry, Subtask, writes only blanks and clicks outside
- **THEN** the entry and its note are gone and the item has no new subtask

### Requirement: A promoted entry shows as a subtask
A note, decision or bug promoted to a subtask, by Add entry's Subtask or by Make it a subtask, SHALL show in the feed as a subtask entry from the moment it is saved: the subtasks' green mark, a Subtask tag, its title in green, and it SHALL answer to the Subtasks filter.

#### Scenario: An entry saved from Add entry's Subtask stays green in the feed with the Subtask tag
- **WHEN** the user writes a subtask with Add entry, Subtask and clicks outside
- **THEN** the saved entry keeps the green mark and shows the Subtask tag

#### Scenario: A note made a subtask from its menu shows in the feed as a subtask: green mark and the Subtask tag
- **WHEN** the user double-clicks a note and picks Make it a subtask
- **THEN** the note's entry turns from the yellow note mark to the green subtask mark with the Subtask tag

### Requirement: Filter chips wear their kind's colour
Each kind the Worklog filters name SHALL have one colour from the theme, which every feed entry of that kind shows on its mark: notes yellow, decisions red, bugs rose, questions indigo, pending decisions sand, subtasks green, events blue, links lilac, edits grey. Each filter chip SHALL be a solid pill filled with its kind's colour and dark text, with no dot and no outline: dimmed while off, full while on.

#### Scenario: Each worklog filter chip is coloured like its kind of entry in the feed, on and off
- **WHEN** a work item's worklog is open with the menu expanded and the Bugs chip is turned off
- **THEN** the Notes chip is a yellow pill, Decisions red, Bugs rose, Subtasks green, Events blue, Links lilac and Edits grey, and the Bugs pill is dimmed

#### Scenario: Every feed entry carries the colour class of the filter that shows or hides it
- **WHEN** the feed shows a note, a decision and the created event
- **THEN** their marks are yellow, red and blue, the colours of the Notes, Decisions and Events chips

### Requirement: Pills are solid fills
Every pill in the feed and the side menu (a chosen tab or option, the Worklog filter chips, the menu's dropdown and date pills, the agent's chip) SHALL be one solid fill like the Details pills for status, priority and label, with no border or outline of another colour round it.

#### Scenario: Every pill in the side menu and the feed is a solid fill with no border of another colour
- **WHEN** a work item shows its Worklog tab with the menu expanded
- **THEN** the Worklog tab is a yellow fill with no grey border, and the who and dates pills and the agent's chip have no grey border either

### Requirement: Subtask and bug entries have a tick box
In the feed, a subtask entry and a bug entry SHALL show their mark as a tick box in their kind's colour: an empty square while pending, a ticked square once the subtask is done or the bug resolved, and the entry's tag SHALL carry the same square. The box SHALL be at least 18 px inside a 28 px hit area, and a click SHALL tick or reopen the subtask, or resolve or reopen the bug. The Linked tasks boxes SHALL have the same size.

#### Scenario: A subtask or bug in the feed shows an empty square while pending and a ticked square once done, on its mark and on its tag
- **WHEN** the feed shows a pending and a done subtask, an open bug and a resolved one
- **THEN** the pending subtask and the open bug show an empty square on their mark and tag, the other two a ticked one

#### Scenario: A subtask's or bug's tick box in the feed is at least 18 px with a 28 px hit area, and a click ticks the subtask or resolves the bug
- **WHEN** the user clicks the tick box of a pending subtask entry and of an open bug entry
- **THEN** the subtask is ticked in the item's tasks, the bug is resolved, and the subtask's box shows ticked

### Requirement: Completion sets the due date
The move of a work item to Completed SHALL set its due date to the day of the move, so the calendar shows when it ended; its start date SHALL stay. The status event of that move SHALL carry the due date, so a sync replaying it sets the same date. No other status move, and no later edit, SHALL change the dates by this rule.

#### Scenario: An item moved to Completed takes the completion day as its due date; its start day stays
- **WHEN** an item started 20 November and due next month is moved to Completed today
- **THEN** the archived item is due today, still started 20 November, and its status event carries today as due

#### Scenario: A move to any other status leaves the due date as it was
- **WHEN** an item due in ten days moves to In Progress and then to In Review
- **THEN** it is still due in ten days

## MODIFIED Requirements

### Requirement: Description last in the worklog
The description SHALL be the last entry of the Worklog view, below every day and below "Linked earlier", as the item's first post, rendered as markdown, with no hover effect of its own. A double-click on it SHALL turn it into an editor in place that saves when the user leaves it; a pasted image becomes an attachment linked at the caret. An item without a description SHALL say so in that entry and open the same editor on a double-click.

#### Scenario: Edit the description in the feed
- **WHEN** the user double-clicks the description entry of #wi123, changes the text and clicks outside
- **THEN** `proposal.md` of #wi123 holds the new text and the entry shows it rendered

### Requirement: Edit and unlink from an entry
Double-clicking or right-clicking any feed entry with actions SHALL open its menu: a note's offers Edit, which opens it in place in its editor, and its conversions; a commit, test or document entry still linked offers Unlink, which removes the link and is itself recorded as an event. An open menu SHALL stay on the entry it was opened on when the feed changes under it, so Unlink always removes the link that was clicked.

#### Scenario: Edit a note
- **WHEN** the user double-clicks a note and picks Edit
- **THEN** the note becomes an editor where it stands, and clicking outside saves it

#### Scenario: Unlink a test
- **WHEN** the user double-clicks "linked a test" and picks Unlink
- **THEN** the test is removed from `x-rtm.tests` and the feed gains "unlinked a test"

### Requirement: A conversion keeps the original
Converting a feed entry SHALL never remove it: promoting a note, decision or bug to a subtask keeps the note with its text and attachments and adds the subtask; converting a subtask to a note, decision or bug keeps the subtask. Each conversion SHALL be recorded as one event, and a note already promoted SHALL no longer offer the promotion.

#### Scenario: Promote a note
- **WHEN** the user right-clicks a note with text and picks Make it a subtask
- **THEN** the subtask exists, the note is still in the feed with its text, and the feed gains "promoted note #nN to subtask X"

### Requirement: Worklog filters by kind
The Worklog block SHALL offer filters: Notes, Decisions, Bugs, Questions, Pending (pending decisions), Events (created, status, merged-from), Links (commit, test, doc and plan links), Subtasks (subtask notes, and subtask and dependency events) and Edits (title, priority, label, dates, feature, contributors, description, attachments). Unticking one SHALL hide its entries and the Days counts SHALL follow. A subtask or dependency event SHALL show only while both Subtasks and Events are ticked.

#### Scenario: Hide the housekeeping
- **WHEN** the user unticks Edits
- **THEN** field changes and attachments leave the feed while notes, decisions, status changes and links stay

#### Scenario: Bugs and Subtasks alone
- **WHEN** only Bugs and Subtasks are ticked
- **THEN** the feed shows the bug notes and subtask notes but no "added subtask" or "ticked" events, which return once Events is ticked too

#### Scenario: Questions alone
- **WHEN** the user clicks the Questions chip with every kind on
- **THEN** only the question entries show, in the chip's colour, and clicking Pending adds the pending decisions
