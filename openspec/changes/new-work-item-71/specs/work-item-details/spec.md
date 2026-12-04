## ADDED Requirements

### Requirement: One Details component for the item page and the examine panel
The work item's Details SHALL be one component, drawn in the side menu's Details section on the item page and in the examine panel beside the board, list or calendar, with the same editors in both. A field changed in the examine panel SHALL be written to the work item with one write. The examine panel SHALL leave out the fields the view beside it already shows, as before.

#### Scenario: The feature is edited from the board
- **WHEN** the menu is expanded and the user examines a card whose item is in feature Exports, with nothing arranged by feature
- **THEN** the panel shows the item's Details (feature, contributors, status, priority, label, dates, since, updated, last commit) with Exports in the same feature dropdown the item page has, and a change there moves the item to the picked feature

#### Scenario: A contributor is removed from the examine panel
- **WHEN** the user clicks a contributor chip in the examined item's Details
- **THEN** the work item no longer lists that contributor and the panel shows the change

### Requirement: Details end with a Summary section
The Details SHALL end with a Summary section behind a dashed divider: counts of notes and bugs, a 14-day sparkline of the item's feed entries per day, and what waits on it and what it waits on. In the examine panel the Subtasks section SHALL follow behind another divider.

#### Scenario: The item page shows the sparkline
- **WHEN** a work item's page is open with the side menu expanded
- **THEN** its Details section ends with a Summary heading behind a divider and the 14-day activity sparkline

#### Scenario: Sections in the examine panel
- **WHEN** a work item is examined
- **THEN** the panel shows its fields, then Summary and Subtasks, each behind a divider