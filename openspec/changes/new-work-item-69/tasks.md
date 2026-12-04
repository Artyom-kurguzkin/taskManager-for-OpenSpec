# Tasks

## 1. Tasks

- [x] 1.1 2.1 Chat index: schema v5 chats + chat_turns + chat_fts (in place), BoardWriter.IndexChats on turn end / sync landing / prune / reconcile, read API (Chats, SearchChats, ChatTurns); ChatList and PromptFinder read it <!-- agent: Claude wi263p -->
- [x] 1.2 2.2 Stored chat continues: Adopt makes it the chat (banner goes, line under the stream), resume -> load (replay dropped) -> new session with budgeted context from the index; read-only chats get Continue here <!-- agent: Claude wi263p -->
- [x] 1.3 2.3 board_chats read tool (query / chat / item, no agent), BoardMcp instructions, AgentGuide v25 <!-- agent: Claude wi263p -->
- [x] 1.4 2.4 Full suite, delta specs (integration-with-agents), link tests, measure IndexChats and the list time <!-- agent: Claude wi263p -->
- [x] 1.5 Owner decisions answered (5 Dec): stored chat becomes the chat; SQLite chat index with FTS; board_chats read tool <!-- agent: Claude wi263p -->
