## ADDED Requirements

### Requirement: Chats are indexed for search
The app SHALL keep a project's chats in its index database (chats, turns and a full-text table), written by the board writer when a turn ends, when old chats are pruned, and at the reconcile that opens the project. The chats list and the chat filters' search SHALL read the index, never the chat files, and fall back to the files where no index is kept.

#### Scenario: A chat file written here lands in the index
- **WHEN** a turn of a chat ends on this computer
- **THEN** its prompt, replies, tool calls and events are rows a search finds, the tool's output kept to its first 512 characters with a hash of the whole

#### Scenario: A turn appended is read from where the last read stopped
- **WHEN** a turn is appended to a chat file already indexed
- **THEN** only the new lines are read, and a half-written last line waits for the next read

#### Scenario: An index of version 4
- **WHEN** the app opens an index database of version 4
- **THEN** the chat tables are added in place, its items and notes are kept, and the chats are read from the files

#### Scenario: The chats list
- **WHEN** the owner opens the Chats section of the side menu
- **THEN** the list comes from the index and opens no chat file

#### Scenario: Words find stored turns
- **WHEN** the owner types words in the chat filters' search box
- **THEN** the turns of the chat whose reply, tool call or event holds the words, stemmed, are shown

### Requirement: Picking a stored chat makes it the chat
Picking a stored chat in the Chats section SHALL make it the pane's chat: its turns and project are the chat's, there is no stored-chat banner, and the next message is appended to its file. The chat shown before SHALL stay in the list like any other. A line under the column SHALL say what the next message does with the chat until the first turn after the pick ended.

#### Scenario: Picking a stored chat
- **WHEN** the owner picks a stored chat this computer ran
- **THEN** its turns are shown with no stored-chat banner, the list marks it as this chat, and the next message is appended to its file

#### Scenario: The line under the chat
- **WHEN** a stored chat is picked
- **THEN** the line under the column says whether the next message continues its session or starts a new one with the chat as context

#### Scenario: Picking while a turn runs
- **WHEN** the owner picks a stored chat while a turn runs
- **THEN** the owner is asked first, as New chat does, and the running turn is cancelled and kept in its chat

#### Scenario: An adopted chat's replies
- **WHEN** the owner opens a reply's menu in an adopted chat this computer ran
- **THEN** Turn into note and Turn into decision are offered, and the note line lands in the chat's file

### Requirement: A stored chat continues its agent session
The first message of an adopted chat SHALL resume the chat's agent session (`session/resume`, else `session/load`, the board passed again); a loaded session's replay adds nothing. When the agent no longer has the session, offers neither, or the chat has no session, a new session SHALL start whose first prompt carries the chat as context within the chat settings' context budget (8,000 tokens by default), and the chat line SHALL name the new session and how it was seeded.

#### Scenario: Resume
- **WHEN** the agent offers session/resume and the owner sends a message in an adopted chat
- **THEN** session/resume is called with the chat's session id, nothing is replayed, and the prompt goes to that session without a context block

#### Scenario: Load
- **WHEN** the agent offers session/load but not resume
- **THEN** session/load is used and the replayed updates add no turn and no line to the chat file

#### Scenario: A session the agent no longer knows
- **WHEN** session/resume or session/load answers -32002
- **THEN** a new session starts whose first prompt carries the chat's turns as context within the budget (the last three turns always, then those matching the prompt, then older ones), and the line says the agent no longer had the session until the next turn ended

#### Scenario: An agent without loadSession
- **WHEN** the agent offers neither resume nor load
- **THEN** the line says the next message starts a new session with this chat as context, and it does

### Requirement: Agents search past chats
The board SHALL offer a read tool `board_chats` that searches the project's past chats: `query` finds turns best first with a snippet, `chat` returns one chat's turns as text (capped at 20,000 characters, with `next` to read on), `item` lists the chats that touched a work item. It SHALL take no agent name and write nothing. Where no index is kept it SHALL say so. The instructions and the guide SHALL name it.

#### Scenario: Words
- **WHEN** an agent calls board_chats with a query
- **THEN** past chats' turns holding the words come back best first, with no agent name needed

#### Scenario: One chat
- **WHEN** an agent calls board_chats with a chat
- **THEN** its turns come back as text, capped, with where to read on

#### Scenario: One item
- **WHEN** an agent calls board_chats with an item
- **THEN** the chats that touched it are listed

#### Scenario: Told about it
- **WHEN** the agent reads the server's instructions or the guide
- **THEN** they name board_chats

## MODIFIED Requirements

### Requirement: Chats stay on the computer that ran them
The app SHALL keep each chat on the computer that ran it and MUST NOT send chat files to the project's connected storage. A chat file here that another computer ran (left by an earlier version), or that another agent than the one configured here ran, SHALL be read-only: its input is disabled, its replies offer no Turn into note, and the line under the column says why, with Continue here. Continue here SHALL start a new chat on this computer whose chat line names the stored chat and whose first message carries it as context; the stored chat's file is never written.

#### Scenario: A chat on another computer
- **WHEN** both computers have synced the project's storage and the owner opens the chats list on the second one
- **THEN** the chats the first computer ran are not listed there, and no chat file is in the storage

#### Scenario: A chat file left by an earlier version
- **WHEN** the owner opens a chat file on this computer that another computer ran
- **THEN** it loads read-only
- **AND** each event shows its current text, or its kept copy marked as not on this computer yet

#### Scenario: Continue here
- **WHEN** the owner picks a chat file that another computer ran and clicks Continue here
- **THEN** the next message starts a new chat on this computer that names the stored chat, with its turns as context, and the stored chat's file is untouched

#### Scenario: Another agent's chat
- **WHEN** the owner picks a chat another agent ran on this computer
- **THEN** it is read only, and the line says which agent ran it and which chats here use

### Requirement: Find prompts with the strip and its overlay
The panel SHALL show one dot per prompt at the column's edge, and an overlay, opened from the strip, to select prompts and go to one; the event-type filter, the search box, the stored chats and New chat are the side menu's Chat filters and Chats sections. A stored chat picked is the chat itself (no stored-chat banner), so it stays when the panel is closed and opened again. A filter that hides bubbles while the overlay is closed SHALL be named above the column with a way to clear it.

#### Scenario: A dot
- **WHEN** the owner hovers a dot, then clicks it
- **THEN** the prompt and its time are shown, and the column scrolls to that prompt

#### Scenario: Filter by event type
- **WHEN** the owner selects two prompts and the filter "logged a note"
- **THEN** the column shows only the note bubbles of those two prompts

#### Scenario: Search with nothing selected
- **WHEN** no prompt is selected and the owner types words in the search box
- **THEN** every prompt of the chat is searched

#### Scenario: A picked chat is kept
- **WHEN** the owner picks a stored chat, closes the panel and opens it again
- **THEN** the chat is still shown, with no stored-chat banner
