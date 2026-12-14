## ADDED Requirements

### Requirement: Chat rows in the feed
A work item's feed SHALL show the asks, replies, commands (the agent's tool calls), pending permissions, commands the owner ran and threads of the item's chats as feed rows, read from the chat index on this computer and never written to `openspec/`. The rows SHALL be placed by their own timestamps among the notes and events, newest on top, each with its own kind colour and mark and the chat pane's tags, and SHALL appear as they stream while a turn runs.

#### Scenario: An ask and its reply
- **WHEN** the owner asks in the feed of #wi12 and the agent answers
- **THEN** the ask and then the reply appear at the top of #wi12's feed as they stream, and no file under `openspec/` changes

#### Scenario: Another item's chat
- **WHEN** a chat belongs to the feed of #wi13
- **THEN** none of its rows show in the feed of #wi12

#### Scenario: After a restart
- **WHEN** the app is started again
- **THEN** the feed shows the item's chat rows from the chat index, in the same places as before

### Requirement: Filter pills for chat rows
The feed filter SHALL have the pills Asks, Replies, Commands and Threads beside the other kinds. Asks and the injected hint SHALL count as the owner's, replies, commands, permissions and threads as the agent's for "who". With "who: everyone" and no pill off, every chat row SHALL show.

#### Scenario: Replies off
- **WHEN** the owner turns the Replies pill off
- **THEN** the item's replies leave the feed and its asks and commands stay

#### Scenario: Who is the owner
- **WHEN** the owner picks "who: owner"
- **THEN** asks and the hint rows show, and replies, commands and threads do not

### Requirement: Ask in Add entry
The feed's Add entry menu SHALL offer Ask (key a). Ask SHALL open the chat pane's input with its settings bar at the top of the feed, resizable as in the chat pane; sending SHALL start or continue the item's one feed-chat.

#### Scenario: Ask from the feed
- **WHEN** the owner presses Ctrl+N then a on #wi12's feed, types a prompt and sends it
- **THEN** the input with its settings bar was at the top of the feed, and the ask and the agent's reply appear as rows of #wi12's feed-chat

#### Scenario: A second ask continues the chat
- **WHEN** the owner asks again in the same feed, also after an app restart
- **THEN** the ask goes to the same feed-chat, not a new one, and the input is not read only

### Requirement: Run command in Add entry
The feed's Add entry menu SHALL offer Run command (key r), which runs one line of shell in the item's sandbox (bash; PowerShell on this computer when the project runs unsandboxed), in the item's worktree when the project works in item worktrees, and shows the command, where it ran, its output and exit code as a run row of the feed-chat.

#### Scenario: Run a command
- **WHEN** the owner presses Ctrl+N then r, types `git status` and presses Enter
- **THEN** a run row shows the command, where it ran and its output, newest on top

### Requirement: Pending commands are answered in the feed
A permission the agent asks for SHALL be a row of the feed with the chat pane's allow and deny choices; answering it there SHALL answer the agent.

#### Scenario: Allow a command
- **WHEN** the agent asks to run `git status` and the owner picks allow on its feed row
- **THEN** the command runs, its row shows the result and the pending row goes

### Requirement: Chat row menus
Double-click on a chat row SHALL open its menu: an ask offers Show replies (when the filter hides some of its replies) or Hide replies, Turn into a note, decision, bug or question, Edit and ask again, and Ask from here; a reply or command offers the conversions and Ask from here; any other feed entry offers Ask from here. Show replies SHALL show that ask's replies and commands in this view only, never saved.

#### Scenario: Show replies
- **WHEN** "who: owner" hides the replies and the owner double-clicks an ask and picks Show replies
- **THEN** that ask's replies and commands show, and the other asks' stay hidden

### Requirement: Turning chat rows into notes
Turning a chat row into a note, decision, bug or question SHALL write that entry on the item, linked back to the chat line.

#### Scenario: Turn a reply into a note
- **WHEN** the owner double-clicks a reply and picks Turn into a note
- **THEN** a note with the reply's text is added to the item and lasts after the chat expires

### Requirement: The feed's strip
The feed SHALL have the chat pane's strip in place of its scrollbar. Under "who: everyone" the strip SHALL show a dot for each entry the owner created, coloured like its kind mark; under any other "who" it SHALL show no dots. A click on a dot SHALL scroll to its entry; a click on the strip off a dot SHALL open the Worklog filter in the side menu.

#### Scenario: Jump to an entry
- **WHEN** the owner clicks a dot on the feed's strip
- **THEN** the feed scrolls to that entry

