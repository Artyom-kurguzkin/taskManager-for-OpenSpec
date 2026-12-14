# general-ux Specification

## Purpose
TBD - created by archiving change smooth-app. Update Purpose after archive.

## Requirements

### Requirement: The app answers at once
A change the user makes (ticking a subtask, changing a status, saving a note) SHALL be visible within 150 ms, switching a view within 150 ms, and opening a work item within 250 ms, on a board of 50 items; each SHALL redraw once. A change SHALL re-read only the folder it touched, and git history SHALL be asked once per commit, not once per question.

#### Scenario: Tick a subtask
- **WHEN** the user ticks a subtask on the item page
- **THEN** the tick shows within 150 ms in one redraw, and only that item's folder is read again

#### Scenario: Open an item
- **WHEN** the user clicks a card on the board
- **THEN** the item page is drawn within 250 ms, once

### Requirement: Side menu without checkboxes
Every on/off option in the side menu SHALL be a pill toggle: filled when on, underlined text when off. The top row SHALL be a collapse icon only. Under Organise, "sort by" SHALL come first. "show all hidden" SHALL sit under the Hidden header.

#### Scenario: Toggle an option
- **WHEN** the user clicks the "compact cards" pill
- **THEN** it turns from underlined text to a filled pill and the cards compact

### Requirement: Menu in the work item context
While a work item fills the window the menu SHALL hide the projects, layout and new-item rows, and show them again on the board and in split view. The Worklog block SHALL have one "+ Add entry" button whose menu offers Note, Decision, Bug, Subtask, Link document, Link test and Link commit.

#### Scenario: Add a bug
- **WHEN** the user clicks + Add entry and picks Bug
- **THEN** a bug entry opens in the feed's editor

### Requirement: Collapsible menu sections
The expanded side menu SHALL group the view's options in three sections, Organise (sort, columns or groups, rows or subgroups, colour, legend), Filters (contributor, period, changed) and Hidden. Each header SHALL be a click target with a chevron that folds the section, and every section SHALL be folded until the user opens it. The Worklog block SHALL stay as it is.

#### Scenario: Sections start folded and are remembered
- **WHEN** the user expands the menu for the first time and opens Filters
- **THEN** Organise and Hidden stay folded, and Filters is open again the next time the menu is shown, in any project

### Requirement: Folded sections summarise and are remembered per user
Which sections are open SHALL be remembered per user in the settings, not per project. A folded header SHALL show a short summary of what is set inside, so an active filter is visible without opening the section.

#### Scenario: A folded header carries an active filter
- **WHEN** the contributor filter is set to Claude while Filters is folded
- **THEN** the header reads "Filters · contributor: Claude"

### Requirement: Feed day filter
In the Worklog block, Shift-click on a day in the Days list SHALL toggle it into a selection shown as yellow pills, and the feed SHALL then show only the selected days. A plain click SHALL still jump to the day. A "Show all days" link SHALL appear while days are selected and clear the selection. The Days list SHALL keep every day with its count, and the selection SHALL NOT be saved.

#### Scenario: Show only two days
- **WHEN** the user Shift-clicks today and an older day in the Days list
- **THEN** both turn into yellow pills and the feed shows only those two days

#### Scenario: Show all days
- **WHEN** the user clicks "Show all days"
- **THEN** the pills go back to plain buttons and the feed shows every day

### Requirement: New work item in the rail, and a plain view switcher
The collapsed rail SHALL have a "+" button, labelled "New work item", under the view button that does what the expanded "New work item" does. The view switcher SHALL be a plain button showing the current view's icon and name, not a yellow pill, and the "New work item" button SHALL be filled red, expanded and collapsed, with text that reads on the red in light and dark, and a slightly darker fill when pointed at.

#### Scenario: Add from the rail
- **WHEN** the menu is collapsed and the user clicks the + button
- **THEN** a work item is created and opened, as with the expanded New work item button

### Requirement: Examine a work item from the menu
With the side menu expanded, a plain click on a work item's card or list row SHALL examine it instead of opening it. Only one work item SHALL be examined at a time, and the menu SHALL show its metadata and counts in place of Organise, Filters and Hidden.

