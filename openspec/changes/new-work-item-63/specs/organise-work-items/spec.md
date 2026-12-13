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
In the calendar, Arrow Up and Arrow Down SHALL move the selected items one place up or down in their group through the same code and the same saved manual order as the list's arrow keys, and at a group's edge into the neighbouring group as the list does; Arrow Left and Arrow Right SHALL keep scrolling the timeline.

#### Scenario: Move down
- **WHEN** one item is selected in a calendar group and the owner presses Arrow Down
- **THEN** the item swaps places with the one below it, stays selected, and the order is kept as the list keeps it (sort by my order)

#### Scenario: Sideways
- **WHEN** an item is selected in the calendar and the owner presses Arrow Right
- **THEN** nothing moves and the timeline scrolls as without a selection
