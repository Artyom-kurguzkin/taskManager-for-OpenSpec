# Chat storage: a chat index in SQLite, stored chats that continue, and board_chats (plan, 5 Dec 2026)

**Status:** plan only. Nothing in the product has changed yet. Work item #wi263. The research is #n1019 on #wi255, with a copy on #wi263. Line numbers are from `main` at `a312ed9` plus the uncommitted tree of 5 Dec.

## Goal

Picking a stored chat makes it the chat. The next message continues its agent session when the agent still has it. If it does not, a new session starts with that chat as context.
Every chat is indexed in the project's SQLite index, so the chats list, the prompt search, the fallback context and agents (`board_chats`) all read one fast, searchable copy. The chat files stay the truth.

## Decisions (the owner, 5 Dec)

1. Picking a stored chat makes it THE chat. The banner "Stored chat … Back to the live chat" goes away.
2. Continuing a stored chat resumes its agent session when that is possible. If it is not, a new session starts, seeded with the chat's history.
3. Chats are indexed in the per-repository SQLite index, the same way items and notes are. The files stay the truth and SQLite is the fast read.
4. The index has one table of chat turns: chat, turn, kind (prompt/reply/event/tool), at, session id and text. A tool's output is truncated and hashed. An FTS5 index sits on top of the table.
5. The board writer fills the index when a chat file lands. The schema migrates the way the notes hash did: the version goes up and the table is added in place.
6. One read API serves PromptFinder, ChatList, the resume fallback (it picks the relevant turns within a token budget, by search) and a new MCP tool, `board_chats`.
7. `board_chats` is a read tool, so it needs no `agent` argument. The #wi217 rule still holds: writes require an agent.
8. The agent keeps its own context on its side (ACP). The index only feeds what we send when the session cannot be resumed.

## Current state

**The chat file.** Each chat is one append-only file, `chats/<project>/<yyyyMMdd-HHmmss-dev4>.jsonl`, in the app's data folder (`BoardStorage.cs:430`), never in the repository.
- Line kinds are `chat prompt reply tool event perm note end`. Every value is redacted before it is written.
- The `chat` line holds `id repo agent created computer sessionId` (`ChatStore.cs:72-99`).
- The chat is begun before the agent's session is known, so `sessionId` is often null on line 1. `ChatLog.Session` (`ChatStore.cs:213`) then writes the `chat` line again, and readers take the last one (`ChatStore.cs:144`).
- A tool's `out` is cut at 2,048 characters (`ToolOutputLimit`). Once the file passes 5 MB, tool output stops being recorded.

**Sync.** `BoardSyncService.SyncChats` (`BoardSyncService.cs:1079`) carries chat files whole (`WholeFilesOnly`). A chat is written only by the computer that ran it, and other computers read it read-only.
- The sync's `SyncReport` (`Downloaded`, `DeletedHere`) is discarded today.
- `ChatStore.Prune` (`:169`) moves chats past their retention to the trash.

**Listing and loading.**
- `ChatStore.List` (`:104`) opens and parses every chat file each time it is called. ChatList calls it when the chat, its project or its prompt count changes (`ChatList.razor:53`).
- `ChatStore.Load` (`:115`) parses one file. `StoredTurns.From` rebuilds the turns from it.

**Showing a stored chat.**
- `ChatList.Pick` (`ChatList.razor:71`) puts the chat into `PromptFinder.Stored`, which only views it.
- `ChatOverlay.razor:10-15` draws the "Stored chat, … / Back to the live chat" banner.
- The next live turn throws the stored chat out of view (`ChatOverlay.razor:113`).
- `PromptFinder.Matches` (`PromptFinder.cs:68`) filters by words with a substring test over each prompt and its replies, in memory, on one chat.

**The agent session.** `ChatSession` always calls session/new (`NewSessionAsync`, `ChatSession.cs:357`; the call itself at `:377`). A send writes to `chat ??= store.Start(...)` (`:110`). There is no way to adopt an existing file.
- `AcpClient.LoadSessionAsync` (`AcpClient.cs:76`) exists and checks `loadSession` (`:65`). Nothing calls it.
- There is no session/resume and no session/list.
- `OnUpdate` (`ChatSession.cs:425`) drops updates that arrive while no turn is running. Replayed updates would be lost that way, which is acceptable.

