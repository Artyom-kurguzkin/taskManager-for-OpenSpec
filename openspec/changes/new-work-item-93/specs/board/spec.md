## ADDED Requirements

### Requirement: Arrow keys move the selection in the board, the list and the calendar
The browser SHALL move the selection with the arrow keys by one rule in the board, the list and the calendar: Up and Down select the neighbouring item (the board within its column, the list and the calendar through their groups read as one run) and, on the board, Left and Right select the nearest item of the next column that has any, at the same height. With several items selected a bare arrow SHALL keep only the outermost one in its direction. An arrow SHALL change no item.

#### Scenario: One item selected
- **WHEN** one item is selected and the user presses Down
- **THEN** the item below it is the only one selected and nothing is written

#### Scenario: Several items selected
- **WHEN** several items are selected and the user presses Up
- **THEN** only the topmost of them stays selected

#### Scenario: Board sideways
- **WHEN** a board card is selected and the user presses Right
- **THEN** the card at the same height in the next column that has cards is selected, or that column's last card when it is shorter

#### Scenario: End of the run
- **WHEN** the selected item is the last one in the direction of the arrow
- **THEN** the selection does not change

### Requirement: Shift and arrow extend the selection, Shift and click toggle one item
The browser SHALL extend the selection with Shift+arrow from an anchor, as file managers do: the item selected first is the anchor, each Shift+arrow moves the active end to its neighbour, and the items from the anchor to the active end are selected (on the board the rectangle between them), so going back toward the anchor SHALL shrink it. Shift+click SHALL add an item or take it out, and SHALL NOT select a range.

#### Scenario: Extending
- **WHEN** one item is selected and the user presses Shift+Down twice
- **THEN** that item and the two below it are selected

#### Scenario: Shrinking back
- **WHEN** the user then presses Shift+Up
- **THEN** the lowest of the three lets go and the anchor and the item below it stay selected

#### Scenario: Toggling
- **WHEN** the user Shift+clicks an unselected item, then Shift+clicks it again
- **THEN** it joins the selection and then leaves it, and the items between it and the others are not selected

### Requirement: Alt+Shift and arrow move the selected items
The browser SHALL move the selected items with Alt+Shift+arrow, together when several are selected: on the board Up and Down reorder them and Left and Right change their column; in the list Up and Down reorder them; in the calendar Up and Down reorder them and Left and Right shift their start and due dates by one grid division of the calendar's current resolution, keeping each item's length. The list SHALL NOT move items sideways.

#### Scenario: Reordering
- **WHEN** an item is selected and the user presses Alt+Shift+Down
- **THEN** the item moves one place down and stays selected

#### Scenario: Calendar sideways
- **WHEN** a dated item is selected in the calendar at the week resolution and the user presses Alt+Shift+Right
- **THEN** its start and due dates are each seven days later

#### Scenario: Board sideways
- **WHEN** a card is selected and the user presses Alt+Shift+Right
- **THEN** the card moves into the next column

### Requirement: Enter opens the selected item's menu
The browser SHALL open a menu at the selected item when Enter is pressed with exactly one item selected, in the board, the list and the calendar, offering Open here, Open in new pane and Open in new window. A click on the one selected item SHALL still open it.

#### Scenario: Enter on a selected item
- **WHEN** one item is selected and the user presses Enter
- **THEN** a menu with Open here, Open in new pane and Open in new window appears and the item stays selected

#### Scenario: Several selected
- **WHEN** two items are selected and the user presses Enter
- **THEN** no menu opens

### Requirement: Browser keys leave typing alone
The browser SHALL NOT act on arrow keys or Enter that were pressed in a text field, a picker's filter, a menu or another control outside the view, and SHALL NOT act on Alt+arrow or Ctrl+arrow.

#### Scenario: Typing in a field
- **WHEN** the cursor is in a text field of the view and the user presses an arrow key
- **THEN** the selection and the items do not change
