## ADDED Requirements

### Requirement: Split panes are always visible or listed
The window SHALL show as many panes side by side as its width fits, at least one. A split SHALL be refused with a message when no further pane fits. Panes that do not fit SHALL be listed as tabs above the panes, and a click on a tab SHALL make that pane active and visible.

#### Scenario: Split in a window that fits two panes
- **WHEN** the window fits two panes and the user presses Alt+backslash
- **THEN** two panes are shown side by side

#### Scenario: Split in a window that fits only one pane
- **WHEN** the window fits one pane and the user presses Alt+backslash
- **THEN** no pane is added and a message says the window is too narrow

#### Scenario: Window shrinks below the panes open
- **WHEN** three panes are open and the window shrinks to fit two
- **THEN** two panes are shown, including the active one, and a tab strip lists all three
- **AND** a click on the third tab shows that pane and makes it active
