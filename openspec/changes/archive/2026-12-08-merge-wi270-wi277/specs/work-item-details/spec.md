## ADDED Requirements

### Requirement: One Details component for the item page and the examine panel
The work item's Details SHALL be one component, drawn in the side menu's Details section on the item page and in the examine panel beside the board, list or calendar, with the same fields and the same editors in both. The examine panel SHALL show every field the item page's Details shows, also the ones the view beside it already shows by its columns, rows, colour or a filter. A field changed in the examine panel SHALL be written to the work item with one write.

#### Scenario: The feature is edited from the board
- **WHEN** the menu is expanded and the user examines a card whose item is in feature Exports
- **THEN** the panel shows the item's Details (feature, contributors, status, priority, label, dates, since, updated, last commit) with Exports in the same feature dropdown the item page has, and a change there moves the item to the picked feature

#### Scenario: Fields the board already shows stay in the panel
- **WHEN** the board is grouped by status, its rows are the priority, it is coloured by feature and filtered to contributor alice, and the user examines a card
- **THEN** the panel shows the same fields as the item's page Details, feature, contributors, status, priority and label among them, each editable

#### Scenario: A contributor is removed from the examine panel
- **WHEN** the user clicks a contributor chip in the examined item's Details
- **THEN** the work item no longer lists that contributor and the panel shows the change

### Requirement: Details end with a Summary section
The Details SHALL end with a Summary section behind a dashed divider: counts of notes and bugs, a 14-day sparkline of the item's feed entries per day, and the work items that wait on it and the ones it waits on, each as a link to that item (#wi<id> and its title), or none. In the examine panel the Subtasks section SHALL follow behind another divider.

#### Scenario: The item page shows the sparkline
- **WHEN** a work item's page is open with the side menu expanded
- **THEN** its Details section ends with a Summary heading behind a divider and the 14-day activity sparkline

#### Scenario: The waiting rows link to their items
- **WHEN** a work item is waited on by #wi7 "Export CSV" and waits on #wi9
- **THEN** its Summary's "waiting on it" row links to item/7 as "#wi7 Export CSV", its "it waits on" row links to item/9, and a row with nothing in it reads none

#### Scenario: Sections in the examine panel
- **WHEN** a work item is examined
- **THEN** the panel shows its fields, then Summary and Subtasks, each behind a divider

### Requirement: The examine panel has no Open or Done links
The examine panel SHALL offer no Open or Done links, because a work item is opened by a double click on it. Its Subtasks section SHALL keep the All subtasks on the board link.

#### Scenario: Opening from the panel
- **WHEN** a work item is examined in the side menu
- **THEN** the panel shows no Open and no Done link, and the All subtasks on the board link remains

### Requirement: Both side menus start collapsed
On a fresh settings file the left side menu SHALL start collapsed. The right menu SHALL start hidden even when it holds sections: it is drawn only while a section is dragged to it, after Ctrl+Shift+> shows it, or after a section is dropped on it. A saved choice SHALL win over this default.

#### Scenario: Fresh start
- **WHEN** the user starts the app with no settings file
- **THEN** the left menu is folded and the right menu is not drawn

#### Scenario: Right menu holds a section at start
- **WHEN** the user starts the app and the saved settings put a section (Days) on the right menu
- **THEN** the left menu is folded and the right menu is not drawn until Ctrl+Shift+> or a drop of a section on it shows it
