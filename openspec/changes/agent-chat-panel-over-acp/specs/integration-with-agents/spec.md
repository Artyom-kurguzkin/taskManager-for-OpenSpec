## ADDED Requirements

### Requirement: Chat with a coding agent in the right panel
The app SHALL show a chat with a coding agent in the right panel, opened and closed with Ctrl+Shift+., and SHALL talk to the agent over the Agent Client Protocol (version 1) on the agent process's standard input and output. The app MUST NOT offer the agent file access or a terminal through the client.

#### Scenario: A prompt gets a streamed reply
- **WHEN** the owner types a prompt in the panel's input and presses Enter
- **THEN** the reply appears in the column as it arrives, rendered as markdown
- **AND** the turn ends with the agent's stop reason

#### Scenario: The agent asks for host file access
- **WHEN** the agent calls a file or terminal method of the client
- **THEN** the call is refused and nothing is read or written on the host

#### Scenario: The agent process dies
- **WHEN** the agent process exits during a turn
- **THEN** the turn ends with "The agent stopped" and the agent's last error line
- **AND** the next prompt starts a new agent and a new chat

### Requirement: The agent runs in the project's sandbox
The app SHALL run the chat's agent inside one Docker sandbox per project, in which the board folders (openspec/ and the in-repository attachments folder) are mounted empty and read-only and .git is read-only. When the sandbox cannot be used the app MUST say why and MUST NOT start the agent outside it, unless the owner has turned on "Run agents without a sandbox" on this computer.

#### Scenario: Board files are hidden from the agent
- **WHEN** the agent lists or writes openspec/ inside the sandbox
- **THEN** the folder is empty and the write fails
- **AND** project files outside the board folders can be edited and show on the host

#### Scenario: Docker is not running
- **WHEN** the owner sends a prompt and the sandbox cannot be started
- **THEN** the turn says the sandbox is not available and why, with Try again
- **AND** no agent process runs on the host

#### Scenario: The first start takes long
- **WHEN** the sandbox image is built or the sandbox is started
- **THEN** the turn's status line says so until the agent answers

### Requirement: The sandboxed agent knows the board folders are hidden
The app SHALL tell the sandboxed agent in each session which board folders are hidden on purpose, that git's deletions of their files are not real, that it MUST NOT restore, stage or commit them, and that the board is reached only through the board tools.

#### Scenario: git status inside the sandbox
- **WHEN** the owner asks the agent to run git status in the sandbox
- **THEN** the agent does not present the hidden folders' files as deleted changes and does not offer to restore them

### Requirement: The sandbox is made ready when the project opens
The app SHALL, in the background, create (building the image if needed) and start the active project's sandbox when that project opens and when another project becomes the active one, unless it runs unsandboxed. It MUST NOT block the window, show a popup, or do this for the other open projects. The chat panel and Settings SHALL show its state: starting, ready, or why not. A chat or Log in meanwhile SHALL join it.

#### Scenario: The project opens
- **WHEN** the app opens a project whose sandbox does not exist or is stopped
- **THEN** the sandbox is created or started without a prompt, and the panel says "Sandbox ready" once it runs
- **AND** a chat sent meanwhile waits for that same start and does not create a second sandbox

#### Scenario: The sandbox cannot be made when the project opens
- **WHEN** the active project opens and sbx or Docker cannot serve
- **THEN** the panel says why, one warning is logged, and the app works as before

#### Scenario: Log in without a sandbox
- **WHEN** the owner clicks Log in in Settings or on a refused turn and the project has no sandbox
- **THEN** the sandbox is made first and the login terminal opens after it
- **AND** if it cannot be made, the reason is shown and no terminal opens

### Requirement: The agent reaches the board only through the board tools
The app SHALL serve the board tools to the chat's agent over the same connection, answered inside the app, and every board event written by such a call SHALL carry the chat and the prompt that caused it (via: chat:<chat id>#p<prompt number>). A board tool switched off for the project in the chat's Settings MUST NOT be listed or run in its chats.

#### Scenario: A note logged by the agent is linked to its prompt
- **WHEN** the agent logs a note on a work item during a prompt
- **THEN** the item's event for the note carries the chat's id and that prompt's number
- **AND** an older reader that does not know the field reads the event as before

#### Scenario: A tool is switched off
- **WHEN** the owner unchecks a board tool in the chat's Settings and the agent calls it
- **THEN** the call is refused and nothing is written

### Requirement: What the agent did shows as bubbles by kind
The chat's column SHALL show each turn's parts in the order they happened: replies as text, and bubbles whose kind is said in words and repeated by colour (created a task, logged a note, logged a decision, any other board change, a file edit or tool call). Tool calls and file edits MUST NOT be written to the board's event log. A board tool call SHALL show as the event it wrote, not also as a tool call.

#### Scenario: Open an event in the item's feed
- **WHEN** the owner double-clicks an event bubble, or presses Enter or Space on it, and chooses "Open within work item's feed"
- **THEN** the active pane shows that work item of the chat's project with the entry scrolled into view and flashed

#### Scenario: A file edit
- **WHEN** the agent edits a file
- **THEN** a bubble shows its title, status and paths
- **AND** no board event is written for it

