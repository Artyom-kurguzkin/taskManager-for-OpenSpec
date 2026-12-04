# Proposal

Picking a stored chat makes it the chat. Its next message continues the agent session: session/resume, else session/load with the replay ignored. If the agent no longer has the session (sandbox rebuilt, transcript pruned, another computer), a new session starts and gets the chat's most relevant turns as context, within a token budget.

Every chat is also indexed in the project's SQLite index, the same way items and notes are. A chat_turns table with FTS5, schema v5, is added in place and filled by the board writer when a chat file lands. The chat files stay the truth.

One read API serves the chats list (which today opens every chat file), the prompt search, the fallback context, and a new read-only MCP tool, board_chats, that lets agents search past chats.

Why: the stored chat is a dead view today. LoadSessionAsync exists but nothing calls it, and every chat starts a fresh session. Research: #n1019 (copied to this item). Plan: DevResources/plans/chat-storage-2026-12-05.md.
