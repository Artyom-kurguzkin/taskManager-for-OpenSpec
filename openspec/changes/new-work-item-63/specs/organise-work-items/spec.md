## ADDED Requirements

### Requirement: The calendar's items column is resized by dragging
The calendar's items column SHALL have a splitter on its right edge while the column is open: dragging it SHALL widen or narrow the column live between 200px and 900px (never wider than the view less 120px), so a whole work item title can be read. A title SHALL end in an ellipsis only when the column is still too narrow for it.

#### Scenario: Drag the column wider
- **WHEN** the owner drags the splitter on the items column's right edge 160px to the right
- **THEN** the column is 160px wider and the titles show more of their text

#### Scenario: Keys and reset
- **WHEN** the splitter has the focus and the owner presses Arrow Right, or double-clicks it
- **THEN** the column grows by 32px, or goes back to its default width of 340px

#### Scenario: Folded
- **WHEN** the items column is folded to its rail
- **THEN** there is no splitter and the rail keeps its own width

### Requirement: The calendar's items column width is kept
The width the owner dragged the items column to SHALL be saved with the view options, like the calendar's resolution and fold, and SHALL be used whenever the calendar is opened again, also after a restart.

#### Scenario: Restart
- **WHEN** the owner has dragged the column to 520px and opens the app again on the calendar
- **THEN** the items column is 520px wide

### Requirement: Arrow keys move a selected calendar item
In the calendar, Arrow Up and Arrow Down SHALL move the selected items one place in their group, and at a group's edge into the neighbouring group, by the list's code and its saved manual order; with rows set, the same across the row's sub-groups and on into the next row. Arrow Left and Arrow Right SHALL keep scrolling the timeline.

#### Scenario: Move down
- **WHEN** one item is selected in a calendar group and the owner presses Arrow Down
- **THEN** the item swaps places with the one below it, stays selected, and the order is kept as the list keeps it (sort by my order)

#### Scenario: Sideways
- **WHEN** an item is selected in the calendar and the owner presses Arrow Right
- **THEN** nothing moves and the timeline scrolls as without a selection

#### Scenario: Down from a group's last item
- **WHEN** the selected item is the last of its calendar group and the owner presses Arrow Down
- **THEN** the item moves to the start of the next group, takes that group's value of the field the groups stand for (as a drop there would), and stays selected

#### Scenario: Up from a group's first item
- **WHEN** the selected item is the first of its calendar group and the owner presses Arrow Up
- **THEN** the item moves to the end of the previous group and takes that group's value

#### Scenario: Sub-groups of a row
- **WHEN** the calendar has rows and the selected item is the last of its sub-group, and the owner presses Arrow Down
- **THEN** the item moves to the start of the next sub-group of the same row and takes that column's value, and the row's value stays

#### Scenario: Past the row's last sub-group
- **WHEN** the calendar has rows and the selected item is the last of the row's last sub-group that has items, and the owner presses Arrow Down
- **THEN** the item moves to the start of the first sub-group with items of the next row and takes that row's and that column's values; Arrow Up from the first item of a row's first sub-group does the same the other way, into the end of the previous row
