## ADDED Requirements

### Requirement: Uncommitted changes are marked in every view
The board, the list and the calendar SHALL mark a work item whose files have changes that are not committed with the same dot and the hint "Uncommitted changes", taken from the same set: on the card's title, at the left of the list's row, and before the number of the calendar's item row.

#### Scenario: Changed item in the list
- **WHEN** a work item has changes since the last commit and the list view is open
- **THEN** its row shows the dot with the hint "Uncommitted changes" and the rows of committed items show none

#### Scenario: Changed item in the calendar
- **WHEN** a work item has changes since the last commit and the calendar view is open
- **THEN** its row in the items column shows the dot before its number and the rows of committed items show none
