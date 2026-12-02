# Proposal

## Why

Owner, 2026-12-02: "in mcp, remove functionality of work items being moved - i decide when item moves from in progress to review. same goes for work item creation - only users are allowed to create work items - agents are only working within the feed within them and doing their respective jobs - agents are still allowed to create subtasks though. If you find that there is indeed need for creating a new work item - ask me to do it."

## What Changes

- Through MCP an agent can no longer change a work item's status: `status` leaves `board_update`, and no other tool call moves an item as a side effect. A call that still sends `status` is told that the owner moves items.
- Through MCP an agent can no longer create a work item: `board_create` is removed, with any other path that makes a new item.
- Agents still work inside an item: notes, decisions, log events, adding and ticking subtasks, links, specs and header fields.
- The MCP instructions, the tool descriptions and the generated REPO-TASKS.md guide tell agents to ask the owner when an item should move or a new one is needed.
- The app's own GUI is unchanged: the owner creates and moves items as before.
