## MODIFIED Requirements

### Requirement: Card contents
An expanded card SHALL show its title band, its feature as a chip (its status instead when grouped by feature), a plain meta row `<date> · <contributors> · <done>/<total>` (the count only when the item has subtasks), and its tags: the label filled with the label's colour, the due date, and warnings; never a priority tag. A property SHALL be left off when the Organise menu's cards picker has it off (all on by default) or the board's columns, rows or colour already show it.

#### Scenario: Features on cards
- **WHEN** the board is sorted by feature and a card is linked to Board
- **THEN** its expanded form shows a "Board" chip

#### Scenario: Meta row and label
- **WHEN** a card's work item has 2 of 4 subtasks done, was updated on 5 Nov by Artyom and is labelled feature
- **THEN** the meta row reads `5 Nov · Artyom · 2/4` with no icons, and the label tag is filled sky blue

#### Scenario: No subtask count
- **WHEN** a card's work item has no subtasks
- **THEN** the meta row ends with the contributors and shows no count

#### Scenario: One count on the card and the item page
- **WHEN** a work item has two subtasks (one done), an unresolved bug that is no subtask, and a bug promoted to one of the subtasks
- **THEN** its card reads "1/3 subtasks" and its Linked tasks reads "1 of 3 done"

#### Scenario: A property shown by the board is left off the card
- **WHEN** the board's columns are the label and its rows the contributors
- **THEN** a card shows neither its label tag nor its contributors

#### Scenario: A property picked off in the cards menu
- **WHEN** the user picks contributors off in the cards menu of the Organise section
- **THEN** no expanded card shows its contributors, the other properties stay, and the choice is saved with the board's view options

### Requirement: Hide columns
"Hide column" in a column's header menu SHALL remove it from the board and the list. The expanded side menu SHALL list only the hidden columns of the current grouping, each with a control to show it again. Hidden columns SHALL be remembered like the column order. The board, the list and the calendar SHALL never leave out a column, group, row or project by themselves because nothing in it is shown: only what the user hides goes, and the side menu SHALL offer no "show empty" switch. A "show empty" choice saved by an older version SHALL be ignored.

#### Scenario: Hide and restore
- **WHEN** the user picks "Hide column" on Blocked, then clicks Show next to Blocked in the side menu
- **THEN** Blocked disappears, is listed under Hidden, and comes back

#### Scenario: Empty columns are drawn
- **WHEN** the board is grouped by status and no work item is In Progress
- **THEN** the In Progress column is drawn, empty, and the side menu has no show empty switch

#### Scenario: An old saved show empty off
- **WHEN** the settings file holds `"ShowEmpty": false` from an older version and the user hid Completed
- **THEN** the empty In Progress column is drawn and Completed stays hidden

#### Scenario: Empty rows in the calendar
- **WHEN** the calendar has rows by priority and no work item is high priority
- **THEN** the calendar draws a high group, and every row shows the status columns inside it, empty ones too

## ADDED Requirements

### Requirement: Collapse columns
The menu of a board column, a list group and a calendar group SHALL offer Collapse next to Hide, and Expand once collapsed; the list's and the calendar's chevron on a column's group SHALL do the same. The choice SHALL be one saved view option per column, shared by the three views. A collapsed column SHALL show its name and count and none of its items, and SHALL still take drops where the view takes them.

#### Scenario: Collapse and expand on the board
- **WHEN** the user picks "Collapse column" on Backlog, which holds one card
- **THEN** Backlog is a narrow strip reading Backlog and 1 with no card, it is saved with the view options, and "Expand column" brings the card back

#### Scenario: Drop on a collapsed column
- **WHEN** the user drops a Backlog card on the collapsed In Progress column
- **THEN** the work item's status is In Progress, the card is not drawn, and the strip's count reads 1

#### Scenario: Collapse a list group
- **WHEN** the list is grouped by status and the user picks "Collapse group" on Backlog, which holds one row
- **THEN** the Backlog heading stays with its count 1 and no row, the same choice as the board's Backlog column is saved, and "Expand group" shows the row again

#### Scenario: Drop on a collapsed list group
- **WHEN** the user drops a Backlog row on the collapsed In Progress group's heading
- **THEN** the work item's status is In Progress, its row is not drawn, and the heading's count reads 1

#### Scenario: Collapse a calendar group
- **WHEN** the user picks "Collapse group" on the calendar's Backlog group, which holds one item
- **THEN** the group's name and count 1 stay with no item, the same choice is saved, and its chevron expands it again

### Requirement: Shift-click on the selected item asks where to open it
A Shift-click on the one selected work item, in the board, the list and the calendar alike, SHALL open the app's menu at the pointer with "Open in new pane" and "Open in new window", and leave the item selected. Shift+Enter SHALL open it too and Esc close it. A Shift-click on any other item SHALL still select the range from the anchor.

#### Scenario: Shift-click on the selected item
- **WHEN** a card, a list row or a calendar bar is the one selected item and the user Shift-clicks it
- **THEN** a popup at the pointer offers "Open in new pane" and "Open in new window", and the item stays selected

#### Scenario: Open in a new pane
- **WHEN** the user picks "Open in new pane" in that popup
- **THEN** a new pane opens beside the tracked one on the item's page and the popup closes

#### Scenario: Open in a new window
- **WHEN** the user picks "Open in new window" in that popup
- **THEN** the item opens alone in a separate window of the app and no pane is added

#### Scenario: Esc closes the popup
- **WHEN** the popup is open and the user presses Esc
- **THEN** it closes and nothing opens

#### Scenario: Shift-click elsewhere still selects
- **WHEN** the user Shift-clicks an item that is not the one selected item
- **THEN** the range from the anchor to it is selected and no popup opens
