# Feed threads and chats (#wi280)

Status: 14 Dec: spike A done (#n1141, shapes K and L below); B, K and L being built.

## Why

Owner, 2026-12-14: "I want to add chat capability into the feed." Today an agent chat lives in its own pane and the work item's feed only shows what the agent wrote to the board. The owner works on many items at once and wants to ask, watch and steer the agent from the item's feed, with the feed's own way of telling entry kinds apart, and to branch a conversation from any older entry.

## What is there today

- **Feed:** `TaskManager/Components/Pages/Worklog/Worklog.razor`, newest first, grouped by day. Rows come from `NotesApi.GetWorklog` (notes and events) plus git commits. Each kind has a `kind-<group>` class with its own colour and mark (`app.css`). Double-click opens the entry's menu.
- **Filter:** the Worklog block of the side menu (`Components/Layout/SideNav.razor`): one pill per kind, a "who" dropdown, a Days list. State is `WorklogFilters` (`AppState/UiService.cs`), per pane, not saved.
- **Add entry:** Ctrl+N opens `AddEntryMenu` (SideNav): Note n, Decision d, Bug b, Question q, Pending decision p, Subtask s, Link document l, Link test t, Link commit c.
- **Chat pane:** `TaskManager/Components/Chat/*` and `TaskManager/Agents/*`. The agent is `claude-agent-acp` over ACP. One append-only file per chat in the data folder (`ChatStore`), indexed in SQLite (`ChatIndex`, #wi263). The strip (`PromptStrip.razor`) replaces the scrollbar. `ChatBottomBar.razor` is the Settings label with the hover tray.
- **Link to items:** board events an agent writes carry `via = chat:<chatId>#p<n>`. "Turn into note / decision" exists for a reply.
- **Retention:** chats older than 90 days (a setting) move to the trash, counted from the chat's creation (`ChatStore.Prune`).
- **Sandbox:** `Agents/Sandbox/SandboxLauncher.cs`: one Docker `sbx` sandbox per repository, `openspec/` hidden, `.git` mounted read-only (so the agent cannot commit today), mounts fixed at creation. The push block is a deny rule in `managed-settings.json` (harness level only). The Claude login lives inside the sandbox.

## What others do

- **Docker Sandboxes** were reported (by a search summary) to give each agent a git worktree with `--branch <name>`; the spike found no such flag in sbx v0.53.0 nor in those pages (#n1141). A plain mounted worktree has no git access. `--clone` is the alternative: a private clone the owner fetches from. https://docs.docker.com/ai/sandboxes/workflows/git/ , https://docs.docker.com/ai/sandboxes/usage/
- **Docker Sandboxes network policy** can deny by default and allow named hosts, and can deny by HTTP method and path. No source confirms a recipe for refusing `git push` only; the spike tests it. https://docs.docker.com/ai/sandboxes/security/policy/
- **Our own earlier research** (`claude-sandbox-research-2026-11-25.md`): a `.git` shared between Linux git in the sandbox and Windows git on the host breaks worktree paths and the index. That is why `.git` is read-only today.
- **Chat products** (Claude, ChatGPT) branch a conversation when an earlier prompt is edited. They fork the session. We do not need that: a thread starts a new session that is told where in the feed it begins.

## Decisions

Each is also a decision note on #wi280.

1. Chat rows are shown in the feed from the chat index. Nothing of a chat is written to `openspec/`. To keep a prompt, reply or command, the owner turns it into a note, decision or another feed entry (#n1124).
2. One feed-chat per work item. Every ask in the item's feed continues it. Threads are the only branches.
3. A thread is a new agent session told "the feed of #wiN up to entry X". No session fork.
4. The context hint is one pointer line (which item, read it with the board tools, the cut-off time), not the feed's text. It is shown in the feed as its own row: injected prompts are never hidden.
5. The feed stays newest on top. Chat rows are placed by their timestamps and carry the chat pane's event tags.
6. What is shown is the feed filter's job: new pills Asks, Replies, Commands, Threads. With "who: everyone" and no pill off, every chat row shows. Double-click on an ask offers "Show replies" for that ask when the filter hides them.
7. The strip's dots show only under "who: everyone". They mark the entries the owner created, coloured like the feed's kind marks.
8. Every chat has a number (`c41`) shown beside its name. A feed-chat is `<item title>-feed`, a thread `<item title>-feed-<thread name>`; threads are `thread-2`, `thread-3` until renamed. A chat is never named by its first prompt, free chats included.
9. Retention counts from a chat's last activity, not its creation.
10. One worktree per work item, on branch `wi<N>`, shared by the item's feed-chat and threads. A chat on the main branch (chat pane) merges it. The app never deletes a worktree by itself.
11. Agent rules exist at two levels, harness and sandbox, and the settings show them apart. Pushing to the origin is blocked at both.
12. Add entry gains Ask (a), which uses the chat input with its settings bar, resizable, and Run command (r), which runs the owner's shell command in the item's sandbox and worktree.

## Design

### Chat identity (chunk B)

The `chat` head line gains `no` (the number, from a counter file in the chats folder), `name`, `item`, `thread` and `anchor` (the feed entry a thread starts from). Renaming appends a `name` line, since the file is append-only. The index gets matching columns. `Prune` uses the file's last write time.

### The hint (chunk C)

`board_get` gains `until` (the mirror of `since`). The first prompt of a feed-chat or thread is preceded by the pointer line; a later prompt gets a one-line "the feed has new entries since <time>" only when it has. The line is stored as a prompt line marked `injected`, so it is indexed and shown.

### Chat rows in the feed (chunk D)

The feed merges the indexed lines of every chat whose head names the item: asks, replies, commands (tool calls), pending permissions, injected lines, and one row per thread. Each gets a filter group and a `kind-` colour. "Who" is the owner for asks and the agent for the rest. While a turn runs the feed listens to the live session, so rows appear as they stream.

A feed-chat's live session is shared: the feed and a chat pane showing the same chat use one `ChatSession`, looked up by chat id. Today sessions are keyed per pane (`ChatSessions.cs`).

### Ask (chunk E)

Add entry → Ask (a) opens `ChatInput` with `ChatBottomBar` where a new note opens, resizable as in the chat pane. Sending starts or continues the item's feed-chat. A pending command is a red row with the chat pane's allow and deny buttons.

### Menus (chunk F)

- Ask: Show replies (when hidden), Edit and ask again (makes a thread), Turn into note / decision / bug / question.
- Reply, command: Turn into note / decision (the existing code, extended to prompts and commands).
- Any entry: Ask from here (makes a thread anchored at it).
- Thread: Expand here, Open in a new pane, Rename.

### Strip (chunk G)

`PromptStrip` in the feed: the thumb scrolls; clicking the strip off a dot opens the side menu's Worklog filter; dots follow decision 7.

### Threads (chunk H)

A thread is a chat with `item`, `thread` and `anchor` in its head. Its row sits in the feed at its creation time. Expanded, its rows join the feed by timestamp with a thread mark. "Open in a new pane" opens a feed pane that shows only the thread's rows.

### Run command (chunk I)

Add entry → Run command (r): one line, run with `sbx exec` in the item's sandbox and worktree (bash there; PowerShell on this computer when the project runs unsandboxed). The command and its output are a row of the feed-chat (a new `run` line kind), so they expire and convert like the rest. The sandbox rules apply to it; the harness rules do not, since no harness runs it.

### Chats menu (chunk J)

`ChatList` groups its rows: Feed chats, Thread chats, Chats. Each row shows the number and the name.

### Worktrees (chunk K) and rules (chunk L)

Shaped by the spike (decision #n1141, 14 Dec). `sbx` v0.53.0 has no `--branch` (only `--clone`); the docs' host-worktree route gives no git inside. So the app makes the worktree itself:

- **K.** The chat settings bar gets "Work in the item's worktree". With it on, the item's chats run in a worktree made on the host (`git worktree add`, **without** relative paths: the sandbox's git 2.47 rejects `extensions.relativeWorktrees`) on branch `wi<N>/work`, in a folder **outside** the repository the main sandbox mounts. One sandbox per item (`<project sandbox>-wi<N>`, with `--memory` set), since mounts are fixed at creation; the global Claude login serves it, no new login. Mounts: the worktree read-write; the main `.git` read-only except `worktrees/wi<N>`, `objects`, `refs/heads/wi<N>`, `logs/refs/heads/wi<N>` read-write; the worktree's `commondir` and `gitdir` as single read-only files; a Linux-form `.git` file read-only over the worktree's `.git`; an empty read-only `openspec/`. On the host, `git update-index --skip-worktree` on the tracked openspec files so `git add -A` never commits the board as deleted.
- **L.** Settings show two blocks: "Harness (Claude Code)" (the managed-settings rules, push denied as today) and "Sandbox" (network policy). The sandbox block refuses pushes for every git host the owner allows: `sbx policy deny network --sandbox <name> <host> --method ANY --path '/**/git-receive-pack'` and `--method ANY --path '/**/info/refs' --query service=git-receive-pack`, re-added at every create (rules go with `sbx rm`). Port 22 (ssh) is never allowed.

Security (from the spike): a writable `.git/worktrees/<n>/commondir` lets the agent point host git at a config with `core.fsmonitor` and run code on the host at the next `git status` (shown in the spike). The single-file read-only mounts close it and are required, with a test. `config.worktree` stays writable but ignored while `extensions.worktreeConfig` is off: the app checks that it is off and refuses to make a worktree otherwise. Harmless noise: ref updates print a `packed-refs.lock` read-only error with exit 0.

## Risks

- **A writable `.git` in the sandbox.** Worktrees and merging by a sandboxed chat on main both need git writes, which the current read-only mount forbids on purpose (path and index breakage, and a hook or config an agent writes would run on the host). The spike must show `--branch` avoids this; if it does not, the fallback is clone mode, with the owner's side fetching the branch.
- **One sandbox per repository, mounts fixed at creation.** `--branch` may mean one sandbox per worktree, and each new sandbox needs its own Claude login today. The spike checks whether one login can serve them.
- **A merge chat on main** needs a writable main checkout. If the sandbox cannot give that safely, that chat runs unsandboxed, which the owner has to accept.
- **Feed size.** Tool output makes many rows. The pills are off-by-default candidates if the feed gets slow; measured in chunk D, not guessed.

## Chunks

| # | Chunk | Depends on | Test class |
|---|---|---|---|
| A | Spike on real `sbx`: a worktree per work item with `--branch` (git works inside, host paths intact, one login), and a push refused by sandbox policy. Result recorded as a decision. | | none (a written finding) |
| B | Chat identity: number, name, item, thread, anchor; rename; retention by last activity; index columns | | `NamingAndKeepingChatsTests` |
| C | `board_get until` and the feed hint, stored and shown as an injected row | B | `TellingTheAgentWhereTheFeedIsTests` |
| D | Chat rows in the feed, their marks and tags, the four pills, live while a turn runs, one session per chat | B | `ShowingChatsInTheFeedTests` |
| E | Add entry → Ask: the chat input in the feed, resizable; pending command row | D | `AskingFromTheFeedTests` |
| F | Entry menus: show replies, turn into a note, ask from here, edit and ask again | D | `ChatEntryMenusTests` |
| G | The strip in the feed and its dots | D | `FeedStripTests` |
| H | Threads: created, shown, expanded, opened in a pane, renamed | C, F | `FeedThreadsTests` |
| I | Add entry → Run command | E | `RunningACommandFromTheFeedTests` |
| J | Chats menu groups, numbers and names | B | `ChatsMenuGroupsTests` |
| K | Worktree per work item | A | `WorkingInTheItemsWorktreeTests` |
| L | Rules at harness and sandbox level; push blocked in the sandbox | A | `AgentRulesAtTwoLevelsTests` |
| M | Delta specs, the whole suite, the check in the running app | all | |

B, then C, D and J in parallel; E, F, G after D; H and I last. A runs first and alone; K and L follow it and touch only `Agents/Sandbox/` and the settings form, so they run beside the feed chunks.

## How it will be verified

- Each chunk: its unit tests red first, then green, with fakes for the agent and `sbx` as the existing chat and sandbox tests do.
- The whole suite green after every merge.
- In the running app (`dotnet publish TaskManager -p:PublishProfile=dist`), on a demo repository: ask from a feed, watch the reply and a pending command arrive newest on top, allow it, filter the rows away and bring one ask's replies back, turn a reply into a note, make a thread from an older entry, open it in a pane, find both chats by number in the chats menu, run `git status` with Run command, and see `git push` refused inside the sandbox with the harness rule removed.
