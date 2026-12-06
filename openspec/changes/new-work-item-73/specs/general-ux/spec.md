## ADDED Requirements

### Requirement: Each pane keeps its own board options
Each browser pane SHALL keep its own board options (view, columns, rows, colour, sort, filters, hidden columns, card properties, calendar resolution and spot); changing one in a pane SHALL leave every other pane as it was. A pane with none yet SHALL start from the repository's saved ones, a split pane SHALL copy the tracked pane's, and a new browser view SHALL copy them but open on the Board. They SHALL be saved with the pane layout and restored at start.

#### Scenario: Two panes on two views
- **WHEN** the user has the Calendar in one pane, opens a new browser view and chooses List in it
- **THEN** the new pane shows the List and the first pane still shows the Calendar

#### Scenario: A grouping and a filter in one pane
- **WHEN** two panes show the same repository and the user groups the columns by feature and adds a status filter in the tracked one
- **THEN** the other pane keeps its grouping and has no status filter

#### Scenario: A new browser view copies the options but opens on the board
- **WHEN** the tracked pane shows the Calendar grouped by label and the user opens a Browser view from the command palette
- **THEN** the new pane shows the Board grouped by label

#### Scenario: A split pane copies the options
- **WHEN** the user splits a pane that shows the Calendar grouped by label
- **THEN** the new pane shows the Calendar grouped by label

#### Scenario: Options survive a restart
- **WHEN** one pane was grouped by label and another by priority with a status filter, and the app is started again
- **THEN** the panes come back in that order, each with its own grouping and filter
