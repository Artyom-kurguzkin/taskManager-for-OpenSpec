## ADDED Requirements

### Requirement: A field the view arranges by is not repeated on each item
In the board, list and calendar views, a field used for the board columns, rows, list groups or subgroups, or the colour SHALL NOT be shown again on each item: not as a list column, not on a card, not on a calendar bar. The work item page and the examine panel SHALL keep showing every field.

#### Scenario: List coloured by status
- **WHEN** the list is coloured by status
- **THEN** the list has no Status column

#### Scenario: Board columns by status and rows by feature
- **WHEN** the board's columns are by status and its rows by feature
- **THEN** no card shows its status or its feature

#### Scenario: Nothing arranged by a field
- **WHEN** no grouping, rows or colour use label
- **THEN** the label still shows on items
