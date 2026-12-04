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

### Requirement: The prompts filter is a section of the side menu
The prompts filter (select prompts, event types, search and the stored chats) SHALL be a section of the side menu, shown while the menu tracks a chat pane and acting on that pane's chat. The chat pane SHALL keep only its banners (a stored chat shown, a filter on), and its strip's button SHALL open the menu on that section.

#### Scenario: Tracking a chat pane
- **WHEN** the side menu tracks a chat pane and the owner opens its Prompts section and picks the event type replies
- **THEN** that pane's column shows only its replies

#### Scenario: Tracking a browser view
- **WHEN** the side menu tracks a browser view
- **THEN** the side menu has no Prompts section