### Requirement: Permission requests are answered in the column
A permission request from the agent SHALL show as a bubble with the agent's options as buttons, and the app MUST NOT approve a request on its own, except that with the project's auto-answer setting on, and only while the agent runs in the sandbox, a request for a file edit or a command SHALL be answered "allow once".

#### Scenario: The owner allows once
- **WHEN** the owner clicks an option on the permission bubble
- **THEN** that option is sent to the agent and the turn continues

#### Scenario: Esc while a request waits
- **WHEN** the owner presses Esc during the turn
- **THEN** the turn is cancelled and the request is answered cancelled

#### Scenario: Auto-answer while unsandboxed
- **WHEN** auto-answer is on and the agent runs without a sandbox
- **THEN** the request is still asked

### Requirement: Chats are kept apart from the board
The app SHALL keep each chat as one append-only file in the app's data folder, never in the repository, and SHALL write a prompt to it when the prompt is sent, before the agent is reached. Attachments SHALL be kept by reference only, and tokens and keys MUST NOT be written to a chat file.

#### Scenario: The app closes while the agent starts
- **WHEN** the owner sends a prompt and the app closes before the agent answers
- **THEN** the chat file holds the prompt, and the chat loads with that prompt and a line saying no reply was kept

#### Scenario: A secret in a prompt
- **WHEN** a prompt, a reply or a tool's output contains a bearer token, an API key, a private key block, the board token or one of the storage's keys
- **THEN** the chat file holds "[redacted]" in its place

#### Scenario: A board event the agent caused
- **WHEN** the agent's board call writes an event during a prompt
- **THEN** the chat file holds a reference to that event under that prompt

### Requirement: Chats stay on the computer that ran them
The app SHALL keep each chat on the computer that ran it and MUST NOT send chat files to the project's connected storage. A chat file on this computer that another computer ran (left by an earlier version) SHALL be read-only.

#### Scenario: A chat on another computer
- **WHEN** both computers have synced the project's storage and the owner opens the chats list on the second one
- **THEN** the chats the first computer ran are not listed there, and no chat file is in the storage

#### Scenario: A chat file left by an earlier version
- **WHEN** the owner opens a chat file on this computer that another computer ran
- **THEN** it loads read-only
- **AND** each event shows its current text, or its kept copy marked as not on this computer yet

### Requirement: Find prompts with the strip and its overlay
The panel SHALL show one dot per prompt at the column's edge, and an overlay, opened from the strip, to select prompts, filter the column by event type and by words, load a stored chat, and start a new chat. A stored chat shown SHALL stay shown when the panel is closed and opened again. A filter that hides bubbles while the overlay is closed SHALL be named above the column with a way to clear it.

#### Scenario: A dot
- **WHEN** the owner hovers a dot, then clicks it
- **THEN** the prompt and its time are shown, and the column scrolls to that prompt

#### Scenario: Filter by event type
- **WHEN** the owner selects two prompts and the filter "logged a note"
- **THEN** the column shows only the note bubbles of those two prompts

#### Scenario: Search with nothing selected
- **WHEN** no prompt is selected and the owner types words in the search box
- **THEN** every prompt of the chat is searched

### Requirement: Input, model, mode and attachments
The input SHALL send on Enter, add a line on Shift+Enter and complete the agent's slash commands; its height SHALL be resizable and kept per computer. The model and mode lists SHALL come from the agent, never from a list of the app's own, and SHALL be ready before the first prompt: the agent's session is opened once the panel shows a project whose sandbox is ready (or that runs unsandboxed), and the first prompt uses it. An attachment SHALL be sent only in a form the agent accepts.

#### Scenario: Pick a model
- **WHEN** the owner picks a model from the bottom bar
- **THEN** the choice is sent to the agent and the bar shows it

#### Scenario: Pick a model before the first prompt
- **WHEN** the owner opens the panel on a project whose sandbox is ready and picks a model without sending anything
- **THEN** the choice is sent to the agent
- **AND** the first prompt runs with it, on the same agent and session

#### Scenario: The agent cannot be started ahead
- **WHEN** the agent's session cannot be opened before the first prompt
- **THEN** the bar's status line says why and model and mode say they are not available
- **AND** the first prompt starts the agent again and its turn says why if it fails

#### Scenario: Another project becomes the active one
- **WHEN** the chat has prompts and the owner chooses another project's tab, opens its items or changes them
- **THEN** the chat, its session, its board tools and its chat file stay on its own project, whose name the panel shows
- **AND** a chat starts on the chosen project only when the owner chooses New chat; a chat with no prompt yet moves to the chosen project, its unused session ended

#### Scenario: An image the agent does not accept
- **WHEN** the owner attaches an image and the agent does not take images
- **THEN** nothing is sent and the reason is shown

### Requirement: Turn an answer into a note
The owner SHALL be able to turn a reply of the live chat into a note or a decision on a work item, written by the owner and marked as the agent's and unreviewed, with Undo.

#### Scenario: Turn into note
- **WHEN** the owner chooses "Turn into note" on a reply
- **THEN** the note is added to the active pane's item, else the examined item, else the chat's last-touched item, else one picked
- **AND** it is named in a toast with Undo and the reply shows a link to it

#### Scenario: Undo
- **WHEN** the owner clicks Undo
- **THEN** the note is removed and the reply loses its link