**The index.** `IndexDb.SchemaVersion = 4` (`IndexDb.cs:30`). The schema is at `:43-71`: items, notes, events, and the `items_fts` / `notes_fts` tables (porter) kept in step by triggers.
- The migration from 3 to 4 happened in place (`ALTER TABLE notes ADD COLUMN hash`, `:247-250`). Any other version is rebuilt from the files (`:252`).
- `Search` (`:1086`) runs bm25 over a read-only connection on the pool. `ItemsCache.Search` debounces it (`ItemsCache.cs:1009`).

**The writer.** `BoardWriter.For(root).Do(name, run)` (`BoardWriter.cs:105,128`) runs one queue per repository. `Once(name, run)` (`:257`) is for coalesced chores.
- After a write, `Caches.Written` fires (`:416`).
- A cache that brings something new raises `Caches.LandedIn(root)` (`CacheState.cs:24`).
- Chats raise nothing today.

**MCP.** Tools are `[McpServerTool]` methods on `BoardTools`, which runs in the app's process. The newest read tool is `board_attachment` (`BoardTools.Attachments.cs:41`, `ReadOnly = true`).
- Every call goes through `Run(repo, root => …)` (`BoardTools.cs:67`), which runs on the repository's writer.
- The chat agent sees every `board_*` tool that is not in `BoardToolsOff` (`ChatSettings.cs:98`), so a new tool is on by default.
- The tool list is asserted in `AgentsWorkInsideItemsTests.cs:93`.
- The guide is `AgentGuide.Version = 24`.

## Design

### (a) The chat index

**Schema version 5.** `ChatSchema` is added to `Schema`. A version 4 database gets `Exec(rw, ChatSchema + "PRAGMA user_version=5")` in place, next to the 3→4 step, so a 3 goes 3→4→5. The items and notes rows are kept. The chat rows are then filled from the files by the first `IndexChats`.

```sql
CREATE TABLE chats(id TEXT PRIMARY KEY, computer TEXT NOT NULL, agent TEXT, session_id TEXT, created TEXT NOT NULL,
                   first_prompt TEXT, prompts INT NOT NULL, items TEXT NOT NULL DEFAULT '',     -- items: ",12,40," (the list's chips)
                   size INT NOT NULL, mtime INT NOT NULL, offset INT NOT NULL) WITHOUT ROWID;  -- how far the file was read
CREATE TABLE chat_turns(n INTEGER PRIMARY KEY, chat TEXT NOT NULL, turn INT NOT NULL, seq INT NOT NULL,
                   kind TEXT NOT NULL,            -- prompt | reply | event | tool
                   at TEXT, session_id TEXT, item INT, text TEXT NOT NULL, out_hash INT, UNIQUE(chat, seq));
CREATE INDEX chat_turns_chat ON chat_turns(chat, turn);
CREATE VIRTUAL TABLE chat_fts USING fts5(text, content='chat_turns', content_rowid='n', tokenize='porter unicode61 remove_diacritics 2');
-- triggers chat_turns_ai / chat_turns_ad as items_ai / items_ad (rows are never updated, only inserted or deleted per chat)
```

The owner asked for one table. `chats` is its stamp: it records how far each file was read, and holds the list's summary so ChatList opens no file.

**What a row holds.**
- `turn` is the prompt's `n`.
- `seq` is the line's place in the file.
- `at` is the prompt's time, carried by every row of that prompt.
- `session_id` is the session named by the last `chat` line before this line.

Per kind:
- `prompt`: the text.
- `reply`: the text.
- `event`: `#wiN kind: say`, with `item` set.
- `tool`: `title · kind · paths` plus the first **512** characters of `out`. `out_hash` is FNV-1a 64 (`IndexDb.Hash`) of the whole `out` as the file holds it, so a reader can tell the snippet is partial and find the full line again.

The following are not indexed:
- `perm`, `note` and `end` lines.
- Thoughts and the plan (they are not stored).
- The `chat` line, which updates `chats.session_id` / `agent` instead.

