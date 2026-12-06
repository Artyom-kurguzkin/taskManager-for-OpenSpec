## MODIFIED Requirements

### Requirement: Card contents
An expanded card SHALL show its title band, its feature as a chip (its status instead when grouped by feature), a plain meta row `<date> · <contributors> · <done>/<total>` (the count only when the item has subtasks), and its tags: the label filled with the label's colour, the due date, and warnings; never a priority tag. A property SHALL be left off when the Organise menu's cards picker has it off (all on by default) or the board's columns, rows or colour already show it.

#### Scenario: Features on cards
- **WHEN** the board is sorted by feature and a card is linked to Board
- **THEN** its expanded form shows a "Board" chip

#### Scenario: Meta row and label
- **WHEN** a card's work item has 2 of 4 subtasks done, was updated on 5 Nov by Artyom and is labelled feature
- **THEN** the meta row reads `5 Nov · Artyom · 2/4` with no icons, and the label tag is filled sky blue

#### Scenario: No subtask count
- **WHEN** a card's work item has no subtasks
- **THEN** the meta row ends with the contributors and shows no count

#### Scenario: One count on the card and the item page
- **WHEN** a work item has two subtasks (one done), an unresolved bug that is no subtask, and a bug promoted to one of the subtasks
- **THEN** its card reads "1/3 subtasks" and its Linked tasks reads "1 of 3 done"

#### Scenario: A property shown by the board is left off the card
- **WHEN** the board's columns are the label and its rows the contributors
- **THEN** a card shows neither its label tag nor its contributors

#### Scenario: A property picked off in the cards menu
- **WHEN** the user picks contributors off in the cards menu of the Organise section
- **THEN** no expanded card shows its contributors, the other properties stay, and the choice is saved with the board's view options