## MODIFIED Requirements

### Requirement: Collapsible menu sections
The expanded side menu SHALL group the view's options in three sections, Organise (sort, columns or groups, rows or subgroups, colour, legend), Filters (contributor, period, changed) and Hidden. On a work item, the Worklog block's Days list and the Outline SHALL be sections too. Each header SHALL be a click target with a chevron that folds the section, and every section SHALL be folded until the user opens it; the sections the user opened SHALL be saved in the user settings. The Worklog block's filters and its Add entry button SHALL stay outside any fold.

#### Scenario: Sections start folded and are remembered
- **WHEN** the user expands the menu for the first time and opens Filters
- **THEN** Organise and Hidden stay folded, and Filters is open again the next time the menu is shown, in any project

#### Scenario: A work item's sections start folded
- **WHEN** the user opens a work item with the menu expanded on a fresh settings file
- **THEN** Days and Outline show only their headers, Add entry is shown, and after the user opens Days it is open again the next time the app starts, while Outline stays folded

### Requirement: Examine a work item from the menu
With the side menu expanded, a plain click on a work item's card or list row SHALL examine it instead of opening it. Only one work item SHALL be examined at a time, and the menu SHALL show its metadata and counts in place of Organise, Filters and Hidden. The metadata SHALL be its id, feature, status, priority, label, contributors, start, due and updated day, leaving out each field the view already shows for every item by its columns, rows or groups, its colour, a person picked in the contributor filter or a category filtered to one value (the same rule by which the list leaves out such columns). In place of a count of open subtasks the menu SHALL show a sparkline of the item's feed entries (events and notes) per day over the last 14 days.

#### Scenario: Examine, then open
- **WHEN** the menu is expanded and the user clicks a card once
- **THEN** the card has a yellow shadow, the menu shows its feature, status, priority, label, contributors, dates, counts of notes, bugs and dependencies and its 14-day activity sparkline, and the item is not opened
- **WHEN** the user clicks the same card again
- **THEN** the item's page opens

#### Scenario: Fields the view already shows are left out
- **WHEN** the board has status columns, is coloured by feature and filtered to one contributor, and the user examines a card
- **THEN** the menu shows no status, feature or contributors line, and still shows priority, label, start, due and updated

#### Scenario: Nothing arranged
- **WHEN** columns, rows and colour are none and no filter is set
- **THEN** the examined item shows its id, updated, start, due, contributors, priority, feature, status and label

#### Scenario: Dependents and dependencies are marked
- **WHEN** an item is examined that another item waits on and that itself waits on a third
- **THEN** the waiting item has a red shadow and the third a blue one

#### Scenario: Click elsewhere
- **WHEN** an item is examined and the user clicks anywhere that is not a work item, collapses the menu or navigates away
- **THEN** no item is examined and the menu shows its sections again

#### Scenario: Collapsed menu, selection
- **WHEN** the menu is collapsed and the user clicks a card, or the user Shift-clicks a card with the menu expanded
- **THEN** the card opens, or is selected, as before

## ADDED Requirements

### Requirement: Ctrl+N adds what the view adds
Ctrl+N SHALL press the side menu's New work item on the board, and on a work item SHALL open its Add entry menu with the first entry focused, so the arrow keys and Enter pick the kind of entry.

#### Scenario: New entry from the keyboard
- **WHEN** a work item is open and the user presses Ctrl+N, Down and Enter
- **THEN** the Add entry menu opened and its second entry, Decision, opens the decision editor

### Requirement: Ctrl+Tab cycles a page's tabs
On a work item (Worklog, Linked tasks) and in Settings, Ctrl+Tab SHALL pick the next tab and Ctrl+Shift+Tab the previous one, wrapping round, in the pane that has the focus (else the active pane).

#### Scenario: Next tab
- **WHEN** a work item shows its Worklog and the user presses Ctrl+Tab
- **THEN** Linked tasks is shown, and Ctrl+Tab again shows the Worklog

### Requirement: A double-click opens a feed entry's menu
A double-click on a feed entry with actions SHALL open that entry's menu, the same one a right-click opens; a note's menu SHALL offer Edit first, which opens the note in its editor in place, then its conversions (decision, bug, subtask). A double-click on the description SHALL open its editor. A Shift-click on a feed entry or the description SHALL do nothing special, and no hint there SHALL mention Shift-click.

#### Scenario: A double-click on a note opens its menu with Edit and the conversions; Edit opens the editor; a Shift-click opens nothing
- **WHEN** the user Shift-clicks a note, then double-clicks it and picks Edit
- **THEN** nothing happens on the Shift-click, the double-click opens the note's menu with Edit first and Make it a decision, Make it a bug and Make it a subtask, and Edit turns the note into its editor

### Requirement: The feed outline sits below Add entry
On a work item the expanded side menu's Worklog block SHALL show the feed outline right below Add entry, divided from it by the dotted line used above Settings: the Description jump, then the Days fold. The Description jump SHALL stay shown while Days is folded.

#### Scenario: Description and Days sit below Add entry in the feed outline, divided from it by a dotted line
- **WHEN** a work item's worklog is open with the menu expanded
- **THEN** right after Add entry comes a block with a dashed top line holding Description and the Days header, and Add entry is not in it

### Requirement: The feed shows my entries by default
The feed's who filter SHALL start on the app's user (the name in Settings, else git user.name), so only that user's entries show, and that user SHALL be in the who list even with no entries yet. The filter SHALL stay changeable, and a change SHALL be kept while the pane moves to other items.

#### Scenario: Only mine
- **WHEN** an item has a note of mine and one of an agent and I open it
- **THEN** only my note shows until I pick everyone

### Requirement: Tab from a new item's title edits its description
A work item just made with New work item SHALL open with the focus in its title, and Tab there SHALL open the description's editor with the caret in it. On any other item Tab SHALL move the focus as usual.

#### Scenario: Title, then description
- **WHEN** the user presses Ctrl+N on the board, types a title and presses Tab
- **THEN** the description's editor is open with the caret in it

### Requirement: Popup menu entries are picked by their letters
Every popup list SHALL show a key on each enabled entry, the shortest start of its text that no other entry shares after the leading words entries share (an entry's own letter wins), and typed letters SHALL add up until they equal one key, which picks that entry. Lists with a filter box SHALL keep typing for the filter.

#### Scenario: Keys come from the text
- **WHEN** a list holds Settings, Change and carbon
- **THEN** their keys are s, ch and ca, and typing c waits while Settings dims, then h picks Change

#### Scenario: Typed letters are forgotten
- **WHEN** the user types c and then waits a second or presses Esc
- **THEN** the c is forgotten and the dimmed entries are lit again

#### Scenario: Shared leading words are skipped
- **WHEN** an entry's menu offers Make it a note, Make it a decision and Make it a bug
- **THEN** their keys are n, d and b

#### Scenario: A list with a filter box has no keys
- **WHEN** a picker with a filter box opens and the user types a letter
- **THEN** the letter goes to the filter and no entry is picked
