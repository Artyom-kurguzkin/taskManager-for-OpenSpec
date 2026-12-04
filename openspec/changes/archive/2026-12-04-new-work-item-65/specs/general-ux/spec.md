## ADDED Requirements

### Requirement: The project chooser takes the keyboard like a popup menu
The "New work item in…" project chooser SHALL take the keyboard as every popup menu does: it SHALL open with the first project focused; Up/Down and Tab/Shift+Tab SHALL move, wrapping; Enter SHALL pick the focused project; Esc SHALL cancel and create nothing.

#### Scenario: The New work item in… project chooser opens with the first project focused; Up/Down and Tab move, Enter picks, Esc cancels
- **WHEN** the user opens New work item with several projects open, presses Up, Down, Tab and Enter, and opens it again and presses Esc
- **THEN** the first project has the focus, Up wraps to the last, Tab moves to the second, Enter creates the item there, and Esc closes the chooser with nothing created
