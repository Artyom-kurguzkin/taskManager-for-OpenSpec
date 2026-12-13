## ADDED Requirements

### Requirement: Ctrl +/- zoom the region under the mouse
Ctrl+= (and Ctrl++), Ctrl+- and Ctrl+0 SHALL zoom in, zoom out and reset only the region under the mouse pointer: one pane, the side menu or the right menu; with the pointer outside the window they SHALL act on the tracked pane. The levels SHALL go from 50% to 200% in the browser's steps, a toast SHALL name the region and its level, and the web view's own whole-window zoom SHALL stay at 100%. The keys SHALL be shortcuts the user can change in Settings.

#### Scenario: Zooming one pane
- **WHEN** the pointer is over pane 1 and the user presses Ctrl+= twice
- **THEN** pane 1's content is drawn at 125%, pane 2 and the menus are unchanged, and a toast says "Pane 1: 125%"

#### Scenario: Zooming the side menu
- **WHEN** the pointer is over the side menu and the user presses Ctrl+-
- **THEN** only the side menu shrinks to 90% and the panes take the freed width

#### Scenario: Reset and limits
- **WHEN** the user presses Ctrl+0 over a zoomed pane, or Ctrl+= over a pane at 200%
- **THEN** the pane goes back to 100%, or stays at 200%

### Requirement: Zoom levels are kept
A pane's zoom level SHALL be saved with the pane layout and restored at start, and a pane opened by splitting SHALL take the zoom of the pane it splits; a new browser view SHALL start at 100%. The side menu's and the right menu's levels SHALL be saved per computer. A saved level outside 50–200% SHALL be read inside those limits.

#### Scenario: Restart
- **WHEN** the app is restarted after pane 2 was zoomed to 80% and the side menu to 90%
- **THEN** pane 2 opens at 80% and the side menu at 90%

### Requirement: Pointer work lands right in a zoomed pane
Dragging a calendar bar, a board card, a list row or a splitter inside a zoomed pane or menu SHALL move it by the distance the pointer moved on screen, at any zoom level.

#### Scenario: Calendar bar at 200%
- **WHEN** the calendar pane is at 200% and the user drags a bar two day-columns to the right
- **THEN** the item's start and due dates move by two days