#### Scenario: Examine, then open
- **WHEN** the menu is expanded and the user clicks a card once
- **THEN** the card has a yellow shadow, the menu shows its feature, status, priority, label, contributors, dates and counts of notes, bugs, open subtasks and dependencies, and the item is not opened
- **WHEN** the user clicks the same card again
- **THEN** the item's page opens

#### Scenario: Dependents and dependencies are marked
- **WHEN** an item is examined that another item waits on and that itself waits on a third
- **THEN** the waiting item has a red shadow and the third a blue one

#### Scenario: Click elsewhere
- **WHEN** an item is examined and the user clicks anywhere that is not a work item, collapses the menu or navigates away
- **THEN** no item is examined and the menu shows its sections again

#### Scenario: Collapsed menu, selection
- **WHEN** the menu is collapsed and the user clicks a card, or the user Shift-clicks a card with the menu expanded
- **THEN** the card opens, or is selected, as before

### Requirement: Feed filter pills are a quick filter
In the Worklog block, while every kind of entry is on, a click on one kind's pill SHALL show only that kind. While some kinds are off, a click SHALL add that kind or take it out. Taking out the last kind SHALL bring every kind back, so the feed is never empty. A small "all" link SHALL appear while some kinds are off and bring every kind back at once.

#### Scenario: Quick filter, then add
- **WHEN** every kind is on and the user clicks Bugs
- **THEN** only Bugs stays filled and the feed shows bug entries only
- **WHEN** the user then clicks Notes
- **THEN** Notes joins Bugs in the feed

#### Scenario: Never empty
- **WHEN** only Notes is on and the user clicks Notes
- **THEN** every kind is on again

#### Scenario: Restore with all
- **WHEN** some kinds are off and the user clicks "all"
- **THEN** every kind is on and the link goes

### Requirement: Subtasks in the examine panel
The examine panel SHALL list the examined work item's subtasks under their groups: open subtasks as rows with their numbers, done ones folded behind a "N done" link that unfolds them. The Work items / Subtasks unit switch SHALL NOT be in the Filters section; the panel SHALL have an "All subtasks on the board" link that turns the board's subtask view on, and Filters SHALL show the switch only while that view is on, as the way back.

#### Scenario: Look at the subtasks of one item
- **WHEN** a work item with two open and two done subtasks is examined
- **THEN** the panel shows the two open ones with their numbers and "2 done", and the rest of the board stays visible

### Requirement: Split a subtask from the examine panel
Clicking, or starting to drag, an open subtask row in the examine panel SHALL open a dialog asking whether to make it a work item of its own or a work item this one waits on, with Cancel. Cancel SHALL change nothing. "Of its own" SHALL move the subtask into a new work item; "this one waits on" SHALL do the same and make the new item a dependency of the examined one, which becomes Blocked. Both SHALL be logged on both items, and the panel SHALL refresh.

#### Scenario: Make a subtask a dependency
- **WHEN** the user clicks an open subtask in the panel and picks "Make it a work item this one waits on"
- **THEN** the subtask leaves the item, a new work item with its text exists, the examined item waits on it, and the panel no longer lists the subtask

### Requirement: One alignment for the menu's pressable rows
In the expanded side menu the view switcher, New work item, the section headers, Add entry and Settings SHALL share one left edge, one height, one inner padding and one radius, with their icons (the chevron for a header) in one column.

#### Scenario: Aligned rows
- **WHEN** the menu is expanded
- **THEN** every such row starts at the same left edge, is the same height, and its icon is in the same column

### Requirement: Hiding is the app's, never the repository's
The eye in the side menu, a column's "Hide column", a project's "Hide project" and the selection bar's "Delete (hide)" SHALL hide a column, a project or a work item in this app's settings, per repository, and SHALL write nothing under `openspec/`. A work item SHALL be hidden by its number within its repository, so the same number in another repository stays shown. The settings SHALL list the hidden work items (`HiddenItems`) beside the hidden projects and columns.

