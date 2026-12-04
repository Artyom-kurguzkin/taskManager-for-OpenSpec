## ADDED Requirements

### Requirement: Chat options behind a Settings label
The chat's bottom bar SHALL take one small line at rest: a `Settings` label beside the sandbox's status line and the `unsandboxed` badge. Hovering the label SHALL slide the options (attachments, model, mode) up with a CSS transition; leaving the label and the options SHALL slide them down. Focus inside them or an open menu of theirs SHALL keep them up. Clicking the label SHALL open the chat settings as a page in a pane, never a popover.

#### Scenario: At rest only the label shows
- **WHEN** the chat panel is open and the pointer is not over its bottom bar
- **THEN** the bottom bar shows the `Settings` label and the sandbox's line, and the attachments, model and mode options are collapsed

#### Scenario: Hovering slides the options up
- **WHEN** the owner moves the pointer over the `Settings` label
- **THEN** the attachments, model and mode options slide up above the label, and they slide down once the pointer leaves the label and the options

#### Scenario: The label opens Settings in a pane
- **WHEN** the owner clicks the `Settings` label of a tracked chat pane
- **THEN** the chat settings open as a page in a new pane right of the chat pane, the side menu tracks it, and no popover opens

### Requirement: The chat settings are a page in a pane
The chat settings (connection and sandbox, board tools, auto-answer, retention) SHALL be a page at the address `chat-settings`, shown in a pane like any page. A chat's `Settings` label SHALL open it in a new pane right of the tracked pane, which the side menu then tracks; when a pane shows it already, that pane SHALL become the tracked one instead. A change saved on the page SHALL show in every chat's bottom bar at once.

#### Scenario: Settings open already
- **WHEN** a pane shows the chat settings and the owner clicks a chat's `Settings` label
- **THEN** that pane becomes the tracked one and no second one opens

#### Scenario: A saved switch shows in the bar
- **WHEN** the owner turns on running agents without a sandbox on the chat settings page
- **THEN** the `unsandboxed` badge shows in the chats' bottom bars without reopening them

### Requirement: A stored chat shows its decisions
A stored chat picked from the chat list SHALL show a note its agent logged as a decision in the decision style, also when the note was written just before the chat was picked; the column SHALL draw it again once the notes index has the note.

#### Scenario: A decision written just before
- **WHEN** a chat logs a decision note and the owner picks that chat from the list straight after
- **THEN** the column shows the note as a decision once the notes index has it

### Requirement: Each chat pane has its own chat
The chat SHALL be a pane like a browser view. Every chat pane SHALL have its own chat (agent session, turns, project and prompts filter), independent of the other panes and of the item a browser view shows. A chat pane that closes SHALL end its chat; the chats stay in the project's stored chats.

#### Scenario: Two chat panes
- **WHEN** two chat panes are open and the owner sends a prompt in the first
- **THEN** the prompt and its reply show in the first pane only

### Requirement: A bubble's menu opens on a double-click
A double-click, Enter or Space on a reply, an event or a tool call SHALL open its menu; a plain click SHALL open nothing, so a click or a drag selects text. The menu of a reply or a tool call SHALL offer Turn into note and Turn into decision (live chat only), New chat from this and Copy. New chat from this SHALL start a new chat as New chat does, the entry's text in its message box, not sent.

#### Scenario: A plain click does not open a bubble's menu; a double-click, Enter and Space do, on replies, events and tool calls
- **WHEN** the owner clicks a reply, an event or a tool call once, then double-clicks it
- **THEN** the click opens nothing and the double-click opens its menu, for a reply or a tool call with Turn into note, Turn into decision, New chat from this and Copy

#### Scenario: New chat from this starts a new chat with the entry's text in the message box
- **WHEN** the owner chooses New chat from this on a reply while no turn runs
- **THEN** a new, empty chat starts and its message box holds the reply's text, not sent

### Requirement: Tool calls read as code and every entry says its time
A tool call's bubble SHALL say on its title line which tool it used and its status, and show its command and its output as separate monospace blocks whose long lines wrap. Every prompt and bubble of the chat SHALL show its day and time as the feed says it (Fri 14:58); a stored chat's entries SHALL show their prompt's.

#### Scenario: A tool call shows which tool on its title line, its command and its output as code, long lines wrapped
- **WHEN** the agent runs a tool that answers with output
- **THEN** its bubble reads tool:, the tool's name and its status, then the command in one code block and the output in another

#### Scenario: Every chat entry shows its day and time
- **WHEN** a turn shows replies, a plan, a tool call, a permission and events
- **THEN** the prompt and each bubble show their day and time, like Fri 14:58

### Requirement: The prompts browser opens over the chat on a click of the strip
A click on the chat's prompt strip, not on a dot, SHALL open the prompts browser over the chat's column; a click on a dot SHALL jump to its prompt and open nothing. The browser SHALL hold only the select prompts list; the chat SHALL have no three-dots button. Clicked again the browser SHALL stay open; its close button, Esc or Jump SHALL close it. In a chat pane it SHALL act on that pane's chat.

#### Scenario: A click on the bubbles navigation opens the prompts browser over the chat; a click on a dot jumps to its prompt
- **WHEN** the owner clicks a dot of the strip, then the strip beside the dots
- **THEN** the dot's click jumps to its prompt and opens nothing, and the other click opens the browser over the column with the prompts list and nothing else

### Requirement: The tracked chat's filters and chats are side-menu sections
While the side menu tracks a chat pane it SHALL show two sections for that pane's chat, each with its own header that folds and drags to the other menu: Chat filters (the event types and the search box) and Chats (New chat and the project's stored chats, newest first). They SHALL act on that pane's chat, SHALL go when a browser view is tracked, and SHALL NOT be drawn again by chat news that changes nothing they show.

#### Scenario: With a chat pane tracked the side menu has its Chat filters and Chats sections; a click on the pane's prompt strip opens only the prompts browser over the pane
- **WHEN** the side menu tracks a chat pane and the owner opens Chat filters and Chats, picks the event type replies, then clicks the pane's strip
- **THEN** the pane's chat shows only replies, Chats shows New chat and the stored chats, and the browser over the pane lists only the prompts

#### Scenario: The chat sections of the side menu are not drawn again when the tracked chat's agent session opens, and a filter button found before still works
- **WHEN** both sections are open for a tracked chat pane and the pane's agent session opens
- **THEN** neither section is drawn again and a click on a filter button drawn before acts
