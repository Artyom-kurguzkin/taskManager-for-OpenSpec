## ADDED Requirements

### Requirement: No New work item button on the settings pages
The side menu SHALL NOT show the New work item button, nor the Ctrl+N target it carries, while the pane shows the Settings page or the chat settings page.

#### Scenario: On the settings pages the side menu has no New work item button
- **WHEN** a pane shows the Settings page or the chat settings page
- **THEN** the side menu has no New work item button and Ctrl+N has no target there

### Requirement: The settings pages' sections are the side menu's outline
While the pane shows the Settings page or the chat settings page, the side menu SHALL NOT show the Settings button and SHALL list the open page's sections instead, as jump links in the page's order; a click SHALL scroll the page to that section.

#### Scenario: On the settings pages the side menu shows the page's sections instead of the Settings button
- **WHEN** a pane shows the Settings page or the chat settings page with the side menu expanded
- **THEN** the side menu has no Settings button and lists one entry per section heading of the open page, in the page's order

#### Scenario: A click on a section of the settings outline scrolls to it
- **WHEN** the user clicks an entry of the settings outline
- **THEN** the page scrolls that section's heading into view

#### Scenario: The Settings tabs change the outline
- **WHEN** the user chooses a project's tab on the Settings page
- **THEN** the side menu lists that tab's sections and General's sections are not listed

### Requirement: Settings are grouped under a few headings
The Settings page SHALL group its rows under a few section headings, each carrying the id the outline jumps to; every setting SHALL stay a table row of its group.

#### Scenario: General's groups
- **WHEN** the General tab is shown
- **THEN** its rows sit under the headings You & appearance (name, theme, keyboard hints), Editor & repositories (external editor, open another repository, rebuild index), Files & logs (user settings, logs folder) and Agents & updates (agents over MCP, version)

#### Scenario: A project's groups
- **WHEN** a project's tab is shown
- **THEN** its rows sit under the headings Folders (Location, Plans, Images), Storage & sync and Statuses, in that order

### Requirement: Shortcuts can be changed in Settings
The General tab of the Settings page SHALL have a Shortcuts row listing every keyboard shortcut with its chord, written as the app writes it elsewhere (Ctrl+N, Ctrl+Shift+<, Alt+\). A click on a chord SHALL take the next key pressed as the new chord, saved in the user settings on this computer and applied at once in every window; the side menu's hints SHALL show the chord as set.

#### Scenario: The Shortcuts row lists the defaults
- **WHEN** the user opens Settings, General, with no shortcut changed
- **THEN** every action (open a pane beside this one, open a new window, close the pane, move and track panes, fold the side menu, show the right menu, add entry / new work item, next and previous tab, widen and narrow the panel, keyboard hints) is listed with its default chord (Add entry / New work item: Ctrl+N; Fold or expand the side menu: Ctrl+Shift+<; Open a pane beside this one: Alt+\), nothing is flagged and Reset to defaults is disabled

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