#### Scenario: Open the filter
- **WHEN** the owner clicks the strip where there is no dot
- **THEN** the side menu shows the Worklog filter

### Requirement: Feed threads
Ask from here on an entry, or Edit and ask again on an ask, SHALL start a thread: a new chat of the item, anchored at that entry, in its own agent session, never a fork. A thread SHALL be one row in the feed at its creation time showing its name, number and anchor, collapsed by default. Its menu SHALL offer Expand here (or Collapse), which joins its rows to this view by timestamp, Open in a new pane, which shows a feed of only the anchor and the thread's rows, Rename, and Ask in this thread.

#### Scenario: Ask from an older note
- **WHEN** the owner picks Ask from here on #n40 and sends a prompt
- **THEN** a thread row appears, expanded, with the ask and its reply under it, and the feed-chat is unchanged

#### Scenario: Open a thread alone
- **WHEN** the owner picks Open in a new pane on a thread row
- **THEN** a new pane shows the item's feed with only the anchor entry and the thread's rows

#### Scenario: Rename a thread
- **WHEN** the owner renames thread-2 to "layout"
- **THEN** the thread's chat is named `<item title>-feed-layout`

### Requirement: The context hint
The first prompt of a feed-chat or thread SHALL be preceded by one pointer line: the item, to read its feed with the board tools, and, for a thread, the cut-off time of its anchor (`board_get until`). A later prompt of a feed-chat SHALL get one line naming the time since which the feed has new entries, only when it has entries the chat did not write. The line SHALL be stored and shown as an injected row, never hidden.

#### Scenario: First ask
- **WHEN** the owner sends the first ask of #wi12's feed
- **THEN** a hint row naming #wi12 and `board_get id=12` shows just before the ask, and the agent received it

#### Scenario: A thread's cut-off
- **WHEN** the first ask of a thread anchored at #n40 is sent
- **THEN** its hint names the time of #n40 as `until`

### Requirement: Chat numbers, names and retention
Every chat SHALL have a number (c41) shown beside its name and never be named by its first prompt: a feed-chat is `<item title>-feed`, a thread `<item title>-feed-<thread name>` with threads named thread-2, thread-3 until renamed, any other chat `chat-<number>`. The chats menu SHALL group chats as Feed chats, Thread chats and Chats. A chat SHALL move to the trash when its last activity, not its creation, is older than the retention.

#### Scenario: The chats menu
- **WHEN** #wi12 has a feed-chat and one thread and the owner opens the chats menu
- **THEN** Feed chats lists `c41 <title>-feed` and Thread chats lists `c42 <title>-feed-thread-2`

#### Scenario: An old chat still in use
- **WHEN** a chat was created 120 days ago and written to yesterday, with 90 days of retention
- **THEN** it stays

### Requirement: Item worktrees
With the project's "Work in the item's worktree" on, an item's chats and run commands SHALL work in a git worktree made on the host beside the repository (`<repository>.worktrees\wi<N>`) on branch `wi<N>/work`, in a sandbox of the item's own. The app SHALL refuse to make a worktree when `extensions.worktreeConfig` is on, and SHALL never delete a worktree itself.

#### Scenario: Work in the worktree
- **WHEN** the setting is on and the owner runs `git status` from #wi12's feed
- **THEN** it runs in `<repository>.worktrees\wi12` on branch `wi12/work`

### Requirement: An item sandbox's mounts
An item's sandbox SHALL mount only the worktree, and of the repository's `.git` only the item's worktree folder, objects and `wi<N>` branch refs writable, with the worktree's `commondir` and `gitdir` files read-only and the board folder hidden.

#### Scenario: The agent cannot redirect host git
- **WHEN** the agent in the item's sandbox writes to `.git/worktrees/wi12/commondir`, `.git/config` or another branch
- **THEN** the write is refused as read-only

### Requirement: Pushes are refused at two levels
The agent's rules SHALL be shown in the settings in two blocks, Harness (Claude Code) and Sandbox. Pushing to a git host SHALL be denied by the harness rules and, independently, by every sandbox's network policy, which SHALL refuse git's receive-pack requests to every allowed git host and SHALL never allow ssh.

#### Scenario: Push from Run command
- **WHEN** the owner runs `git push` with Run command in an item's sandbox
- **THEN** the push is refused with 403 by the sandbox policy, while fetching still works

#### Scenario: Settings show both levels
- **WHEN** the owner opens the chat settings page
- **THEN** it shows a Harness (Claude Code) block and a Sandbox block, each with the push refused
