# Proposal

## Why

Owner, 2026-12-01, with a wireframe: a chat panel opened by Ctrl+Shift+. that works with Claude Code through ACP. Its outputs are mostly board events or notes (created a task, logged a note, logged a decision, edited a file or used a tool), sometimes plain answers the owner may turn into notes. Planning only for now.

## What Changes

- The right panel becomes a chat with a coding agent connected over the Agent Client Protocol; bottom bar: attachments, model, mode, settings (connect to Claude Code).
- Agent output shows as event bubbles by kind (task created, note, decision, file edit/tool) and as normal chat replies; a click on an event offers "open within the work item's feed".
- A strip of the owner's prompts at the panel's edge: hover shows the prompt, click jumps to it, double-click expands to a list with search, an event-type filter and the list of chats.
- The input pane and the panel are resizable.
- Chats are stored in the selected storage, apart from events, and are linked to work items when loaded.
- A plain answer can be turned into a note.
- Renders what a normal chat does, including diagrams.
