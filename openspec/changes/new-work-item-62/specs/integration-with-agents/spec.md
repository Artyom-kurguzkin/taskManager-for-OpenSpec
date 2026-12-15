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

### Requirement: Tool calls read as code, long blocks fold, and every entry says its time
A tool call's entry SHALL say on its title line which tool it used and its status, and show its whole command as a monospace block whose long lines wrap. Its output, a diff, or a reply's code block longer than six lines SHALL show its first six lines with Show all, which unfolds it in place, then Collapse; no block in the chat SHALL scroll on its own. Every prompt and entry SHALL show its day and time as the feed says it (Fri 14:58).

#### Scenario: A tool call shows its tool and status, its command wrapped and its long output collapsed to its first lines
- **WHEN** the agent runs a command whose output has 40 lines
- **THEN** its entry shows the tool's name and status, the whole command, and the output's first six lines with Show all 40 lines, which shows every line and becomes Collapse

#### Scenario: A long code block in a reply is collapsed to its first lines; a short one shows whole
- **WHEN** a reply holds a code block of 30 lines and one of a single line
- **THEN** the long block shows its first six lines with Show all, and the short one shows whole

#### Scenario: No block inside the chat scrolls on its own
- **WHEN** the chat shows a long tool output, a diff or a long code block
- **THEN** none of them has a scroll bar of its own; only the chat's column scrolls

#### Scenario: Every chat entry shows its day and time
- **WHEN** a turn shows replies, a plan, a tool call, a permission and events
- **THEN** the prompt and each entry show their day and time, like Fri 14:58

### Requirement: The prompts browser opens over the chat on a click of the strip
A click on the chat's prompt strip, not on a dot, SHALL open the prompts browser over the chat's column; a dot's click SHALL jump to its prompt. The browser SHALL list only the prompts of the chat shown, oldest first, with their day and time, as plain lines; a click on one SHALL scroll the chat to it and close the browser, Shift+click SHALL select it for the filter. Its close button or Esc SHALL close it. The strip SHALL sit at the pane's right edge.

#### Scenario: A click on the bubbles navigation opens the prompts browser over the chat; a click on a dot jumps to its prompt
- **WHEN** the owner clicks a dot of the strip, then the strip beside the dots
- **THEN** the dot's click jumps to its prompt and opens nothing, and the other click opens the browser over the column with the prompts list and nothing else

#### Scenario: The prompts browser lists this chat's prompts in order, and a click on one jumps the chat to it and closes the browser
- **WHEN** the owner opens the prompts browser of a chat with three prompts and clicks the second
- **THEN** the browser listed the three prompts oldest first with their times, the chat scrolls to the second prompt, the browser closes and nothing is selected

#### Scenario: The prompt strip sits at the very right edge of the chat pane
- **WHEN** a chat pane is shown
- **THEN** its prompt strip touches the pane's right edge, with no space to its right

### Requirement: The chat column scrolls by the strip's thumb
The chat's column SHALL show no scrollbar of its own. The prompt strip SHALL carry a thin muted thumb in the dots' column, behind them, in the strip's colours, that says where the column is scrolled to and how much of it is shown; it SHALL go while the column does not scroll. A click on the thumb SHALL count as a click on the strip.

#### Scenario: The chat column's scrollbar is a thin thumb on the prompt strip, not a bar of its own
- **WHEN** a chat's column is longer than the pane and the owner scrolls it
- **THEN** the column shows no scrollbar of its own, and a thin thumb in the strip's colours moves along the dots to where the column is scrolled to

### Requirement: Chat entries are divided by lines, not bubbles
The chat SHALL draw the prompt and each reply, event, tool call, plan and permission as plain text on the pane, not in rounded boxes, with a straight line between entries as the feed has. Each entry SHALL name its kind with a small tag filled with the kind's theme colour and a solid mark of that colour on its left; no kind SHALL be shown by a coloured outline.

#### Scenario: Chat entries are separated by straight lines, not bubbles, each kind named by a solid coloured tag
- **WHEN** a turn shows the prompt, replies, events, a tool call and a permission
- **THEN** each is plain text under a straight line, tagged prompt, reply, event, tool or permission in its kind's solid colour, with no rounded box

