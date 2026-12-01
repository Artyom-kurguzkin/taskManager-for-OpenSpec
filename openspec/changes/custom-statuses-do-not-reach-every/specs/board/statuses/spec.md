## ADDED Requirements

### Requirement: A status rename can reach every open project
Rename status SHALL offer All projects whenever another open project has the same status, from the shared header row and from a project's own column. With All projects picked, every open project that has the status SHALL take the new name, together with its items in that status. A project that already has the new name SHALL be left as it is and named in a message.

#### Scenario: Rename across projects
- **WHEN** three open projects have the status Planned and the user renames it to Planning with All projects picked
- **THEN** each project's status list says Planning and its items in Planned are in Planning

#### Scenario: Rename in one project
- **WHEN** the user picks only one project
- **THEN** the other projects keep Planned
