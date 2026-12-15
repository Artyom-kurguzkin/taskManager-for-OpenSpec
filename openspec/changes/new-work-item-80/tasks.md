# Tasks

## 1. Tasks

- [x] 1.1 calendar view should let me define sprint cells (1w, 2w, 3w, month). Sprints should be visible on the calendar as vertical lines similar how 'today' is marked #n1171
- [x] 1.2 Save the project's sprints (x-rtm.sprints: length, start) in openspec/config.yaml and read them through BoardConfigCache <!-- agent: Claude wi274 builder -->
- [x] 1.3 Calendar Organise menu: sprints none / 1 week / 2 weeks / 3 weeks / month, with a start day (default: this week's Monday) and a letter key <!-- agent: Claude wi274 builder -->
- [x] 1.4 Calendar draws a thin muted vertical line at each sprint start at every resolution (month sprints on the 1st) <!-- agent: Claude wi274 builder -->
- [x] 1.5 At coarse zoom, skip sprint lines when adjacent starts would be closer than 8px (weekly lines at the year resolution); the start day gets its own row in the menu field <!-- agent: Claude integrator 3 -->
- [x] 1.6 Sprints are a project setting in Settings, the project's tab (length none/1/2/3 weeks/month and a start day), not in the calendar's Organise menu; the calendar always draws the project's sprints <!-- agent: Claude wi274 builder2 -->
- [x] 1.7 Sprints sync through the connected storage as a project-log event (sprints-set), replayed into config.yaml on the other computer, last write wins; colours stay git-only <!-- agent: Claude wi274 builder2 -->
- [x] 1.8 Clicking a sprint line (hover names the day) offers New milestone on the day: a work item due that day, flagged milestone, opened for its title <!-- agent: Claude wi274 builder2 -->
- [x] 1.9 Milestone flag (x-rtm.milestone) in the item model, replay and sync; a diamond on the calendar's due day and before the title on the board, list and calendar; a toggle in the item's Details <!-- agent: Claude wi274 builder2 -->
- [x] 1.10 A milestone's diamond on the calendar drags to another day like a bar's middle (app.js pointer drag takes .rm-ms, BarDragged move), moving its due date <!-- agent: Claude integrator 4 -->
- [x] 1.11 Settings Sprints row: the start day keeps its 11rem width beside the length (rule moved to the page layer; it was stretched across the row) <!-- agent: Claude integrator 4 -->
- [x] 1.12 Multiple milestones #n1176
- [x] 1.13 Several milestones can share a day: the sprint line's menu still offers New milestone when one exists there, and each diamond stays visible and draggable <!-- agent: Claude supervisor -->
- [x] 1.14 Letting go of a bar whose end lands on a sprint line asks, in a small menu with letter keys, whether to make the item a milestone on that day <!-- agent: Claude supervisor -->
