## MODIFIED Requirements

### Requirement: Every pane finds its way back to the board
A new browser view from the command palette SHALL open on the board. Each pane SHALL keep its own way back: Back (the page's Back button or Esc) SHALL return the pane to the address it showed before, and to the board when it has none, whatever panes were opened, swapped or closed. On a work item's page, Back and Esc SHALL always return the pane to the browser in the layout the pane last showed (the list view when the pane was opened from the browser with Open in new pane), never to another work item or a chat.

#### Scenario: After swapping two panes and closing the first, Back in the remaining pane shows the board and a new browser view opens on the board
- **WHEN** the user opens a second pane, opens a work item from its board in the first pane, swaps the two panes and closes the board pane
- **THEN** a new browser view opens on the board, and Back in the remaining work item pane shows the board

#### Scenario: Esc on a work item reached from another item returns to the browser
- **WHEN** a pane showed the board, then one work item, then another work item, and the user presses Esc on the second
- **THEN** the pane shows the browser in the layout it last had, not the first work item

#### Scenario: Esc on a work item in a pane that showed a chat returns to the browser
- **WHEN** a pane that showed a chat is navigated to a work item and the user presses Esc
- **THEN** the pane shows the browser, not the chat

#### Scenario: Esc on a work item opened with Open in new pane shows the list
- **WHEN** the user opens a work item from the board with Open in new pane and presses Esc on its page
- **THEN** that pane shows the browser in list view, and the pane it was opened from keeps its own view
