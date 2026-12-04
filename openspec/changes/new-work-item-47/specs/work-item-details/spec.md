## ADDED Requirements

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
Add entry's Subtask SHALL work as its Note does: a new entry SHALL open at the top of the feed in the note editor, with a line for the subtask and a text for its description, marked green as a subtask. When the editor is left, the entry SHALL be saved and promoted to a subtask in the same step (the subtask ends in the note's #nN and the note keeps the description); left with nothing written, the entry SHALL be removed.

#### Scenario: Add entry's Subtask opens a green note editor at the top of the feed; on save its title becomes a subtask and its text stays in the note
- **WHEN** the user picks Add entry, Subtask, types "Write the guide" in its line and a description below, and clicks outside
- **THEN** the item has the subtask "Write the guide #nN" and note #nN holds the description

### Requirement: A promoted entry shows as a subtask
A note, decision or bug promoted to a subtask, by Add entry's Subtask or by Make it a subtask, SHALL show in the feed as a subtask entry from the moment it is saved: the subtasks' green mark, a Subtask tag, its title in green, and it SHALL answer to the Subtasks filter.

#### Scenario: An entry saved from Add entry's Subtask stays green in the feed with the Subtask tag
- **WHEN** the user writes a subtask with Add entry, Subtask and clicks outside
- **THEN** the saved entry keeps the green mark and shows the Subtask tag

#### Scenario: A note made a subtask from its menu shows in the feed as a subtask: green mark and the Subtask tag
- **WHEN** the user double-clicks a note and picks Make it a subtask
- **THEN** the note's entry turns from the yellow note mark to the green subtask mark with the Subtask tag

### Requirement: Filter chips wear their kind's colour
Each kind the Worklog filters name SHALL have one colour from the theme, which every feed entry of that kind shows on its mark: notes yellow, decisions red, bugs rose, subtasks green, events blue, links lilac, edits grey. Each filter chip SHALL wear its kind's colour: off, a dot in it; on, a fill tinted with it and an outline in it.

#### Scenario: Each worklog filter chip is coloured like its kind of entry in the feed, on and off
- **WHEN** a work item's worklog is open with the menu expanded
- **THEN** the Notes chip is yellow, Decisions red, Bugs rose, Subtasks green, Events blue, Links lilac and Edits grey, whether on or off

#### Scenario: Every feed entry carries the colour class of the filter that shows or hides it
- **WHEN** the feed shows a note, a decision and the created event
- **THEN** their marks are yellow, red and blue, the colours of the Notes, Decisions and Events chips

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
