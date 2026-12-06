# Tasks

## 1. Tasks

- [x] 1.1 Red tests: renaming a promoted note (app path SaveEdit/SetTitle, MCP-created note path) leaves the subtask line with the old title <!-- agent: Claude wi250 -->
- [x] 1.2 Fix: renaming a note re-writes the tasks.md lines ending in its #nN (Notes Commands.SetTitle and SaveEdit) <!-- agent: Claude wi250 -->
- [x] 1.3 Green: full suite <!-- agent: Claude wi250 -->
- [x] 1.4 Found by the fix (4 Dec): WorkItemsApi.SetSubtaskText rewrites the whole tasks.md line, so an agent-signed subtask loses its <!-- agent: … --> stamp on rename (also on a manual subtask edit); and a note renamed back to a default title ('New note') makes the subtask take the note body's first line, which in SaveEdit is still the old body at that moment <!-- agent: Claude -->
- [ ] 1.5 test subtask note (changed) #n1053
