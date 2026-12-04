## ADDED Requirements

### Requirement: Shift+click selects a range
In the board, list and calendar views Ctrl+click SHALL add an item to the selection or remove it and make it the anchor (as a plain click does); Shift+click SHALL add every item from the anchor to the clicked one, in the order the view shows, keeping the anchor. With no range (no anchor, another project, another board row) Shift+click SHALL toggle the one item.

#### Scenario: Board, one column
- WHEN cards 1, 2, 3, 4 are in one column, 2 is the anchor and the user Shift+clicks 4
- THEN 2, 3 and 4 are selected

#### Scenario: Board grouped by rows, across columns
- WHEN the board is grouped by rows, the anchor is in a row's first column and the user Shift+clicks a card of the same row in its third column
- THEN the row's cards from the anchor through the second column up to the clicked card are selected, left to right in display order, and nothing from other rows
- WHEN the clicked card is in another row
- THEN only that card is added

#### Scenario: Board without rows, across columns
- WHEN the board has no rows, the anchor is second in column A and the user Shift+clicks the first card of column C
- THEN the anchor through the end of column A, all of column B and the clicked card are selected

#### Scenario: List
- WHEN the user Shift+clicks a row with an anchor row selected
- THEN the rows between them, in the order the grid shows (after its sorts and filters), are selected

#### Scenario: Calendar
- WHEN the user Shift+clicks a bar with an anchor bar selected
- THEN the dated items between them in date order (start day, then end day) are selected

### Requirement: Selection bar needs two items
The bar at the bottom of the board (count, Merge, Hide, Clear) SHALL be shown only while two or more items are selected; with one item selected, or none, there SHALL be no bar.

#### Scenario: Selection bar: shown only while two or more items are selected
- WHEN the user selects one card
- THEN no bar is shown
- WHEN a second card is added with Ctrl+click
- THEN the bar shows "2 selected" with Merge
- WHEN the second card is removed again
- THEN the bar goes