**When it is written.** There is one writer command, `BoardWriter.IndexChats(IReadOnlyCollection<string>? ids)`, run as `Once("IndexChats")`. It coalesces bursts, is `Quiet`, and runs on the pool, never on the window thread. It is triggered by four signals:
1. **A turn ended here.** `ChatLog.End` (`ChatStore.cs:277`) raises `ChatStore.Appended(root, id)`. The workspace wires that to `IndexChats([id])`.
2. **A chat landed from the sync.** `SyncChats` keeps the `SyncReport` and hands `Downloaded ∪ Replaced` to `IndexChats` as changed, and `DeletedHere` as removed.
3. **Prune.** The moved ids are removed.
4. **Open or reconcile.** When the repository is opened, and at each `Reconcile`, `IndexChats(null)` lists the chats folder and compares each file's size and mtime with `chats`. A listing is cheap.

**The incremental read** happens per file:
- If the file is unchanged, nothing happens.
- If `size >= offset` and the mtime moved, the command reads from `offset` up to the last `\n` only (a half-written last line waits for the next read) and inserts the new rows.
- If the file is smaller, or `Replaced` names it, the chat's rows are deleted and the whole file is read again.

Each chat is one transaction. When rows change, the command raises `Caches.LandedIn(root)`.

**The read API** (on `IndexDb`, over a read-only connection, and a static facade `ChatIndex` that mirrors `ItemsCache.Search`):

```csharp
record ChatRow(string Id, DateTime Created, string Computer, string? Agent, string? SessionId, string? FirstPrompt, int Prompts, IReadOnlyList<int> Items);
record ChatTurnRow(string Chat, int Turn, int Seq, string Kind, DateTime? At, string? SessionId, int? Item, string Text, long? OutHash);
record ChatHit(string Chat, int Turn, string Kind, DateTime? At, string Snippet, double Rank);

IReadOnlyList<ChatRow>     Chats(int? item = null, int limit = 200);                                   // newest first; item: chats whose events/notes touch it
IReadOnlyList<ChatHit>     SearchChats(string query, string? chat = null, int limit = 50);             // MatchOf(query), bm25, snippet '[' ']'
IReadOnlyList<ChatTurnRow> ChatTurns(string chat, int fromTurn = 1, int toTurn = int.MaxValue);
```

If no index is kept, `ChatIndex` falls back to `ChatStore.List` / `Load` for the list, and to no hits for search.

**Who reads it.**
- **ChatList** lists `ChatIndex.Chats` on the pool instead of `Store.List`, and redraws on `LandedIn`. `ReadOnly` means `computer != this computer`.
- **PromptFinder** answers words with `SearchChats(words, chat: shown)`. That returns the turn numbers that match, stemmed, and also matches tool and event text. The prompts of the current turn and of turns not yet indexed keep the in-memory test, and the union is shown. The search is debounced the way `ItemsCache.Search` is.
- **The resume fallback** reads it (b).
- **`board_chats`** reads it (c).

Loading one chat for display stays `ChatStore.Load` + `StoredTurns.From`, because the file has the fields the bubbles need.

### (b) A stored chat that continues

**The states of a chat pane** (a property `ChatSession.Kind`):

| State | How it is entered | Next message |
|---|---|---|
| `Live` | new chat, or the first send | the current session |
| `Stored` (own) | Pick of a chat this computer ran, with the same agent command | resume, then load, then new session with context |
| `ReadOnly` | Pick of a chat from another computer, or one whose agent differs from the configured one | the input is disabled until **Continue here** |
| `Live` (continued) | **Continue here** on a `ReadOnly` chat | a new chat file on this computer whose `chat` line has `"from": "<old id>"`, then a new session with context |

**Pick** (`ChatList.Pick`):
- If a turn is running, Pick asks first, the way New chat does (`ChatOverlay.StartNewChat`). The live chat with turns stays in the list.
- `ChatSession.Adopt(StoredChat, ChatLog? log)`:
  - The pane's turns become `StoredTurns.From(...)`.
  - `chat` becomes a reopened `ChatLog` (`ChatStore.Open(root, id)` sets `n` = prompts and `replies` = reply count). This applies to own chats only; `ReadOnly` has none.
  - `pendingSession` is set to the file's last `sessionId`.
  - Any connection is closed.
