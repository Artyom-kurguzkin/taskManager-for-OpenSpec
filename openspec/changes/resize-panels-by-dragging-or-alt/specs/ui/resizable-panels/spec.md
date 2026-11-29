## ADDED Requirements

### Requirement: Panels are resizable
The side menu, the right panel and each split pane SHALL be resizable by dragging the border between two panels and by Alt+] (grow) and Alt+[ (shrink) on the panel that holds focus. A double-click on a border SHALL restore the default sizes of its two panels. Sizes SHALL stay within each panel's limits. The menu and right panel widths SHALL be saved in the settings.

#### Scenario: Drag the border between two panes
- **WHEN** two panes are open and the user drags the border between them 100px to the right
- **THEN** the left pane is 100px wider and the right pane 100px narrower

#### Scenario: Grow the focused panel from the keyboard
- **WHEN** focus is in the side menu and the user presses Alt+]
- **THEN** the side menu is 32px wider

#### Scenario: Width kept after a restart
- **WHEN** the user widens the side menu and restarts the app
- **THEN** the side menu opens at the width it was given