### Requirement: The tracked chat's filters and chats are side-menu sections
While the side menu tracks a chat pane it SHALL show two sections for that pane's chat, each with its own header that folds and drags to the other menu: Chat filters (the event types and the search box) and Chats (New chat and the project's stored chats, newest first). They SHALL act on that pane's chat, SHALL go when a browser view is tracked, and SHALL NOT be drawn again by chat news that changes nothing they show.

#### Scenario: With a chat pane tracked the side menu has its Chat filters and Chats sections; a click on the pane's prompt strip opens only the prompts browser over the pane
- **WHEN** the side menu tracks a chat pane and the owner opens Chat filters and Chats, picks the event type replies, then clicks the pane's strip
- **THEN** the pane's chat shows only replies, Chats shows New chat and the stored chats, and the browser over the pane lists only the prompts

#### Scenario: The chat sections of the side menu are not drawn again when the tracked chat's agent session opens, and a filter button found before still works
- **WHEN** both sections are open for a tracked chat pane and the pane's agent session opens
- **THEN** neither section is drawn again and a click on a filter button drawn before acts

### Requirement: A plan to approve reads as markdown and an approved plan is kept
A plan the agent asks the owner to approve (ExitPlanMode's Approve Plan) SHALL be drawn as markdown, not as monospaced raw text, in every ask of an item's chats, and SHALL stay readable after it is answered. When the owner answers with a Yes option, the plan SHALL be written to the project's plans folder as `<title-slug>-<yyyy-MM-dd>.md`, never over a file, and linked to the item whose chat asked.

#### Scenario: The plan reads as markdown
- **WHEN** an item's chat asks to approve a plan that has a heading, emphasis and a list
- **THEN** the feed's command entry shows a heading, bold text and list items, and no monospaced block of the plan

#### Scenario: A plan in a thread's later ask
- **WHEN** the agent asks to approve a plan in the second ask of a thread of the item's feed
- **THEN** the feed shows the plan as markdown under a pending command entry and the permission with its Yes and No options, and the item wears the red dot until the owner answers

#### Scenario: Approving keeps the plan
- **WHEN** the owner picks Yes, manually approve edits for a plan whose first heading is Keep the sign-in
- **THEN** the plans folder holds keep-the-sign-in-2026-12-16.md with the plan, the item's plan links it, the command entry still shows the plan once the turn is over, and a second approval the same day writes -2 beside it

#### Scenario: An item that has a plan
- **WHEN** the owner approves a plan for an item that already links a plan
- **THEN** its plan stays and the new file is added to its docs

#### Scenario: Not approved
- **WHEN** the owner answers No, keep planning
- **THEN** no file is written and nothing is linked

### Requirement: A work item waiting for the owner wears a red dot
An item whose chat currently waits on the owner (a permission to answer, a question, a plan to approve) SHALL show a second, red dot beside its dot on its board card, list row and calendar row alike, read from one shared set. The dot SHALL go once the request is answered or the chat ends.

#### Scenario: A chat waits for a permission
- **WHEN** the agent of an item's chat asks a permission and the owner has not answered
- **THEN** the item's card, list row and calendar row show a red dot after the uncommitted one, and no other item does

#### Scenario: Answered or ended
- **WHEN** the owner answers the request, or the chat ends with it open
- **THEN** the red dot is gone from all three views

### Requirement: A running ask of the feed shows its commands as they stand
While an ask of an item's feed-chat or of one of its threads runs, the feed SHALL draw its rows from the running turn: a command that has not completed SHALL show as pending or running, never as ended, from the first ask of a thread to its last. Only a command of a turn that is over and never reported its end SHALL show as ended.

#### Scenario: A pending command of a thread's second ask
- **WHEN** a thread's second ask is running and its first command is announced but not run
- **THEN** the feed shows that command as pending, and as completed once it completes

### Requirement: Esc puts the feed's Ask away without stopping the agent
In an item's feed, Esc in the Ask input SHALL close the input, also while its ask runs; it SHALL NOT cancel the running turn. A chat pane's Esc SHALL still cancel the turn it runs.

#### Scenario: Esc right after sending
- **WHEN** the owner sends an ask from the feed and presses Esc while its first command waits to run
- **THEN** the input closes, no cancel reaches the agent and the command runs and completes
