## MODIFIED Requirements

### Requirement: Collapsible menu sections
The expanded side menu SHALL group the view's options in three sections, Organise (sort, columns or groups, rows or subgroups, colour, legend), Filters (contributor, period, changed) and Hidden. On a work item, the Worklog block's Days list and the Outline SHALL be sections too. Each header SHALL be a click target with a chevron that folds the section, and every section SHALL be folded until the user opens it; the sections the user opened SHALL be saved in the user settings. The Worklog block's filters and its Add entry button SHALL stay outside any fold.

#### Scenario: Sections start folded and are remembered
- **WHEN** the user expands the menu for the first time and opens Filters
- **THEN** Organise and Hidden stay folded, and Filters is open again the next time the menu is shown, in any project

#### Scenario: A work item's sections start folded
- **WHEN** the user opens a work item with the menu expanded on a fresh settings file
- **THEN** Days and Outline show only their headers, Add entry is shown, and after the user opens Days it is open again the next time the app starts, while Outline stays folded

### Requirement: Examine a work item from the menu
With the side menu expanded, a plain click on a work item's card or list row SHALL examine it instead of opening it. Only one work item SHALL be examined at a time, and the menu SHALL show its metadata and counts in place of Organise, Filters and Hidden. The metadata SHALL be its id, feature, status, priority, label, contributors, start, due and updated day, leaving out each field the view already shows for every item by its columns, rows or groups, its colour, a person picked in the contributor filter or a category filtered to one value (the same rule by which the list leaves out such columns). In place of a count of open subtasks the menu SHALL show a sparkline of the item's feed entries (events and notes) per day over the last 14 days.

#### Scenario: Examine, then open
- **WHEN** the menu is expanded and the user clicks a card once
- **THEN** the card has a yellow shadow, the menu shows its feature, status, priority, label, contributors, dates, counts of notes, bugs and dependencies and its 14-day activity sparkline, and the item is not opened
- **WHEN** the user clicks the same card again
- **THEN** the item's page opens

#### Scenario: Fields the view already shows are left out
- **WHEN** the board has status columns, is coloured by feature and filtered to one contributor, and the user examines a card
- **THEN** the menu shows no status, feature or contributors line, and still shows priority, label, start, due and updated

#### Scenario: Nothing arranged
- **WHEN** columns, rows and colour are none and no filter is set
- **THEN** the examined item shows its id, updated, start, due, contributors, priority, feature, status and label

#### Scenario: Dependents and dependencies are marked
- **WHEN** an item is examined that another item waits on and that itself waits on a third
- **THEN** the waiting item has a red shadow and the third a blue one

#### Scenario: Click elsewhere
- **WHEN** an item is examined and the user clicks anywhere that is not a work item, collapses the menu or navigates away
- **THEN** no item is examined and the menu shows its sections again

#### Scenario: Collapsed menu, selection
- **WHEN** the menu is collapsed and the user clicks a card, or the user Shift-clicks a card with the menu expanded
- **THEN** the card opens, or is selected, as before
