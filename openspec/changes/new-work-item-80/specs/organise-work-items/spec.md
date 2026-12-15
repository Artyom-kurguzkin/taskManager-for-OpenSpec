## ADDED Requirements

### Requirement: Sprints on the calendar
A project SHALL be able to have sprints of one, two or three weeks, or a month, saved in its openspec/config.yaml (x-rtm.sprints). The calendar SHALL always draw a thin, muted vertical line across its rows at the first day of each sprint, at every resolution where adjacent lines are at least 8 pixels apart, and none when the project has no sprints. With several projects open it SHALL use the sprints of the first open project that has some.

#### Scenario: Two-week sprints
- **WHEN** the project's sprints are 2 weeks from Wednesday 2 December 2026
- **THEN** the calendar draws a line at 2 December, 16 December, 30 December and every 14 days before and after, next to the today line but thinner and quieter

#### Scenario: Month sprints
- **WHEN** the project's sprints are a month
- **THEN** the calendar draws a line on the 1st of each month

#### Scenario: No sprints
- **WHEN** the project has no sprints
- **THEN** the calendar draws no sprint line

#### Scenario: Too close at a coarse resolution
- **WHEN** weekly sprints are shown at the year resolution, where adjacent lines would be under 8 pixels apart
- **THEN** no sprint line is drawn

### Requirement: Sprints are a project setting
The project's tab of Settings SHALL have a Sprints row with the choices none, 1 week, 2 weeks, 3 weeks and month, and a start day to pick for the weekly lengths. Switching sprints on SHALL start the first sprint on the Monday of the current week unless a start day was saved; the choice SHALL be saved in the project, never in a pane's options, and the Organise menu of the board, the list and the calendar SHALL have no sprints option.

#### Scenario: Switching sprints on
- **WHEN** the user chooses 2 weeks in the Sprints row of a project that has none
- **THEN** the project saves 2-week sprints starting on this week's Monday, the calendar draws their lines, and the start day can be changed

#### Scenario: Switching them off
- **WHEN** the user chooses none
- **THEN** the project's sprints are removed and the calendar draws no sprint line

#### Scenario: Not in the Organise menu
- **WHEN** the view is the board, the list or the calendar
- **THEN** the Organise section of the side menu has no sprints option

### Requirement: Sprints sync through the connected storage
The project's sprints SHALL travel through the connected board storage as an event of the project's log, like its statuses, so that every computer syncing the same storage gets the same sprints; when two computers changed them, the later change SHALL win. Colour overrides SHALL stay out of the sync.

#### Scenario: Another computer
- **WHEN** one computer sets 2-week sprints and another computer then syncs the same storage
- **THEN** the other computer's config.yaml holds those sprints and its calendar draws their lines

#### Scenario: The last write wins
- **WHEN** two computers set different sprints and both sync
- **THEN** both end with the sprints set last, and taking the sprints away travels the same way

#### Scenario: Edited in the file
- **WHEN** config.yaml changes its sprints without an event (a git pull or an editor)
- **THEN** the change becomes an event of this computer and reaches the other computers with the next sync

### Requirement: A sprint line offers a milestone
Hovering a sprint line of the calendar SHALL show its day, and clicking it, or the strip of a few pixels around it, SHALL open a small menu with the entry "New milestone on" that day, labelled with a letter key, whether or not a milestone is already due that day. Choosing it SHALL create a work item in the project whose sprints are drawn, the way New work item does, due on that day, marked as a milestone and not started, and open it for its title.

#### Scenario: Clicking a line
- **WHEN** the user clicks the sprint line of 16 December 2026
- **THEN** a menu offers "New milestone on 16 Dec 2026" with a letter key

#### Scenario: Choosing it
- **WHEN** the user chooses that entry
- **THEN** a new work item is due on 2026-12-16, is marked as a milestone, and opens on its page with the title ready to be typed

#### Scenario: A milestone is already due that day
- **WHEN** a milestone is due on 16 December 2026 and the user clicks that day's sprint line
- **THEN** the menu still offers "New milestone on 16 Dec 2026", and choosing it makes a second milestone due that day

### Requirement: Milestones are drawn as diamonds
A work item marked as a milestone (x-rtm.milestone: true) SHALL be drawn on the calendar as a diamond on its due day, with its title beside it, in place of a bar, and the board's cards, the list's rows and the calendar's item rows SHALL show a small diamond before its title. Dragging the diamond SHALL move its day. The item's Details SHALL have a milestone toggle, labelled with a letter key, that sets or clears the mark.

#### Scenario: On the calendar
- **WHEN** a milestone is due on 16 December 2026 and that day is in view
- **THEN** the calendar draws a diamond on that day and no bar for the item

#### Scenario: On the board and the list
- **WHEN** a milestone is shown as a card or a row
- **THEN** a small diamond comes before its title, and an ordinary item has none

#### Scenario: Dragging the diamond
- **WHEN** the user drags a milestone's diamond on the calendar two days later and lets go
- **THEN** the item is due two days later, as dragging a bar's middle moves its dates, and letting go opens nothing

#### Scenario: Setting and clearing it
- **WHEN** the user ticks the milestone toggle in the item's Details
- **THEN** the item is a milestone, and unticking it makes it an ordinary item again

### Requirement: Several milestones can share a day
Any number of milestones SHALL be able to be due on the same day. The calendar SHALL draw each one's diamond in its own row, all visible, and pressing and dragging a diamond SHALL move that milestone alone.

#### Scenario: Two milestones on one day
- **WHEN** two milestones are due on 16 December 2026
- **THEN** the calendar draws two diamonds on that day, one in each item's row, each with its own title

#### Scenario: Dragging one of them
- **WHEN** the user drags the second milestone's diamond two days later and lets go
- **THEN** only that milestone is due on 18 December 2026 and the first stays due on 16 December

### Requirement: A bar let go on a sprint line offers a milestone
When the user lets go of a bar of the calendar, moved or resized by its end, and its due day (the end of the bar) is a sprint start day whose line is drawn, a small menu with letter keys SHALL open there, with "Make milestone on" that day and "Keep as is". The first SHALL mark the item a milestone due that day; the second SHALL leave it as it is. Any other drop SHALL open nothing.

#### Scenario: Resizing an end onto a line
- **WHEN** the user drags the end of a bar due 11 December 2026 to 16 December, a sprint start, and lets go
- **THEN** a menu offers "Make milestone on 16 Dec 2026" and "Keep as is", each with a letter key

#### Scenario: Making it a milestone
- **WHEN** the user chooses "Make milestone on 16 Dec 2026"
- **THEN** the item is a milestone due on 2026-12-16 and the calendar draws it as a diamond there

#### Scenario: Keeping it
- **WHEN** the user chooses "Keep as is"
- **THEN** the item stays an ordinary bar ending on that day

#### Scenario: Moving a bar so its end lands on a line
- **WHEN** the user moves a bar so that its end lands on a sprint start day
- **THEN** the same menu opens

#### Scenario: Any other drop
- **WHEN** the end lands on a day with no sprint line, or only the start edge is moved, or the item is a milestone
- **THEN** no menu opens

### Requirement: Milestones sync with the item
The milestone mark SHALL be a header field of the work item, carried by the board sync like its title, status and dates, so every computer shows the same milestones.

#### Scenario: Another computer
- **WHEN** one computer marks an item as a milestone and another syncs the same storage
- **THEN** the other computer's item is a milestone too, and clearing the mark travels the same way