- `PromptFinder.Stored` is no longer used to show it. The banner and `BackToLive` are deleted, and so is the "next live turn throws it out" rule (`ChatOverlay.razor:113`).
- Clicking a chat that another pane already holds focuses that pane. One session is never shared by two panes.

**The first send** of an adopted chat (`ConnectAsync`, then `StartSessionAsync`) tries three steps:
1. **resume.** `initialize` advertises `agentCapabilities.sessionCapabilities.resume`, so call `session/resume {sessionId, cwd, mcpServers}` (new `IAgentConnection.ResumeSessionAsync`). There is no replay. The board's MCP-over-ACP server is passed again.
2. **load.** If `loadSession` is advertised, call `session/load`. While a `replaying` flag is set, `OnUpdate` drops every update except session state (config options, commands, usage). The answer arrives after the replay. The file already shows those turns.
3. **new session with context.** Call `session/new`. The first prompt gets one extra content block placed before the text: an embedded `resource` (`uri: chat:<id>`, `mimeType: text/markdown`) if `promptCapabilities.embeddedContext`, else a text block. It is built by `ChatContext.For(chatId, prompt, budget)`:
   - the last 3 turns always;
   - then the best `SearchChats(prompt words, chat)` hits;
   - then older turns, newest first, until the budget is spent.
   - Text is prompt/reply text and tool titles only (no tool output). The cost is estimated at 4 chars per token.
   - The budget is **8,000 tokens**, a chat setting (`ContextBudget`).

   The file gets a `chat` line again with the new `sessionId` and `"seeded": {"turns": k, "of": m}`. The context block itself is not stored. It is rebuilt from the index.

**The line under the stream** replaces the banner. It is one `role="status"` line drawn by ChatOverlay just above ChatInput. It shows only while the chat is `Stored` or `ReadOnly`, or after a fallback, until the next turn ends. The exact texts:
- Stored, session known, agent can resume or load: **"Stored chat of {When}. Your next message continues its session {sid8}… ({agent})."**
- Stored, no session id, or an agent with neither resume nor load: **"Stored chat of {When}. Your next message starts a new session with this chat as context."**
- After a fallback: **"The agent no longer had session {sid8}…: a new session started with {k} of {m} turns of this chat as context."**
- Read-only (another computer): **"Read only: this chat ran on {computer}."** plus a button **Continue here**.
- Read-only (another agent): **"Read only: this chat ran with {agent}; chats here use {configured}."** plus a button **Continue here**.
- After Continue here: **"A new chat on this computer, with {k} of {m} turns of the chat of {When} as context."**

**Error paths** (each falls through to the next step; none surfaces as a turn error unless session/new fails too):
- `-32002` (resource not found: the sandbox was rebuilt or removed, the transcript was pruned after 30 days, or another cwd): log at Information, then step 3.
- Any other `AgentErrorException` from resume or load: log at Warning, then step 3.
- The agent died during load: the turn errors as today (`AgentEndedException`). Try again starts at step 1.
- An agent without `loadSession` or `resume` goes straight to step 3, and the line says so before the send.
- `authRequired` surfaces as today (Log in).

### (c) The MCP tool `board_chats`

```csharp
[McpServerTool(Name = "board_chats", ReadOnly = true, UseStructuredContent = true)]
[Description("Search and read the project's past agent chats (this computer's and synced ones): words find turns best first; chat returns one chat's turns; item lists the chats that touched a work item. Read only.")]
public Task<ChatsResult> BoardChats(string? query = null, string? chat = null, int? item = null, int? from = null, int limit = 20, string? repo = null)
```

| Arguments | Returns |
|---|---|
| none | `chats`: id, created, computer, agent, prompts, first prompt (200 chars), items. Newest first, up to `limit` (at most 100). |
| `query` | `hits`: chat, turn, kind, at, snippet. bm25, up to `limit` (at most 50). With `chat`, it searches only that chat. |
| `chat` | `turns`: turn, kind, at, text. From `from` (default 1), capped at **20,000** characters. When cut, `next` = the turn to pass as `from`. |
| `item` | `chats` whose events or notes touch `#wiN`. |

