## ADDED Requirements

### Requirement: No window bar; the window buttons show on hover
The app SHALL draw no window bar: its content MUST start at the top of the window. Minimise, maximise or restore, and close SHALL sit in the top-right corner, drawn only while the pointer is over them or over the grip beside them, and MUST keep the system's snap layouts on maximise.

#### Scenario: The board starts at the top
- **WHEN** the app opens on the board
- **THEN** the board's column headers are at the top edge of the window and no title, icon or bar is drawn above them

#### Scenario: Hovering the corner shows the buttons
- **WHEN** the pointer moves over the top-right corner
- **THEN** the grip and the minimise, maximise and close buttons appear, and they hide again shortly after the pointer leaves

#### Scenario: The buttons work
- **WHEN** the user clicks minimise, maximise or close in the corner
- **THEN** the window minimises, maximises (restores when maximised) or closes, and hovering maximise shows the snap layouts

### Requirement: The grip moves the window
A grip left of the window buttons SHALL move the window with the system's own drag (snapping and drag-to-restore included); a double-click on it MUST maximise or restore the window. While not maximised, the top edge of the window SHALL resize it.

#### Scenario: Dragging the grip
- **WHEN** the user presses on the grip and moves the pointer
- **THEN** the window follows the pointer

#### Scenario: Double-clicking the grip
- **WHEN** the user double-clicks the grip
- **THEN** the window maximises, or restores when it was maximised

### Requirement: The corner is kept free
The page SHALL keep the top-right corner where the window buttons appear free of controls: header rows of the page at the window's right edge MUST end left of it, and a board's end MUST scroll clear of it.

#### Scenario: Item page
- **WHEN** a work item page is the rightmost page
- **THEN** its back and separate-window buttons sit left of the window buttons

#### Scenario: Calendar
- **WHEN** the calendar is the rightmost page
- **THEN** its Today button sits left of the window buttons

### Requirement: Hints in a footer that can be turned off
A control's hint SHALL show in a one-line footer at the bottom of the window while the control is hovered or focused. A Show hints setting, on for a new user, MUST remove the footer when turned off and be kept with the user's settings. The first start without the window bar SHALL say once in the footer where the window buttons are.

#### Scenario: Hovering a control
- **WHEN** the pointer is over a control that has a hint
- **THEN** the footer shows that hint

#### Scenario: Show hints off
- **WHEN** the user turns Show hints off in Settings
- **THEN** the footer is gone, its space goes to the app, and the choice is kept after a restart

#### Scenario: First start
- **WHEN** the app starts for the first time without the window bar
- **THEN** the footer says "Window buttons: top-right corner" while nothing is hovered, and not on later starts
