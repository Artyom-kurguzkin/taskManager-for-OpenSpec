## MODIFIED Requirements

### Requirement: Column header actions
A plain click on a board column header SHALL select that header alone (it shows selected like a swimlane header; the arrow keys and a drag then move it), and SHALL NOT open its menu; the second click of a double-click keeps it selected rather than toggling it off. Shift / Ctrl / ⌘-click SHALL add the header to the selection or remove it. A double-click on the header, or Enter / Space on the focused header, SHALL open a menu with: add a work item in this column, select all cards in the column, hide the column, and (for features created from the board) delete the feature.

#### Scenario: Click selects, double-click opens
- **WHEN** the user clicks the Backlog header once
- **THEN** the header is outlined as selected and no menu opens
- **WHEN** the user double-clicks the Backlog header
- **THEN** its menu opens with "+ Add work item here", "Select all in column" and "Hide column", and the header stays selected

#### Scenario: Add from header
- **WHEN** the user picks "Add work item here" on the Blocked column
- **THEN** a new change is created with status Blocked and its detail page opens
