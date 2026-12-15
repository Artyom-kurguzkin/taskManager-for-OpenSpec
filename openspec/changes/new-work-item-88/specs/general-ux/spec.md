## ADDED Requirements

### Requirement: A project can give a value of a colour field a colour of its own
A project SHALL let each value of the colour fields (status, label, priority, feature, contributor) take a palette colour of its own, saved in the project's `openspec/config.yaml`, and every view and chart that draws the value SHALL use it. Only palette colours are offered.

#### Scenario: A status is given a colour in Settings
- **WHEN** the owner clicks the swatch of the Blocked status in Settings and picks a palette colour
- **THEN** the choice is saved for that project and Blocked is drawn in that colour on the board, in the list, in the calendar and in the charts

#### Scenario: A value is recoloured from the legend
- **WHEN** the board is coloured by label and the owner clicks the swatch of "bug" in the side menu's legend and picks a palette colour
- **THEN** every card, list row and calendar bar of that label wears the colour, and the legend shows it

#### Scenario: Colours belong to the project
- **WHEN** one project gives a status a colour and another project is opened
- **THEN** the other project still draws that status with its own colour

#### Scenario: Several projects on one board
- **WHEN** a board shows two projects that colour the same label differently
- **THEN** each card wears its own project's colour, on its band and on its label tag

#### Scenario: A renamed status keeps its colour
- **WHEN** a status with a colour of its own is renamed
- **THEN** the new name has that colour and the old name has none

### Requirement: Default takes a colour override away
The colour menu of a value SHALL end with "Default", which removes the project's override of that value so that it is drawn with its own colour again.

#### Scenario: Default is picked
- **WHEN** the owner picks "Default" in the colour menu of a value that has an override
- **THEN** the override is removed from the project's config and the value has its own colour again