#### Scenario: Hide a work item from the selection bar
- **WHEN** the user selects a work item and clicks "Delete (hide)"
- **THEN** the item leaves the board and the list, the Hidden section of the side menu lists it with an eye, and no file under `openspec/` changes (the item's `.openspec.yaml` is byte for byte what it was)

#### Scenario: Restore a hidden work item
- **WHEN** the user clicks the eye beside the work item in the Hidden section
- **THEN** the item is back on the board and in the list, and the repository is still untouched

#### Scenario: Show all hidden
- **WHEN** "show all hidden" is on
- **THEN** a work item hidden in the app is drawn dashed like any hidden item, and a column or project hidden in the app stays in view with "(hidden)" after its name, so a hide is visible whatever the switch says; switching it off removes them

### Requirement: A resolution still hides, and says so
A work item an agent ended without doing it (`resolution`: cancelled, duplicate of #wiN, superseded by #wiN) SHALL stay hidden through `x-rtm.hidden`, which only a resolution (or an agent's `hidden`) writes. The Hidden section SHALL list such an item under the same heading, labelled by its resolution, and its page SHALL say it is hidden by that resolution.

#### Scenario: A cancelled item
- **WHEN** an agent resolves a work item as cancelled
- **THEN** it leaves the board, the Hidden section lists it as "#wiN title" labelled "Cancelled", and "show all hidden" draws it dashed

### Requirement: An old hidden flag counts as hidden in the app
A work item with `x-rtm.hidden` and no resolution note (hidden by an earlier version of the app) SHALL be treated as hidden in the app: the Hidden section SHALL list it as "#wiN title" with an eye like any item hidden in the app, and its page SHALL show the app-hidden banner and a Restore button. Restoring it SHALL clear the flag in its `.openspec.yaml` (the only write, because the flag is already there) and SHALL add nothing to the settings.

#### Scenario: Restore an item hidden by an old flag
- **WHEN** the user clicks the eye beside such an item in the Hidden section, or Restore on its page
- **THEN** `x-rtm.hidden` is gone from its `.openspec.yaml`, the settings list no hidden item, and the item is back on the board

#### Scenario: A resolution is not an old flag
- **WHEN** an item has `x-rtm.hidden` and a resolution note
- **THEN** it keeps the resolution behaviour: labelled by the resolution, no eye, its page names the resolution

### Requirement: The item page says where a hidden item comes back
The page of a work item hidden in the app (or by an old flag with no resolution) SHALL show "Hidden in this app. Restore it from the side menu's Hidden section." and a Restore button that shows it again. The page of an item hidden by a resolution SHALL say which resolution hid it. No hidden-item message SHALL mention openspec.

#### Scenario: Open an item hidden in the app
- **WHEN** the user opens a work item they hid
- **THEN** the banner reads "Hidden in this app. Restore it from the side menu's Hidden section."

### Requirement: A view comes back where it was left
The board, list, calendar, analytics, settings, work item, note and document views SHALL remember, per window and per repository, how far the user had scrolled when leaving, and SHALL scroll back to that spot after the view's first render when the user returns, by the back button or from the side menu. A view never left before SHALL start at the top.

#### Scenario: Back from an item
- **WHEN** the user scrolls the list down to a row, opens the work item and goes back
- **THEN** the list is at the same scroll position, within a row

#### Scenario: Settings and analytics
- **WHEN** the user scrolls the settings page, opens the board and returns to settings
- **THEN** the settings page is at the spot it was left at, and the same holds for analytics

### Requirement: Restoring waits for the content and adds no draw
The restore SHALL wait until the view is tall enough to reach the spot, SHALL stop if the user scrolls meanwhile, and SHALL NOT cause an extra render.

#### Scenario: A list that fills after its first draw
- **WHEN** the list returns and its rows are drawn a moment after the page
- **THEN** the list ends at the saved spot once the rows are there

### Requirement: Each repository keeps its own spot
The remembered spot SHALL be kept per repository: switching to another repository SHALL restore the spot left there, and switching back SHALL restore the first one.

#### Scenario: Two repositories
- **WHEN** the list is scrolled to 1800 in one repository, the user switches to a second one and scrolls it to 700, then switches back
- **THEN** the first repository's list is at 1800 and the second's at 700 when the user returns to it

### Requirement: Show all hidden is one action
The side menu's "show all hidden" button SHALL be an action, not a view switch: one press restores everything the user hid and resets the filters, and nothing SHALL be drawn dashed or marked "(hidden)" afterwards. The button SHALL be disabled when there is nothing it can restore.

#### Scenario: One press restores everything hidden
- **WHEN** the user has hidden a work item, a column and a project, and presses "show all hidden" once
- **THEN** the item, the column and the project are shown again, the Hidden list is empty, the repository's hidden lists in the settings are cleared, and one change is raised

#### Scenario: Legacy hidden flags are cleared
- **WHEN** a work item carries an old x-rtm.hidden flag and has no resolution note, and the user presses "show all hidden"
- **THEN** the flag is removed from the item's file and the item is on the board

#### Scenario: Filters are reset so everything shows
- **WHEN** a contributor, due period, changed period or commit filter is set and the user presses "show all hidden"
- **THEN** the filters return to everyone, any time, any commit and no changed period

#### Scenario: A resolution keeps its item hidden
- **WHEN** a work item was hidden by an agent's resolution (cancelled, duplicate or superseded)
- **THEN** "show all hidden" leaves it hidden, it stays listed under Hidden labelled by the resolution, and it is restored only from its own page

### Requirement: A status can be renamed from where it is seen
The app SHALL rename a project's custom status from the Rename status menu item of a board column, a list group or a calendar group. The status SHALL keep its place in the project's list, and the board's saved hidden, ordered and merged columns SHALL follow the new name.

#### Scenario: Renaming a custom status
- **WHEN** the user chooses Rename status on a custom status and types a new name
- **THEN** every open work item with that status, hidden ones included, has the new name and its in-status-since day is unchanged
- **AND** the status keeps its place in the project's list and a hidden or merged column of it stays hidden or merged under the new name

#### Scenario: A core status
- **WHEN** a rename of Backlog, In Progress or Completed, in any letter case, is asked for
- **THEN** it is refused and the menu does not offer it

#### Scenario: A name already in use
- **WHEN** the user types an empty name or the name of another status of the project
- **THEN** the rename is refused with the reason and nothing changes

#### Scenario: Several projects have the status
- **WHEN** the user renames a status from the shared header row and more than one open project has it
- **THEN** the app asks which project, and only that project's status is renamed

### Requirement: Ctrl+Shift+< folds and expands the side menu
Ctrl+Shift+< SHALL fold the side menu to its rail when it is expanded and expand it when it is folded, as the menu's own collapse button does, and that button's title SHALL name the key. The key SHALL work while the focus is in a text field and SHALL be matched on the physical key, so other keyboard layouts work.

#### Scenario: Ctrl+Shift+< folds and expands the menu
- **WHEN** the menu is folded and Ctrl+Shift+< is pressed, then pressed again
- **THEN** the menu expands (its toggle reports aria-expanded true) and then folds again

#### Scenario: The key works while typing
- **WHEN** the focus is in a text field and Ctrl+Shift+< is pressed
- **THEN** the menu changes and the field keeps its focus and its text

### Requirement: Ctrl+Shift+> opens a right panel
Ctrl+Shift+> SHALL open and close a right panel: an empty column of the window's own, closed when the window starts and not remembered across restarts. Open, it SHALL sit at the window's right edge beside the panes and push them, not cover them. The key SHALL work while the focus is in a text field. In a window too narrow for panes side by side the panel SHALL NOT show.

#### Scenario: Ctrl+Shift+> opens and closes the right panel
- **WHEN** Ctrl+Shift+> is pressed in a wide window, then pressed again
- **THEN** a panel headed Panel appears at the window's right edge with the panes narrowed beside it, and then goes away

#### Scenario: Split panes keep the panel at the edge
- **WHEN** the window is split into panes and the right panel is open
- **THEN** the panel is the last column at the window's right edge, after all the panes

#### Scenario: A narrow window has no right panel
- **WHEN** the window is narrower than the width at which panes sit side by side
- **THEN** the right panel is not shown

### Requirement: List column headers show their controls only on hover
A list column header SHALL show only the column's name at rest, plus a mark for what is on (sort arrow, filled funnel). While the pointer is over it, a control in it has keyboard focus, or its filter panel is open, the name SHALL hide and the filter, sort and hide controls SHALL share its width, each at least 24 by 24 pixels with a gap. The header SHALL show a grab or drag cursor only during a drag.

#### Scenario: A header at rest
- **WHEN** the pointer is not over a list column header and no sort or filter is on for that column
- **THEN** the header shows only the column's name

#### Scenario: A sorted column at rest
- **WHEN** the list is sorted by a column and the pointer is elsewhere
- **THEN** that header shows its name and the sort arrow

#### Scenario: Pointing at a header
- **WHEN** the pointer is over a column header
- **THEN** the name is hidden and the filter, sort and hide controls are spread across the header, each at least 24 by 24 pixels
- **AND** the pointer shows no grab or drag cursor

#### Scenario: Clicking a header and moving on
- **WHEN** the user clicks a column header and then moves the pointer without pressing
- **THEN** the cursor stays the normal one over the page and no drag state is set

### Requirement: Settings are tabs

The Settings page SHALL show a row of tabs: General, then one per open project named after it. General SHALL hold every setting that is not per project; a project's tab SHALL hold its Location, Plans, Images, Board storage and Statuses, in that order. The chosen tab SHALL be remembered in the window and SHALL NOT be saved in the settings file.

#### Scenario: Opening Settings

- **WHEN** the user opens Settings in a window that has not chosen a tab
- **THEN** the tabs are General and one per open project, General is chosen, and its rows are the settings that are not per project

#### Scenario: Choosing a project's tab

- **WHEN** the user chooses a project's tab
- **THEN** only that project's rows are shown, in the order Location, Plans, Images, Board storage, Statuses, and General's rows and the other projects' rows are not

#### Scenario: Coming back

- **WHEN** the user leaves Settings from a project's tab and opens Settings again in the same window
- **THEN** that project's tab is chosen; if the project is no longer open, General is

### Requirement: Every setting is a table row

Inside a tab every setting SHALL be one row of a two-column table, the label on the left and the control on the right, under the tab title with at most one short line of help. A setting SHALL NOT sit in a card or frame.

#### Scenario: A row

- **WHEN** a tab is shown
- **THEN** each setting is one row with its label in the left cell and its control in the right cell, and no card surrounds a setting

### Requirement: The side menu keeps secondary views behind icons
The side menu SHALL open the saved arrangements from an icon on the Organise header and show the colour legend only after its icon next to the colour dropdown is clicked; opening the current log file SHALL be an action of the Settings page's Logs folder row, not of the side menu.

#### Scenario: Saved arrangements from the Organise header
- **WHEN** the user clicks the arrangements icon on the Organise header
- **THEN** a popup lists the saved arrangements with open, delete, and a name box with save as

#### Scenario: The colour legend
- **WHEN** the board is coloured by a property
- **THEN** the legend is hidden until the icon next to the colour dropdown is clicked, and a second click hides it

#### Scenario: Opening the log
- **WHEN** the user opens Settings
- **THEN** the Logs folder row has Open current log and the side menu has no such entry

### Requirement: The project chooser takes the keyboard like a popup menu
The "New work item in…" project chooser SHALL take the keyboard as every popup menu does: it SHALL open with the first project focused; Up/Down and Tab/Shift+Tab SHALL move, wrapping; Enter SHALL pick the focused project; Esc SHALL cancel and create nothing.

#### Scenario: The New work item in… project chooser opens with the first project focused; Up/Down and Tab move, Enter picks, Esc cancels
- **WHEN** the user opens New work item with several projects open, presses Up, Down, Tab and Enter, and opens it again and presses Esc
- **THEN** the first project has the focus, Up wraps to the last, Tab moves to the second, Enter creates the item there, and Esc closes the chooser with nothing created

### Requirement: Shift+click selects a range
In the board, list and calendar views Ctrl+click SHALL add an item to the selection or remove it and make it the anchor (as a plain click does); Shift+click SHALL add every item from the anchor to the clicked one, in the order the view shows, keeping the anchor. With no range (no anchor, another project, another board row) Shift+click SHALL toggle the one item.

#### Scenario: Board, one column
- WHEN cards 1, 2, 3, 4 are in one column, 2 is the anchor and the user Shift+clicks 4
- THEN 2, 3 and 4 are selected

#### Scenario: Board grouped by rows, across columns
- WHEN the board is grouped by rows, the anchor is in a row's first column and the user Shift+clicks a card of the same row in its third column
- THEN the row's cards from the anchor through the second column up to the clicked card are selected, left to right in display order, and nothing from other rows
- WHEN the clicked card is in another row
- THEN only that card is added

#### Scenario: Board without rows, across columns
- WHEN the board has no rows, the anchor is second in column A and the user Shift+clicks the first card of column C
- THEN the anchor through the end of column A, all of column B and the clicked card are selected

#### Scenario: List
- WHEN the user Shift+clicks a row with an anchor row selected
- THEN the rows between them, in the order the grid shows (after its sorts and filters), are selected

#### Scenario: Calendar
- WHEN the user Shift+clicks a bar with an anchor bar selected
- THEN the dated items between them in date order (start day, then end day) are selected

### Requirement: Selection bar needs two items
The bar at the bottom of the board (count, Merge, Hide, Clear) SHALL be shown only while two or more items are selected; with one item selected, or none, there SHALL be no bar.

#### Scenario: Selection bar: shown only while two or more items are selected
- WHEN the user selects one card
- THEN no bar is shown
- WHEN a second card is added with Ctrl+click
- THEN the bar shows "2 selected" with Merge
- WHEN the second card is removed again
- THEN the bar goes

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

### Requirement: Every pane finds its way back to the board
A new browser view from the command palette SHALL open on the board. Each pane SHALL keep its own way back: Back (the page's Back button or Esc) SHALL return the pane to the address it showed before, and to the board when it has none, whatever panes were opened, swapped or closed.

#### Scenario: After swapping two panes and closing the first, Back in the remaining pane shows the board and a new browser view opens on the board
- **WHEN** the user opens a second pane, opens a work item from its board in the first pane, swaps the two panes and closes the board pane
- **THEN** a new browser view opens on the board, and Back in the remaining work item pane shows the board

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

### Requirement: Each pane keeps its own board options
Each browser pane SHALL keep its own board options (view, columns, rows, colour, sort, filters, hidden columns, card properties, calendar resolution and spot); changing one in a pane SHALL leave every other pane as it was. A pane with none yet SHALL start from the repository's saved ones, a split pane SHALL copy the tracked pane's, and a new browser view SHALL copy them but open on the Board. They SHALL be saved with the pane layout and restored at start.

#### Scenario: Two panes on two views
- **WHEN** the user has the Calendar in one pane, opens a new browser view and chooses List in it
- **THEN** the new pane shows the List and the first pane still shows the Calendar

#### Scenario: A grouping and a filter in one pane
- **WHEN** two panes show the same repository and the user groups the columns by feature and adds a status filter in the tracked one
- **THEN** the other pane keeps its grouping and has no status filter

#### Scenario: A new browser view copies the options but opens on the board
- **WHEN** the tracked pane shows the Calendar grouped by label and the user opens a Browser view from the command palette
- **THEN** the new pane shows the Board grouped by label

#### Scenario: A split pane copies the options
- **WHEN** the user splits a pane that shows the Calendar grouped by label
- **THEN** the new pane shows the Calendar grouped by label

#### Scenario: Options survive a restart
- **WHEN** one pane was grouped by label and another by priority with a status filter, and the app is started again
- **THEN** the panes come back in that order, each with its own grouping and filter
