## ADDED Requirements

### Requirement: Work item details in the side menu
The work item page SHALL show the item's fields (feature, contributors, status, priority, label, dates, the day it entered its status, the last commit) in a collapsible Details section of the expanded side menu instead of in the page header, on both the Worklog and the Linked tasks tabs, editable with the same controls. The section SHALL fold while the top of the feed is scrolled out of view and SHALL unfold when it is back in view, unless the user folded the section by hand.

#### Scenario: Fields in the menu
- **WHEN** a work item page is open and the side menu is expanded
- **THEN** the side menu shows a Details section with the item's fields
- **AND** the page header shows the number and the title but not the fields

#### Scenario: Both tabs
- **WHEN** the user switches the page to the Linked tasks tab
- **THEN** the Details section stays in the side menu

#### Scenario: Editing from the menu
- **WHEN** the user changes a field in the Details section (for example removes a contributor)
- **THEN** the change is written to the work item and the section shows it

#### Scenario: Scrolling folds the section
- **WHEN** the feed is scrolled so its top is out of view
- **THEN** the Details section folds, and the saved fold choice is unchanged
- **WHEN** the feed is scrolled back so its top is in view
- **THEN** the Details section unfolds

#### Scenario: Folded by hand stays folded
- **WHEN** the user folds the Details section and the feed then scrolls away from its top and back
- **THEN** the section stays folded

#### Scenario: Opening what the scroll folded
- **WHEN** the scroll folded the section and the user clicks its header
- **THEN** the section unfolds and stays open until the feed next leaves its top
