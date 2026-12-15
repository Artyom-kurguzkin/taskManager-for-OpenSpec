## ADDED Requirements

### Requirement: Menu entries end with their letter keys
Every entry of the side menu (New work item, Settings, the repository and layout buttons, the Organise, Filters and Worklog rows and the section headings) SHALL end with its key in brackets, such as "+ New work item [ne]". Typing it while the cursor is not in a text field, text area or editable area SHALL press the entry. Work items in the browser SHALL have no keys.

#### Scenario: Entries show their keys
- **WHEN** the side menu is expanded with Organise and Filters open
- **THEN** New work item, Settings, sort by, columns, rows, colour, cards, contributor, period, commit, changed, filter by category, compact cards and each section heading end with a key of letters only, and no card or row of the browser has one

#### Scenario: Typing a key presses the entry
- **WHEN** the cursor is not in a field and the user types the letters of a key
- **THEN** the entry is pressed, a key that a longer key continues waits a second for more letters, and letters that name no key do nothing

#### Scenario: Typing in a field is the field's
- **WHEN** the cursor is in a text box, text area or the markdown editor, or a popup list or dialog is open
- **THEN** the typed letters go to it and no side menu entry is pressed

#### Scenario: The same keys on every run
- **WHEN** the app is started again with the same entries in the menu
- **THEN** every entry has the key it had

#### Scenario: An entry in another pane makes it active
- **WHEN** the key typed belongs to an entry inside a pane that is not the active one (no yellow dot)
- **THEN** that pane becomes the active one and then the entry is pressed

### Requirement: Every control of the side menus has a key
Every control of a side menu that has a fixed text SHALL end its label with a key: the Details fields of a work item (feature, contributors, status, priority, label, dates), the worklog's kind pills, who and Show all days, the settings pages' outline, a chat's event types, search and New chat, and the examined item's All subtasks link. The key SHALL open the field's dropdown or picker, press the pill or button, or put the cursor in the text box. Read-only lines SHALL have none.

#### Scenario: Details fields have keys
- **WHEN** a work item's page is open with its Details section
- **THEN** feature, contributors, status, priority, label and dates each end with a key of letters, the lines in status since, updated and last commit have none, and typing a field's key opens its dropdown or picker

#### Scenario: A page has its own list of keys
- **WHEN** the menu tracks a work item, an examined item, a chat or a settings page
- **THEN** its entries have keys worked out over the fixed list of that page's entries, the same on every run, so no two entries shown together share a key

#### Scenario: The search box takes the cursor
- **WHEN** a chat pane is tracked and the user types the search key outside a field
- **THEN** the cursor is in the search box and the letters typed after it go to the box

### Requirement: Red fills carry black text
A control or mark filled with red (New work item, Add entry, the error bar, the window's close button, the prompt strip's marks) SHALL carry the dark on-fill text colour in every theme, never white or grey; its icon and its letter key SHALL take that colour.

#### Scenario: The key on a red button
- **WHEN** the Add entry or New work item button is shown
- **THEN** its text, icon and key are in the same black, and the key has no grey or dimming of its own

### Requirement: Menu keys are stable and avoid digits
A side menu entry's key SHALL be worked out from the text of every entry the side menus can show, folded or not, so it is the same on every run and folding never changes another entry's key. Keys SHALL avoid digits: a digit SHALL be used only where letters alone cannot tell entries apart.

#### Scenario: Folding keeps the keys
- **WHEN** a menu section is folded or opened
- **THEN** every other entry keeps its key

#### Scenario: Digits only as a last resort
- **WHEN** a list holds Opus 5, Opus 5.5, Sonnet 5, Sonnet 5.5 and Fable 5
- **THEN** every entry has a key, Opus 5, Sonnet 5 and Fable 5 have letters only, and a digit appears only in the keys of the entries a number alone tells apart

### Requirement: Menu letter labels can be switched off
The General tab of the Settings page SHALL have a Menu letter labels row, on for a new user. While it is off no menu SHALL show a key and typing letters SHALL press no side menu entry; the popup lists keep their keys while open. It SHALL replace the old keyboard hints setting: F SHALL be an ordinary key and no hint badges SHALL show.

#### Scenario: Switched off
- **WHEN** the user unticks Menu letter labels
- **THEN** the side menu and the popup lists show no keys, typing a letter outside a field does nothing, and ticking it again brings the keys back

#### Scenario: F is an ordinary key
- **WHEN** the user presses F outside a text field
- **THEN** no badges appear on any element

## MODIFIED Requirements

### Requirement: Settings are grouped under a few headings
The Settings page SHALL group its rows under a few section headings, each carrying the id the outline jumps to; every setting SHALL stay a table row of its group.

#### Scenario: General's groups
- **WHEN** the General tab is shown
- **THEN** its rows sit under the headings You & appearance (name, theme, menu letter labels), Editor & repositories (external editor, open another repository, rebuild index), Files & logs (user settings, logs folder) and Agents & updates (agents over MCP, version)

#### Scenario: A project's groups
- **WHEN** a project's tab is shown
- **THEN** its rows sit under the headings Folders (Location, Plans, Images), Storage & sync and Statuses, in that order

### Requirement: Shortcuts can be changed in Settings
The General tab of the Settings page SHALL have a Shortcuts row listing every keyboard shortcut with its chord, written as the app writes it elsewhere (Ctrl+N, Ctrl+Shift+<, Alt+\). A click on a chord SHALL take the next key pressed as the new chord, saved in the user settings on this computer and applied at once in every window; the side menu's hints SHALL show the chord as set.

#### Scenario: The Shortcuts row lists the defaults
- **WHEN** the user opens Settings, General, with no shortcut changed
- **THEN** every action (open a pane beside this one, open a new window, close the pane, move and track panes, fold the side menu, show the right menu, add entry / new work item, next and previous tab, widen and narrow the panel) is listed with its default chord (Add entry / New work item: Ctrl+N; Fold or expand the side menu: Ctrl+Shift+<; Open a pane beside this one: Alt+\), nothing is flagged and Reset to defaults is disabled

#### Scenario: A key rebinds an action
- **WHEN** the user clicks the chord of Close the pane and presses Ctrl+Shift+Q
- **THEN** the row shows Ctrl+Shift+Q, Ctrl+Shift+Q closes the pane and Ctrl+W no longer does, in this and every other window, and only that change is in the user settings

#### Scenario: Esc keeps and Backspace resets
- **WHEN** the user clicks a chord and presses Esc, or clicks it and presses Backspace
- **THEN** after Esc the chord is as it was; after Backspace it is the default again

#### Scenario: A conflict is flagged
- **WHEN** two actions have the same chord
- **THEN** both rows say which other action shares it, the first in the list takes the key, and Reset to defaults clears every change

#### Scenario: The hints follow the chord
- **WHEN** Add entry / New work item is bound to Ctrl+Shift+N
- **THEN** the side menu's New work item and Add entry hints read (Ctrl+Shift+N)
