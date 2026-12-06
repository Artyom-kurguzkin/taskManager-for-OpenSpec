## ADDED Requirements

### Requirement: Every pane finds its way back to the board
A new browser view from the command palette SHALL open on the board. Each pane SHALL keep its own way back: Back (the page's Back button or Esc) SHALL return the pane to the address it showed before, and to the board when it has none, whatever panes were opened, swapped or closed.

#### Scenario: After swapping two panes and closing the first, Back in the remaining pane shows the board and a new browser view opens on the board
- **WHEN** the user opens a second pane, opens a work item from its board in the first pane, swaps the two panes and closes the board pane
- **THEN** a new browser view opens on the board, and Back in the remaining work item pane shows the board
