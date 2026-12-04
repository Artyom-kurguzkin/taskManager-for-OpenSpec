## ADDED Requirements

### Requirement: A right side menu takes the sections dragged to it
The window SHALL have a second side menu on its right edge. The user SHALL move a collapsible section of the side menu between the left and the right menu by dragging its header onto the other menu (HTML5 drag and drop).

#### Scenario: Dragging a section to the right
- **WHEN** the user drags the Days header from the left menu and drops it on the right menu
- **THEN** Days is drawn in the right menu and no longer in the left one, and it folds and opens there as before

#### Scenario: Back to the left
- **WHEN** the user drags a section of the right menu back onto the left menu
- **THEN** the section is drawn in the left menu again

### Requirement: The menu sides are saved per user
Which sections sit in the right menu SHALL be saved in the user settings and restored when the app starts.

#### Scenario: Restored at start
- **WHEN** the app starts with Filters saved in the right menu
- **THEN** the board's Filters section is drawn in the right menu and not in the left one

### Requirement: The right menu hides when empty
The right menu SHALL show its sections whether the left menu is expanded or the icon rail. It SHALL be hidden while it shows no section, except while a section header is being dragged or after Ctrl+Shift+> showed it, when it SHALL show as a drop target.

#### Scenario: Last section moved back
- **WHEN** the user drags the only section of the right menu back onto the left menu
- **THEN** the right menu is hidden

#### Scenario: A drag without a drop
- **WHEN** the user starts dragging a section header and lets go outside both menus
- **THEN** every section stays where it was and an empty right menu is hidden again

### Requirement: The command palette opens a new pane beside the tracked one
Alt+\ SHALL open the command palette, a plain list of Browser view, Search and Chat, Search disabled and marked not yet. It SHALL open with the first enabled option focused; Up/Down and Tab/Shift+Tab SHALL move over the enabled options, wrapping; Enter SHALL pick; Esc SHALL close it without opening a pane and give the focus back. A pick SHALL open a NEW pane right of the tracked pane, which the menu then tracks. Panes SHALL sit side by side, any number of them.

#### Scenario: A chat beside the tracked pane
- **WHEN** the user presses Alt+\ and picks Chat while the first of two browser views is tracked
- **THEN** a chat pane opens between the two browser views and the menu tracks it

#### Scenario: Search is a placeholder
- **WHEN** the command palette is open
- **THEN** Search is listed, disabled, with the words not yet

#### Scenario: By the keyboard
- **WHEN** the user presses Alt+\, then Down and Enter
- **THEN** Browser view had the focus on opening, Down moved it to Chat over the disabled Search, and Enter opened a chat pane

### Requirement: Every popup list takes the keyboard alike
Every popup menu (Add entry, Details, the board's, the worklog's and the chat's menus) and the chat's Settings tray SHALL open with their first enabled entry focused; Up/Down (Left/Right in the tray) and Tab/Shift+Tab SHALL move, wrapping and skipping disabled entries; Enter SHALL pick; Esc SHALL close and give the focus back. The tray SHALL open on the pointer over the label, the tray or a margin around them, and close 300 ms after the pointer left.

#### Scenario: Add entry
- **WHEN** the user opens Add entry without a test results file and presses Up twice
- **THEN** Note had the focus, then Link commit, then Link document, the disabled Link test skipped

#### Scenario: A missed pointer
- **WHEN** the pointer leaves the open tray and comes back within 300 ms
- **THEN** the tray stays open

### Requirement: The tracked pane is marked and moved by the keyboard
With more than one pane, the pane the side menu tracks SHALL carry a yellow dot in its upper left corner. A click in a pane or Ctrl+Shift+Left / Right SHALL move the tracking to that pane or to the neighbour on that side. Ctrl+Alt+Left / Right SHALL swap the tracked pane with its neighbour on that side, the dot going with it. At the edge neither key SHALL change anything.

#### Scenario: Swapping
- **WHEN** the tracked pane is the third of three and the user presses Ctrl+Alt+Left
- **THEN** it trades places with the second pane and is still the tracked one

#### Scenario: Tracking
- **WHEN** the user presses Ctrl+Shift+Right
- **THEN** the yellow dot moves to the pane on the right and the side menu acts on it

### Requirement: The pane layout is saved per user
The panes' kinds (browser view or chat), their order and the widths the user dragged them to SHALL be saved in the user settings and restored when the app starts; the first browser view SHALL show the window's start address and be the tracked pane.

#### Scenario: Restored at start
- **WHEN** the app closed with two browser views and a chat pane, the borders dragged
- **THEN** it starts with two browser views and a chat pane in that order and with those widths

### Requirement: Ctrl+Shift+> shows or hides the right menu
Ctrl+Shift+> SHALL show the right menu when it is hidden and hide it when it is shown, whatever sections it holds. Shown while it holds no section, the right menu SHALL be empty with a `Drop a section here` target, so the user can drag sections into it. The key SHALL NOT open, track or close a pane; chat panes SHALL come from the command palette. The key SHALL work while the focus is in a text field.

#### Scenario: An empty right menu shown and hidden
- **WHEN** no section sits in the right menu and Ctrl+Shift+> is pressed, then pressed again
- **THEN** the right menu shows empty with the `Drop a section here` target, then it is hidden again, and no pane opens

#### Scenario: A section dropped on the shown menu
- **WHEN** the user has shown the empty right menu with Ctrl+Shift+> and drops the Days header on it
- **THEN** Days sits in the right menu and the menu stays shown

### Requirement: Hints in the window bar
The window bar SHALL be the app's own title bar: icon, title, hint, minimise, maximise, close; dragging it SHALL move the window, a double-click maximise or restore it. There SHALL be no tooltips: a hovered or focused control's hint SHALL show in the bar, one line. Hovering the maximise button SHALL show the Windows 11 snap layouts, Alt+Space SHALL open the window's system menu and Alt+F4 SHALL close the window. Every window of the app SHALL have this bar.

#### Scenario: Hovering a button
- **WHEN** the pointer rests on the menu's Settings button
- **THEN** the bar reads Settings, no tooltip opens, and it clears when the pointer leaves

#### Scenario: Snap layouts
- **WHEN** the pointer rests on the maximise button of the main or a separate window
- **THEN** the Windows 11 snap-layout flyout opens below it, the button is lit and the bar reads Maximise (Restore when maximised)

#### Scenario: The system menu
- **WHEN** the user presses Alt+Space
- **THEN** the window's system menu (Restore, Move, Size, Minimise, Maximise, Close) opens at the bar

### Requirement: The focused pane owns the keys
Arrow keys SHALL act on what has the keyboard focus: a menu, list, text field or other control gets them alone. Work items SHALL move by arrows only when the board or list pane itself has the focus.

#### Scenario: Menu in another pane
- **WHEN** the focus is in the chat settings page's menu and ArrowDown is pressed
- **THEN** the menu's selection moves and the board's selected item does not

## REMOVED Requirements

### Requirement: Ctrl+Shift+> opens a right panel
**Reason**: the chat is a pane like a browser view (#wi255 1.2); there is no right panel any more.
**Migration**: Alt+\ opens a chat pane (or any pane) through the command palette; Ctrl+Shift+> shows or hides the right menu (Requirement: Ctrl+Shift+> shows or hides the right menu).
