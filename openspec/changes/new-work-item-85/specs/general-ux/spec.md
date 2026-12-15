## ADDED Requirements

### Requirement: A project's heading summarises the project
When several projects are open, the project's heading in the board, its row in the list and its row in the calendar SHALL show, from one shared component, the number of its active work items (not in Backlog or Completed) and a small line of how many of its work items were changed on each of the last 14 days.

#### Scenario: Active count
- **WHEN** a project has work items in Backlog, Planning, In Progress and Completed
- **THEN** its heading shows the count of the Planning and In Progress ones as active

#### Scenario: Same summary in every view
- **WHEN** two projects are open in the board, the list or the calendar
- **THEN** each project's heading shows its own active count and activity line