- There is no `agent` argument and no write.
- It runs through `Run(repo, …)` like the other reads.
- If no index is kept, it raises `McpException("No chat index for this repository yet: open it in the app once.")`.
- The text is already redacted (chat files are redacted on write).
- `AgentGuide` moves to version 25 with a one-line bullet, and `BoardMcp` instructions get one sentence: "board_chats: search past chats before asking the owner what was decided in one."

## Verification first

The tests are written before the code in each chunk, and each one fails first (red → green). While building, run only the named classes. The full suite runs at 2.4.

**FakeAcpAgent** (`TaskManager.Tests/Fakes/FakeAcpAgent.cs`) needs the following additions:
- `Resume` (bool): advertises `sessionCapabilities.resume {}` in `initialize` and answers `session/resume` with `configOptions`.
- `KnownSessions` (set; default `{SessionId}`): `session/load` and `session/resume` for an id not in it answer error `-32002 "Resource not found"`.
- `Replay` (list of (role, text)): `session/load` sends one `user_message_chunk` / `agent_message_chunk` update per entry before its answer.
- `SessionIds`: each `session/new` answers `fake-session-N`, so a new session can be told from the resumed one.
- `Received` already records the requests. The tests read `session/prompt`'s `prompt` blocks from it to check the context block.

**2.1 index.**
- `NumberingWithoutReadingEveryWorktreeTests` (the index tests):
  - "A chat file written here lands in the index: its prompts, replies, tool calls and events are rows a search finds, a tool's output kept to its first 512 characters with a hash of the whole"
  - "A turn appended to a chat file is indexed from where the last read stopped; a half-written last line waits for the next read"
  - "A chat file the sync brings in, replaces or removes is indexed, read again whole or dropped by the board writer, never on the window's thread"
  - "An index database of version 4 gets the chat tables in place: its items and notes are kept and the chats are read from the files"
  - The existing "An index database of another user_version, or a damaged one…" (`:2697`) stays green.
- `FindingPromptsTests`:
  - "The chats list comes from the index and opens no chat file"
  - "Words in the chat filters find a stored chat's turns by a word of a reply, a tool call or an event, stemmed"

**2.2 continuation.**
- `TalkingToAnAgentTests`:
  - "A stored chat's first message resumes its session with session/resume when the agent offers it, and nothing is replayed"
  - "Without resume, session/load is used and the replayed updates add no turn and no line to the chat file"
  - "A session the agent no longer knows (-32002) starts a new session whose first prompt carries the chat's turns as context within the budget"
  - "An agent without loadSession starts a new session with the chat as context"
- `ShowingWhatTheAgentDidTests`:
  - "Picking a stored chat makes it the chat: no stored-chat banner, its turns stay, and the next message is appended to its file"
  - "The line under the chat says whether the next message continues the session or starts a new one with the chat as context"
  - "A chat from another computer is read only, and Continue here starts a new chat on this computer that names it"
  - "Picking a stored chat while a turn runs asks first, as New chat does"
  - Rewrite the existing "New chat closes a stored chat shown in the panel; a project switch leaves it shown" and "A stored chat shown in the panel is still shown when the panel is closed and opened again" for the adopted chat.
- `FindingPromptsTests`: rewrite "A stored chat stays shown until a new live turn, and its replies are not turned into notes" (`:353`). A continued own chat's replies can be turned into notes; a `ReadOnly` one's still cannot.

**2.3 tool.**
- `AgentsWorkInsideItemsTests`:
  - Update "The tools an agent is offered no longer include board_create" (the list at `:93` gains `board_chats`).
  - "board_chats finds past chats' turns by words, best first, with no agent name"
  - "board_chats with a chat returns its turns as text, capped, and says where to read on"
  - "board_chats with an item lists the chats that touched it"
  - "What the model is told names board_chats"

## Chunks

**2.1 Chat index, read API, and ChatList and PromptFinder on it.**
- Files:
  - `TaskManager/AppState/IndexDb.cs`: schema v5, migration, `CommitChat`, `Chats`, `SearchChats`, `ChatTurns`, the optimize of `chat_fts` in `Maintain`.
  - New `TaskManager/AppState/ChatIndex.cs`: the facade and debounce.
  - `BoardWriter.cs`: `IndexChats`.
  - `Agents/ChatStore.cs`: `Appended`, Prune hands back its ids.
  - `BackgroundJobs/BoardSyncService.cs`: keep the `SyncChats` report.
  - `AppState/Workspace.cs`: wiring.
  - `Components/Chat/ChatList.razor`, `PromptFinder.cs`, `ChatFilters.razor`.
