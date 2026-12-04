## ADDED Requirements

### Requirement: Calendar bars change dates by dragging
In the calendar the owner SHALL change an item's start or due date by dragging its bar's left or right edge, and both by dragging its middle. The bar SHALL follow the pointer in whole days; the release SHALL write the new dates in one board write, as the Details' date editors do; Esc SHALL cancel. A click that does not move, plain, Ctrl or Shift, SHALL still select the bar.

#### Scenario: Dragging a bar's edge moves its start or due date
- **WHEN** #wi123 runs 3 to 9 Dec and the owner drags its right edge two days right
- **THEN** it runs 3 to 11 Dec after one write; its left edge dragged a day left starts it on 2 Dec

#### Scenario: Dragging a bar's middle moves both dates
- **WHEN** the owner drags the middle of the 3 to 9 Dec bar four days right
- **THEN** it runs 7 to 13 Dec

#### Scenario: Esc cancels a drag
- **WHEN** the owner presses Esc while dragging a bar
- **THEN** the bar goes back where it was and nothing is written

#### Scenario: A click on a bar still selects it
- **WHEN** the owner clicks, Ctrl-clicks or Shift-clicks a bar without moving
- **THEN** it is selected as before and nothing is written

## MODIFIED Requirements

### Requirement: Roadmap view
The Calendar view SHALL be a roadmap: the board's groups on the left (collapsible, with counts, each item's title and `#wiN`), the pane itself folding to a narrow rail; a timeline on the right that scrolls sideways without end, one column per day, week, fortnight, month or year, under a sticky header naming the days in view, with a line on today. The resolution, the scroll spot and the fold SHALL be kept with the view options. Clicking a row or bar SHALL open the item.

#### Scenario: Quarter and next
- **WHEN** the owner picks Week and scrolls a quarter on
- **THEN** the columns are weeks, the header names that quarter's months, and Today brings today back

#### Scenario: Scrolling past the edge
- **WHEN** the owner scrolls the timeline sideways near its edge
- **THEN** more columns are drawn there and the header's range follows the days in view

#### Scenario: Resolution and fold kept
- **WHEN** the owner picks Week, folds the items column, scrolls, and opens the calendar again later
- **THEN** the columns are weeks, the items column is folded and the timeline starts on the same day

### Requirement: Roadmap bars
Every item with a start or due date SHALL be a bar from its start to its due date (one day when only one is set), coloured by the colour field, with a dashed end where it runs past the drawn timeline; an undated item SHALL keep its row with no bar. Each group SHALL show a bar spanning its earliest start to its latest due with that range as text. There SHALL be no previous or next arrows; Today SHALL scroll today into view.

#### Scenario: Bars in the board's groups
- **WHEN** the board groups by status and #wi123 (Backlog, 3 to 9 Nov) and #wi107 (In Progress, due 12 Nov) are shown at Day resolution
- **THEN** Backlog lists #wi123 with a seven-day bar and In Progress lists #wi107 with a one-day bar on 12 Nov, each group with a bar spanning its items' dates

### Requirement: Calendar view
The layout menu SHALL offer a Calendar view beside Board and List: the roadmap, scrolled continuously with no ‹ › arrows, Today scrolling the current day into view, the current day marked.

#### Scenario: Next month and back
- **WHEN** the owner has scrolled the calendar far from today and clicks Today
- **THEN** the current day is in view again and marked