- Delta (integration-with-agents): ADDED "Chats are indexed for search".

**2.2 A stored chat continues.**
- Files:
  - `Agents/Acp/IAgentConnection.cs` and `AcpClient.cs`: `ResumeSessionAsync`, capability `CanResume`, and `LoadSessionAsync` returns the answer's `configOptions`.
  - `Agents/ChatSession.cs`: `Kind`, `Adopt`, `ContinueHere`, the resume → load → new path, the `replaying` flag.
  - `ChatStore.cs`: `Open(root, id)` → `ChatLog` with `n` and `replies` restored; `from` and `seeded` on the `chat` line.
  - New `Agents/ChatContext.cs`: the budgeted context from `ChatIndex`.
  - `ChatSettings.cs`: `ContextBudget`.
  - `Components/Chat/ChatList.razor`, `ChatOverlay.razor` (the banner goes, the line under the stream comes in), `ChatPanel.razor`, `ChatInput.razor` (disabled while ReadOnly), `wwwroot/css/chat.css`.
  - `Fakes/FakeAcpAgent.cs`.
- Delta: ADDED "Picking a stored chat makes it the chat" and "A stored chat continues its agent session". MODIFIED "Chats follow the owner through the storage" (read-only, with Continue here) and "Find prompts with the strip and its overlay" (no stored-chat banner).

**2.3 `board_chats` and AgentGuide.**
- Files:
  - New `TaskManager/Mcp/BoardTools.Chats.cs`.
  - `Mcp/BoardDtos.cs` (`ChatsResult`, rows).
  - `Mcp/BoardMcp.cs` (instructions).
  - `Helpers/AgentGuide.cs` (v25).
  - The `BoardTools` class comment (ten tools).
- Delta: ADDED "Agents search past chats".

**2.4 Full suite, delta specs, hand-off.**
- Run the full suite once.
- Write the delta specs above with `board_update specs` (scenarios from the tests' display names).
- `board_validate 263`.
- Link the tests.
- Measure: the time of `IndexChats` over the owner's chats folder, the list time before and after (`Store.List` vs `Chats`), and the database size.

## Risks

- **A session silently lost.** A sandbox Remove or Rebuild (`sbx rm`), Claude Code's 30-day transcript prune, or a different cwd all force the fallback. The line says so after the fact, and the context is lossy (no tool output) and costs tokens.
- **The context budget is a guess.** At 4 chars per token, 8k tokens is too much for a small model and too little for a long design chat. Keep it a setting and log the size sent.
- **The board server must be passed again.** It has to be passed on resume and load (MCP-over-ACP `serverId` = `board-<chat id>`, the same id as before, so `via` stays the same chat).
- **Two panes on one session.** Adopt focuses the pane that already holds the chat. Two app windows (separate `ChatSessions`) could still both adopt it. Check the window's other sessions, or accept the risk (open question 2).
- **ACP v2** drops `session/load` and folds replay into `resume` (`replayFrom`). Keep the step order data-driven by the capabilities.
- **Index growth.** Tool text is capped at 512 characters, and a chat that passes 5 MB is already capped. Retention prunes old chats (90 days), and the prune removes their rows.
- **Migration.** A version 4 database that is mid-WAL when the app updates: the `ALTER`/`CREATE` runs under the same `Rw()` path as the 3→4 step, which is proven.

## Out of scope

- `session/list` (showing the agent's own sessions that have no chat file).
- `session/fork`.
- Indexing thoughts, the plan and permissions.
- A search box in the UI that searches across all chats (agents get it through `board_chats`).
- Writing to chats over MCP.
- Moving chats into the repository.
- Syncing Claude Code transcripts between computers, so a chat from another computer can only continue from context.

## Open questions for the owner

1. Is the context budget's default of 8,000 tokens right, and should it be visible in Settings?
2. Two app windows on one stored chat: refuse the second, or let both continue as separate sessions? Two separate sessions would fork the chat into two files.
3. Is "read-only because another agent ran it" wanted, or should a different agent just take the fallback without a Continue here click?
