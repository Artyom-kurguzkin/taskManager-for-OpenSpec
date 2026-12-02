# Agent chat panel over ACP (#wi247)

**Status:** plan, 2026-12-01. Nothing is built. Planning only; no code, test or openspec file was changed. It depends on #wi246 C1 (the event envelope, built and staged) and uses #wi246 C3/C4 (item and note commands write JSON events). Sources: [activegraph-acp-research-2026-12-01.md](activegraph-acp-research-2026-12-01.md) as [1]-[42] and [agent-chat-panel-acp-research-2026-12-01.md](agent-chat-panel-acp-research-2026-12-01.md) as [A1]-[A38]. The choice of .NET ACP library is settled by [acp-dotnet-libraries-research-2026-12-01.md](acp-dotnet-libraries-research-2026-12-01.md), which another agent is writing (see 2.1).

## 1. Why

The owner, 2026-12-01, with a wireframe: "i want something like this (triggered by ctrl+shift+.) working with claude code through acp. can it be done? planning only for now. the idea is that its outputs are mostly events or notes, sometimes just prompt answers (which i may want to turn into notes). what do you think?"

Later the same day:
- "agent controlled from within the app should be wrapped in docker sandbox"
- "the sandbox should force the agent to only use mcp to interact with the app and never touch/write files directly + control over available tools to it"
- "i mean board files ... so agent can only work on project files, but not on openSpec files"
- "open spec files will only be edited through mcp or by real users through gui"

### Can it be done

Yes. ACP is a small JSON-RPC protocol over a child process's stdin and stdout. Claude Code speaks it through Zed's adapter `claude-agent-acp` (v0.113.0, 2026-11-26) [A19][A20], and `sbx exec -i` can carry that pipe into the owner's existing Docker sandbox [A34][A35].

The app gives the agent its own board tools for the session. Each board change the agent makes is already an event in the item's log, so the panel shows events by reading the log back, linked to the prompt that caused them.

What is not off the shelf: there is no official .NET ACP SDK [25]; hiding `openspec/` inside the sandbox is one mount that still needs proving; and inline excalidraw rendering is its own piece of work (it is not in the first version).

### What the industry does

- **Editors as ACP clients.** Zed's agent panel has thread history, a per-hunk review of changes, model, mode and effort pickers in the composer, and token usage [A28][A29]. JetBrains configures agents in `acp.json` (`agent_servers` {command, args, env}) and shows ACP logs [A30].
- **Task boards as ACP clients.** Paca, AgentRQ, Orchestrator.inc and Kronos show humans and ACP agents sharing one board [27]. This app follows that pattern.
- **.NET desktop precedent.** XamlVisualEditor.Acp (net10, Avalonia, 2026-10-28) ships an ACP client with views [A31]. dotacp puts `IAcpClient` on StreamJsonRpc [A32].
- **Sandboxed agents.** Docker Sandboxes (sbx) run one microVM per project with a deny-all network and an MCP gateway that keeps tokens on the host. The owner's agent-sandbox project wraps it, and all 8 of its black-box checks pass [A34].
- **Diagrams in chat.** Claude renders Excalidraw through MCP Apps, as interactive HTML in hosts that support them [A33]. This app is not an MCP Apps host.

## 2. Design

The panel replaces today's empty `aside.right-panel` in MainLayout. It is drawn as the owner drew it, with no extra frames:

![The chat panel: the column of prompt, event bubbles and reply, the prompt strip at the right edge, the input pane under a drag line, and the bottom bar](agent-chat-panel-acp-layout.excalidraw.svg)

Read it like this: the grey bar on the panel's left border is the existing `data-split="right"` splitter. The column holds the turns in order, and the strip is a thin column at the right edge. The input pane sits under a horizontal drag line, and the bottom bar is the last row.

How the parts connect for one prompt (sections 2.1, 2.2, 2.5 and 2.8 give the detail):

![One prompt: the chat panel talks ACP to the adapter in the sandbox; the agent's board tool calls come back to the app's board tools, which write events the panel reads back as bubbles](agent-chat-panel-acp-runtime.excalidraw.svg)

### 2.1 The ACP client in the app

**Library or our own client (the owner's rule).** Use a community ACP library only if one fits our needs and is well supported. Otherwise write our own client. [acp-dotnet-libraries-research-2026-12-01.md](acp-dotnet-libraries-research-2026-12-01.md) settles which. This plan does not decide it.

Either way, the client sits behind a small interface of our own, so the rest of the app never sees the library:

```csharp
interface IAgentConnection : IAsyncDisposable
{
    Task<AgentInfo> InitializeAsync(CancellationToken ct);                   // initialize; capabilities, auth methods, modes, config options
    Task<SessionInfo> NewSessionAsync(string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct);
    Task<SessionInfo?> LoadSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct);  // null when not advertised
    Task<StopReason> PromptAsync(string sessionId, IReadOnlyList<ContentBlock> content, CancellationToken ct);
    Task CancelAsync(string sessionId);                                       // session/cancel (a notification)
    Task SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken ct);
    event Action<SessionUpdate> Updated;                                      // session/update stream
    Func<PermissionRequest, Task<PermissionOutcome>> RequestPermission { set; } // session/request_permission
    Func<McpRequest, Task<McpResponse>>? ServeMcp { set; }                    // MCP over ACP (2.2), when used
    event Action<string> Ended;                                               // the process exited or the pipe broke, with the reason
}
```

**Sizing assumption: our own client.** It reads and writes newline-delimited UTF-8 JSON-RPC 2.0 on stdio, with no Content-Length headers and stderr kept for logs [A18]. It is built on System.Text.Json, the way `McpShim` already frames lines. It needs about ten methods, a request table of id to TaskCompletionSource, and a reader loop. That is roughly 400 lines plus records for the v1 schema. StreamJsonRpc with `NewLineDelimitedMessageHandler` and `SystemTextJsonFormatter` is the middle road [A26][A27].

**Process.** The app does not run `claude-agent-acp` on the host. It runs it inside the project's sandbox (section 2.8) with this child process: `sbx exec -i rtm-<project> claude-agent-acp`.
- The adapter is installed in the sandbox image, pinned (`npm i -g @agentclientprotocol/claude-agent-acp@0.113.0`, Node 22+ [A21]).
- The image's `claude` is used through `CLAUDE_CODE_EXECUTABLE` [A19].
- Version upgrades are an image rebuild, which the template hash does already [A34].
- The command is a setting, so the hidden-app checks can use the fake agent and another agent can be added later.

**Methods used.**

| Method | Use |
|---|---|
| `initialize` | `protocolVersion: 1`. Client capabilities: `fs.readTextFile: false`, `fs.writeTextFile: false`, `terminal: false`, `auth.terminal: true`, `plan: {}`. Read back: `loadSession`, `promptCapabilities`, `mcpCapabilities`, `authMethods`. Never advertise fs or terminal: the adapter would then read and write through the client, which means on the host, outside the sandbox [A3][A19]. |
| `authenticate` | Only on `auth_required`. The Claude adapter's methods are terminal logins [A24]. The panel says "Log in to Claude in the sandbox" and runs `sbx exec -it rtm-<project> claude auth login` in a visible terminal, as `sandbox.ps1 login` does today [A34]. The app never sees the credential. |
| `session/new` | `cwd` is the repository's path inside the sandbox (2.8). `mcpServers` is the board, served for this session only (2.2). |
| `session/prompt` | The owner's text plus attachments (2.6). One prompt at a time per session. The response's `stopReason` closes the turn: `end_turn`, `max_tokens`, `max_turn_requests`, `refusal` or `cancelled` [20]. |
| `session/update` | `agent_message_chunk` (reply text), `agent_thought_chunk` (folded under the reply, collapsed), `tool_call` and `tool_call_update` (purple bubbles), `plan` (one replaceable bubble), `usage_update` (2.6), `config_option_update` and `current_mode_update` (bottom bar), `available_commands_update` (slash completion in the input) [20][A5][A12][A14][A15]. |
| `session/request_permission` | Shown inline (2.3). Answered `selected(optionId)` or `cancelled` [21]. |
| `session/cancel` | Esc in the input while a turn runs, or the stop button. A pending permission is answered `cancelled` [21]. |
| `session/load` | Only if `loadSession` is advertised, to continue an old chat on the computer that ran it (its session lives in that sandbox's `~/.claude`). `session/resume` [A10] is stable but needs v2 adapter paths, so it waits. |
| `session/set_config_option` | Model and mode (below). `session/set_mode` is deprecated [A4] and is not used. |

**Model and mode.**
- Both are ACP session config options: category `model` (the adapter's option id `model`) and category `mode` [A5][A6][A23]. The adapter has no `session/set_model` [A23].
- The bottom bar's **model** button lists the `model` option's values, and **mode** lists the `mode` option's values. For Claude those are Manual, Accept edits, Plan and Auto, plus Bypass only when the adapter allows it [A22].
- Both lists come from the agent, never from a hard-coded list. A `config_option_update` redraws them.
- "mode" is only what the agent offers. The sandbox has no modes (2.8).

**Errors and reconnect.**
- If the process exits or the pipe breaks, the column shows one line: "The agent stopped: <reason from stderr's last line>". A Reconnect action spawns a new process and does `session/load` when advertised, or a new session otherwise; the transcript stays visible either way.
- A JSON-RPC error on a request ends that turn with the error's message. A line that cannot be parsed is logged and skipped.
- Requests time out only by cancel, never on a timer, because turns can be long.
- Closing the app disposes every connection: cancel, then the process is killed after 3 s.

### 2.2 What the agent does, and what the panel shows

| Agent activity | Where it comes from | Bubble | Written to the board's event log? |
|---|---|---|---|
| Created an item (`board_create`, split, merge) | the item log: `created`, `made-from-subtask`, `merged-from` with this prompt's link | blue "event: created a task #wiN" | yes, it is the board change itself |
| Logged a note (`board_note`, plain or bug) | `note-added` kind note or bug | yellow "event: logged a note" | yes |
| Logged a decision (`board_note kind:decision`, `board_log kind:decision`) | `note-added` kind decision; `decision` | red "event: logged a decision" | yes |
| Any other board change (status, subtask ticked, link, `board_log` progress) | the item or project log | neutral grey, the event's `say` line (not in the drawing; the app's normal event colour) | yes |
| Edited a file, ran a command, read, searched, fetched | `tool_call` / `tool_call_update` (kind `edit`, `execute`, `read`, `search`, `fetch`, ...) [21] | purple "event: edited a file or used a tool", with title, status and the paths (diffs collapsed) | **no**, chat transcript only |
| Reply text | `agent_message_chunk`, joined per message | a normal reply, not an event | no |

**Why tool calls stay out of the event log.**
- The board's log is the board's history. It is synced to every computer and replayed (#wi246).
- A turn can make hundreds of tool calls. They are not board changes, and git already records the file edits.
- Replaying them would add noise without any state.
- The board tool calls themselves (`board_note` ...) also show as `tool_call` updates. The panel hides those, because the event bubble they caused stands in for them: one place per fact.

**How an event is linked to its prompt, without the agent's help.**
1. **Board tools over the ACP pipe (preferred).** `session/new` passes the board as an MCP server of type `acp` [A19]. The agent's MCP calls come back to the app on the same stdio pipe, and the app answers them in-process with the existing board tools (`AddBoardTools`).
   - The app knows the connection, so it knows the chat and the prompt in flight (prompts are serial per session).
   - It sets an AsyncLocal beside `BoardMcp.Caller`: `Session = (chatId, promptNo)`.
   - The event writer adds one optional envelope field, `"via":"chat:<chatId>#p<promptNo>"`. Old readers ignore it, as they do `cb` [A37].
   - Why `via` and not `cb`: `cb` names another event id that the fold and audit can follow. A prompt is not a board event (chats are stored apart, 2.5), so `cb` would dangle.
   - No token and no network route into the sandbox, and the agent cannot reach the board any other way.
2. **Fallback, if the `acp` server type fails the C3 spike: the sbx MCP gateway, as agent-sandbox does today** [A34]. The gateway registration carries `X-Rtm-Agent: Claude chat` and a per-sandbox `X-Rtm-Session`. The app then links an event to a prompt by its tool answer: `board_log` answers `#wi247 e6 found`, and the other tools answer with the item number. The panel takes that item's events by this agent within the turn's time window.

**Tool allowlist enforcement.** The board server refuses a tool that is not allowed for the session (2.8). With route 1 that check is in-process. With route 2 it is per project, keyed on the gateway's header.

### 2.3 Permission requests (not in the drawing)

**Smallest form.** The request is a bubble in the column at the point it happened. It uses the purple of the tool call it is about, shows the tool title, and has the agent's options as plain buttons: Allow once, Always, Reject. No dialog and no new frame.
- While a request waits, the input still takes text but does not send.
- The strip dot of the current prompt shows a small mark, so a waiting request is visible when scrolled away.
- Esc cancels the turn and answers `cancelled`.

**Fewer prompts.** Inside the sandbox they are rare. The image's root-owned managed settings allow Bash and Edit and ask only for WebFetch [A34], and the board server enforces the board allowlist itself. Unknown or missing answers are never approval [21].

**Auto-answer.** A per-project setting ("allow file edits and commands without asking inside the sandbox") answers `allow_once` for `edit` and `execute` kinds. Off by default.

### 2.4 Turn an answer into a note

- **The action.** A left click on a reply bubble opens the context menu, the same gesture as events. Its items are "Turn into note", "Turn into decision" and "Copy". On an event bubble the menu is "Open within work item's feed".
- **Where the note goes.**
  1. The work item shown in the active pane, if it shows one.
  2. Otherwise the examined item (ExaminePanel).
  3. Otherwise the chat's last-touched item (the item of its newest event).
  4. Otherwise the existing item picker asks.
- **Confirmation.** The chosen item is named in a one-line toast with Undo.
- **What it writes.** `NotesApi.Create` plus `SaveEdit`: the reply's markdown as the body, and the title from its first line or heading.
  - `by` is the owner, and `agentBy: Claude` / `agentAt` stamp the note, because the words are the agent's and still unreviewed.
  - The event is the ordinary `note-added` [#wi246 C4], with `via` set to the chat and prompt.
  - The reply bubble gains a small "→ #nN" link. The chat file records the note id; the reply text stays in the chat, as the note's copy is separate.

### 2.5 Chat storage

**Format.** One file per chat, `chats/<chatId>.jsonl`. The chat id is `yyyyMMdd-HHmmss-<origin4>`. The file is append-only, one JSON object per line:

| Line `k` | Fields |
|---|---|
| `chat` (first line) | `id`, `repo` key, `agent` (name, version), `created`, `computer` (origin), `sessionId` |
| `prompt` | `n`, `at`, `text`, `att[]` (name, type, size, sha256: references, never bytes) |
| `reply` | `n`, `text` (joined per message, not per chunk) |
| `tool` | `n`, `id`, `title`, `kind`, `status`, `paths[]`, `out` (at most 2 KB, redacted) |
| `event` | `n`, `item`, `eventId`, `kind`, `say` (a copy, so the chats list reads without the logs) |
| `perm` | `n`, `title`, `options`, `answer` |
| `note` | `n`, `reply`, `noteId`, `item` |
| `end` | `n`, `stopReason`, `usage` {used, size, cost} |

**Where.**
- Locally in `%LOCALAPPDATA%\RepoTaskManager\chats\<project key>\`. That is never the repository and never `openspec/`, so chats are kept separately from events, as the owner annotated.
- When the project has a board storage (folder or S3/R2, BoardStorage), the chats sync to `<storage>/chats/` as whole files with `WholeFilesOnly`, the way the attachments folder already syncs.
- One computer writes a chat (the one whose sandbox holds the session), so there is never a merge. Another computer sees it read-only, with "continue here" starting a new session.

**Association when loaded.**
- The `event` lines name event ids and items. Loading a chat resolves each id against the logs on this computer.
- Each bubble shows the event's current `say`. An event not synced yet shows its copy, greyed, with "not on this computer yet".
- The chats list shows each chat's item chips. The item's feed does not list chats in this version.

**Privacy: never stored.**
- `mcpServers` entries, env and headers.
- Anything from `authenticate`, the board token, the storage keys.
- Raw tool output beyond 2 KB.
- A redactor runs on every line before it is written. It removes `Bearer …`, `sk-ant-…`, AWS-style keys, `-----BEGIN … KEY-----` and the board token's value.
- Attachments are stored by reference only.

**Size and pruning.**
- A chat file stops recording tool output past 5 MB (one line says so).
- Chats older than 90 days (a setting) move to the sync's existing 30-day trash.
- A chat whose events touch an item that is not archived is kept.

### 2.6 Input, bottom bar, rendering

**Input pane.**
- A textarea. Enter sends, Shift+Enter is a newline, and Esc cancels a running turn. `/` completes the agent's slash commands [A14].
- A horizontal splitter (`data-split="chat-input"`) above it sets its height. That needs the existing splitter mechanism to learn `aria-orientation="horizontal"`; double-click resets it, and the height is saved per computer.

**Attachments.**
- A file picker and paste.
- An image becomes an `image` block only if `promptCapabilities.image` is true [A2][A3].
- A file in the repository becomes a `resource_link` with its path inside the sandbox; that needs no capability.
- Other files become an embedded `resource` only with `embeddedContext`. Otherwise the button says why it refuses.

**Bottom bar.**
- `attachments | model | mode | Settings`, as drawn.
- The model button's tooltip shows `usage_update` (context used of size, and cost when given) [A13]. One place, no new row.

**Settings.** A popover from the bottom bar:
- Connection: agent command, sandbox state, image built or not, Log in.
- The tool allowlist (2.8), auto-answer (2.3), and chat retention.

**Rendering.**
- Replies go through `Ui.Markdown` (Markdig with raw HTML disabled, SafeLinks, and #wiN/#nN linked) [A36 for the app's own code]. That covers code blocks, tables, task lists and links.
- Code blocks get a copy button. No new markdown engine.

**Excalidraw "like the Claude app does": not in the first version (chunk C8).**
- The Claude app renders it as an MCP App [A33]. This app would need to detect a scene (a fenced `excalidraw` block, or the `elements` input of an excalidraw `create_view` tool call) and render it in the WebView.
- The way to do that is the `@excalidraw/utils` `exportToSvg` bundled locally in `wwwroot` (pinned, no CDN), to a sanitised inline SVG with "Open in excalidraw.com" and "Save .excalidraw".
- It costs a JS bundle of several MB and its own tests, so it comes after the panel works.
- Until then such a block shows as a collapsed code block with "Save .excalidraw".

### 2.7 Prompt strip and its overlay

**Collapsed strip.**
- One dot per owner prompt, at its proportional position in the column.
- Hover shows a tooltip with the prompt's first 200 characters and its time. A click scrolls the column to that prompt.
- A dot with a waiting permission or a failed turn has a mark.

**Expanded overlay.** A double-click on the strip opens it over the column, the way the second drawing shows. It has no frame beyond the overlay's own edge.

![The overlay: select prompts, a draggable divider, event-type filters with a search box, and the list of chats](agent-chat-panel-acp-overlay.excalidraw.svg)

Top to bottom:
1. **"select prompts"**: the prompts of this chat with their times. A click toggles selection (highlighted), and a click with the context menu offers "jump".
2. **A draggable divider** (horizontal, the same splitter as the input pane).
3. **"filters": event type.** A picker with the kinds of 2.2: created a task, logged a note, logged a decision, other board events, edited a file or used a tool, replies.
   - The column behind shows only the matching bubbles of the selected prompts.
   - With nothing selected it searches all prompts, as annotated.
   - A text box filters by words in prompts and replies.
   - A left click on a result opens the context menu, "Open within work item's feed".
4. **"Chats: first prompt [day/time]"**: the stored chats of this project (2.5), newest first. A click loads one into the column.

Double-click on the strip or Esc closes the overlay. The filter choice is kept per computer.

**"Open within work item's feed"** navigates the active pane to `item/<id>`, scrolls its worklog to the event, and flashes it, as `flashNote` does for notes. The worklog gains `data-event="<event id>"` on JSON-event rows for that.

### 2.8 The agent runs in a Docker sandbox

**The governing rule, in the owner's words (2026-12-01):** "open spec files will only be edited through mcp or by real users through gui". The sandbox enforces the first half for agents the app runs:
- the board folders are hidden from the agent's view;
- the board is reachable only through the board MCP tools, served outside the sandbox by the app.

The agent sees and edits the project's other files normally. There is one behaviour and no sandbox modes.

**What agent-sandbox does today** (C:\Users\artyo\Documents\5-mine\agent-sandbox, commit 246008e, 8 of 8 checks pass on this computer [A34]):
- **Runtime.** sbx (Docker Sandboxes, microVMs) v0.53.0, with one long-lived sandbox per project folder.
- **Image.** The template is built from `Dockerfile`: `docker.io/sbx/claude:2.1.331` plus PowerShell 7, .NET SDK 10 and Node LTS, and a root-owned `/etc/claude-code/managed-settings.json` (bypassPermissions; allow Bash, PowerShell, Edit, WebSearch and `mcp__mcp-gateway__*`; ask for WebFetch; deny git push). sudo and the docker group are removed. The template is rebuilt only when the hash of `Dockerfile` and `managed-settings.json` changes.
- **"Protect openspec".** This does **not hide** the folder. `-Protect openspec` adds a second bind mount of `<project>\openspec` with `:ro` over the same path, so the folder is **readable, not writable** (check 3: create, change and delete all fail; the host copy is untouched). `.git` is mounted `:ro` the same way, so commit and push fail (check 5). Its README says: "Protected folders are readable, and so is their history in `.git`." This works on Windows with Docker Desktop and sbx (the checks ran here).
- **Network.** A global sbx policy of deny-all, plus Anthropic's hosts and `claude.ai`. `sandbox.ps1 allow/deny <host>` changes it within seconds (check 4).
- **Board tools.** These go through the sbx MCP gateway. The host registers `http://127.0.0.1:7431/mcp` with the token as an sbx secret, plus `X-Rtm-Repo` and `X-Rtm-Agent` headers. The agent calls `http://mcp-gateway.docker.internal/mcp`, and the token never enters the sandbox (check 8).
- **Login and paths.** The Claude login is done once per sandbox (`sandbox.ps1 login`) and is lost on `down`. Paths inside are `/c/Users/...` (the `InPath` mapping).

**What the app does with it.**

| Concern | Design |
|---|---|
| Child process | `sbx exec -i rtm-<project> claude-agent-acp` (`-i` keeps stdin open [A35]). One process per chat; a stopped sandbox starts on exec. |
| Sandbox lifecycle | One sandbox per project, created by the app on the first chat (`sbx create --name rtm-<project> -t <template> --pull never claude <repo> <mounts>`) and kept, so the login survives. A chat ends with cancel and then a kill of its exec process. Closing the panel does not end a running turn; closing the chat or the app does. Remove and Rebuild are owner actions in Settings (a remove loses the login). |
| What is hidden | **Board files:** `openspec/` (items, events.log, notes, specs, config.yaml) and the project's attachments folder (default `local/task-tracking`, the project setting) when it lies inside the repository. Each gets an **empty read-only folder mounted over it**: `<app data>\sandbox\empty:<inside path>/openspec:ro`, using sbx's `path:inside-path` mount form [A35]. Overlaying an empty folder is what turns agent-sandbox's "read-only" into "hidden". |
| Not hidden | The plans folder (default `DevResources/plans`). Plans are project documents that agents write and the board only links (`x-rtm.plan`); they are not openspec files. |
| Read-only | `.git` (as today). The owner commits. The history of `openspec/` stays readable through git: a known gap, since the rule is about editing. |
| Fallback | If the empty overlay is refused by sbx (C2's first check), use agent-sandbox's proven `:ro` mount. The folder is then readable but never writable. |
| Board access | The board MCP server runs outside, inside the app: route 1 or 2 of section 2.2. |
| Instructions | Hiding openspec also hides `openspec/REPO-TASKS.md`. The board server's own `instructions` (already sent on `initialize`) carry the rules, so nothing is lost. |
| Credentials | Claude's login lives only in the sandbox (sbx kit). The app never reads it, and the chat store, the board and the events never hold it (2.5). The board token stays on the host in both routes. |
| Network | agent-sandbox's deny-all policy plus Anthropic. The panel's "web" switch maps to `sbx policy allow/deny network --sandbox` for the owner's allowed hosts. Full "off" is impossible, because the agent needs Anthropic's API. |
| Resource limits | sbx's defaults. Local CPU and memory flags are not documented [A35]; C2 checks `sbx create --help` on the installed version and passes them if present. |
| Image | agent-sandbox's Dockerfile and managed settings are copied into the app (`TaskManager/Agents/Sandbox/`, as embedded resources), adding one line: `npm i -g @agentclientprotocol/claude-agent-acp@0.113.0`. The template hash rebuild is kept. The first build takes minutes and needs Docker Desktop running; the panel shows "Building the sandbox image (first time, a few minutes)" with the build's last line. |
| Docker or sbx missing or stopped | A clear line in the panel: "The sandbox is not available: Docker Desktop is not running" (or "sbx is not installed / not signed in"), with Retry and a link to the install page. **No silent fallback.** "Run agents without a sandbox" is a per-computer setting, off by default. When it is on, the bottom bar shows a red "unsandboxed" word, and the setting exists mainly for the hidden-app checks with the fake agent. |
| Windows paths | `C:\a\b` maps to `/c/a/b` (agent-sandbox's `InPath`), and back for every path in `tool_call` content, diffs and locations, so purple bubbles show host paths and open in the app. |
| fs and terminal | Never advertised (2.1). The adapter then uses Claude Code's own tools inside the sandbox, where mounts and policy apply. Advertising them would move writes to the host. |
| Permission prompts | Fewer: inside the sandbox the managed settings allow Bash and Edit, and only WebFetch asks (2.3). |

**Tool control: one allowlist per project, set in the panel's Settings.**

| Tool or capability | How it is switched | Enforced by |
|---|---|---|
| Board files (`openspec/`, attachments) | always hidden | container mount (empty overlay; `:ro` fallback) |
| `.git` writes (commit, push) | always off | container mount `:ro`; managed settings deny push |
| Board tools, each `board_*` | a checkbox per tool (default: all on; `board_update` resolution and hide can be turned off) | MCP server: refuses a tool not allowed for the session (in-process on route 1, per project on route 2); `session/new` lists only the allowed ones |
| Other MCP servers (e.g. excalidraw) | a checkbox per server from the project's `.mcp.json` (default: off) | ACP `session/new` `mcpServers` (only those passed) plus network policy (its host must be allowed) |
| File edits in the project | on (the owner's rule: the agent works on project files) | agent setting (managed settings allow Edit); the mount decides what exists |
| Shell commands | on/off | agent setting: managed settings `allow`/`deny` for Bash and PowerShell (needs a second template variant, so this is a rebuild; or per session through the adapter's `_meta` settings: soft) |
| Web search, web fetch | on/off | agent setting (allow/ask/deny) plus network policy for fetch |
| Network beyond Anthropic | an allowed-hosts list | sbx network policy |
| Host file access through the client | never | ACP capability: `fs` and `terminal` not advertised |

## 3. Risks and open questions

1. **Board tools over the ACP pipe (`type: "acp"`) are listed by the adapter but unproven here.** *Recommended:* make it C3's first check against the real adapter. If it fails, use route 2 (the proven sbx gateway plus linking by tool answers). Both are designed above, so neither blocks the panel.
2. **ACP v2 is in Preview (2026-11-20).** *Recommended:* build against v1 (`protocolVersion: 1`). The adapter serves both and v1 clients see no change [22][A19]. Move to v2 for `session/resume` and v2 permissions [23] once it is stable, behind the same `IAgentConnection`.
3. **Several chats at once.** *Recommended:* one running chat per window in v1. The chats list switches between stored chats, and a second running chat is refused with a line. Each chat is its own exec process, so lifting the limit later is UI work only.
4. **Hiding openspec does not hide its git history** (open question for the owner). *Recommended:* accept it. Writes are impossible, which is what the rule requires. Hiding `.git` as well would take git away from the agent; that could be a per-project switch later if the owner wants it.

Library versus own client is not an open question: the owner's rule decides it through the library research (2.1). Other agents (Codex, Gemini) need only a different command, so they wait until Claude works. Usage and cost are in the model button's tooltip.

## 4. Chunks

Each chunk has its own worktree and branch, writes its new test class first, runs only the classes named in section 5, and makes one black-box check in the hidden app. Components are separate files so two chunks never edit the same one.

| Chunk | What | Owns (files / regions) | Depends on | New test class (DisplayNames) | Black-box check |
|---|---|---|---|---|---|
| C1 | **Smallest end-to-end slice and the fake agent:** `IAgentConnection`, our own JSON-RPC client (or the library chosen by the library research, behind the same interface), a direct launcher, `ChatSession`; a minimal `ChatPanel` (input, plain markdown replies) in place of the empty aside | new `TaskManager/Agents/Acp/` (`IAgentConnection.cs`, `AcpClient.cs`, `AcpSchema.cs`), `TaskManager/Agents/ChatSession.cs`, `TaskManager/Agents/AgentLauncher.cs` (direct only), new `Components/Chat/ChatPanel.razor`; `MainLayout.razor` lines 53-58 (the aside); new `TaskManager.Tests/Fakes/FakeAcpAgent.cs` (scripted, in-memory pipes); new `tests/fake-acp-agent.ps1` (the same scripts as a process) | none (#wi246 C1 is built) | `TalkingToAnAgentTests`: "A prompt streams the reply and the turn ends with end_turn"; "The client never offers file access or a terminal to the agent"; "Cancel sends session/cancel and answers a waiting permission cancelled"; "A dead agent process ends the turn with its last error line" | Hidden app with the agent command set to `tests/fake-acp-agent.ps1` (unsandboxed setting on): Ctrl+Shift+. focuses the input, typing "hello" and Enter shows the scripted reply. Screenshots in light and dark. |
| C2 | **Sandbox launcher:** template from the embedded Dockerfile and managed settings (plus the adapter), `sbx create` with the hidden board folders and read-only .git, `sbx exec -i`, path mapping, missing-Docker message, the unsandboxed switch | new `TaskManager/Agents/Sandbox/` (`SandboxLauncher.cs`, `SandboxPaths.cs`, `Dockerfile`, `managed-settings.json`), new `TaskManager/Agents/ChatSettings.cs` (its own `chat-settings.json` in the app folder) | C1 (the launcher interface) | `RunningTheAgentInASandboxTests` (a fake `sbx` runner records the argv; no Docker in tests): "The agent starts with sbx exec -i in the project's sandbox"; "openspec and the attachments folder are mounted empty and .git read-only"; "Host paths map to /c/ inside and back"; "Without Docker the panel says so and nothing starts unsandboxed" | Real sbx on a demo repo (`New-DemoRepo`): inside, `ls openspec` is empty, writing to it fails, a file in `src/` is writable and shows on the host; the fake agent (copied into the sandbox) answers through `sbx exec -i`. Then `sbx rm` the test sandbox. |
| C3 | **Board tools for the session and the prompt link:** MCP over the ACP pipe served in-process (spike first, route 2 as fallback), the per-session allowlist, the `via` field | new `TaskManager/Agents/BoardBridge.cs`; `TaskManager/Mcp/BoardMcp.cs` (a `Session` AsyncLocal beside `Caller`, plus the allowlist check); `WorkItems/Infrastructure/BoardEvent.cs` (`via` in Serialize and ReadEnvelope) and the `EventLog` write path that passes it | C1 | `LinkingBoardEventsToPromptsTests`: "A note the agent logs through the chat carries the chat and prompt"; "A board tool that is not allowed for the session is refused"; "Without the link, a tool's answer still finds its event"; "An event with via reads the same in an older reader" | The fake agent scripted to call `board_note` on a demo item: the item's worklog shows the note, and its events.log line has `via`. |
| C4 | **The column:** bubbles by kind and colour (2.2), tool and file bubbles from updates with host paths, inline permission bubbles, the context menu on events and replies, "Open within work item's feed" with a flash by event id | new `Components/Chat/ChatStream.razor`, `ChatBubble.razor`, `wwwroot/css/chat.css`; `Worklog.razor` (`data-event` on JSON-event rows and a flash by event id: the `Line` fragment and its flash field only) | C1, C3 | `ShowingWhatTheAgentDidTests` (bUnit): "Created, note and decision events show blue, yellow and red"; "A file edit shows as a purple tool bubble and is not written to the board"; "A permission request shows its options and sends the one clicked"; "Open within work item's feed opens the item and flashes the event" | Fake script with one of each kind plus a permission: screenshots of the column in light and dark; click the decision bubble, choose Open within work item's feed, and the item opens with the entry flashed. |
| C5 | **Chat store and sync:** the jsonl writer with redaction, size cap and pruning; loading with association; sync of `chats/` as whole files | new `TaskManager/Agents/ChatStore.cs`, `ChatRedactor.cs`; `BackgroundJobs/BoardSyncService.cs` (a third root beside the attachments: one new method and one call after the attachments pass) | C1 | `KeepingChatsTests`: "A chat is one file of lines, a reply per message not per chunk"; "Tokens and keys never reach the chat file"; "A chat made on A is listed read-only on B after both sync"; "Loading a chat shows each event's current text, or its copy when not synced yet" | Two hidden apps on one folder storage: a fake chat on A, sync both; B's chats list shows it, and opening it shows the bubbles. |
| C6 | **Prompt strip and overlay:** dots, tooltip, jump, double-click expand, select prompts, event-type filter, search all, chats list | new `Components/Chat/PromptStrip.razor`, `ChatOverlay.razor`, `wwwroot/js/chat.js` (and its script tag in `index.html`) | C4, C5 | `FindingPromptsTests` (bUnit): "Each prompt has one dot and hovering shows its text"; "With no prompt selected the filter searches all of them"; "The event-type filter shows only matching bubbles of the selected prompts"; "Picking a chat from the list loads it" | A fake chat of 12 prompts: hover a dot (tooltip shot), click it (scrolled), double-click the strip, filter on "logged a note"; screenshots in light and dark. |
| C7 | **Input pane, bottom bar, answer to note:** resizable input, attachments by capability, model and mode from config options, Settings (connection, allowlist, auto-answer, retention), "Turn into note" | new `Components/Chat/ChatInput.razor`, `ChatBottomBar.razor`, `ChatSettingsPopover.razor`; `wwwroot/js/app.js` splitter region (lines 108-210: horizontal orientation); `ChatSettings.cs` (fields added after C2) | C1, C2, C3 | `SendingAndKeepingAnswersTests`: "Model and mode lists come from the agent's config options"; "An image is sent only when the agent accepts images"; "Turn into note writes a note on the active pane's item, stamped as the agent's"; "A board tool switched off in Settings is not passed to the session" | Drag the input splitter (height saved), pick a model, attach an image, turn a reply into a note; the item's worklog shows the note with the agent mark. Light and dark. |
| C8 | **Excalidraw in replies (later, not in the first version):** detect a scene, render with a bundled `@excalidraw/utils` to a sanitised SVG, Save .excalidraw | new `Components/Chat/ExcalidrawBlock.razor`, `wwwroot/lib/excalidraw-utils/` (pinned), a small hook in `ChatBubble.razor` | C4 | `RenderingDiagramsInChatTests`: "A fenced excalidraw block renders as an inline drawing"; "A scene with script or links in labels renders as plain text" | Fake reply with a scene: screenshot in light and dark. |

**Order.**
1. C1 first, alone; its fake agent is what every later check uses.
2. C2, C3 and C5 in parallel (disjoint files).
3. C4 after C3.
4. C6 and C7 in parallel after C4, C5 and C2.
5. C8 when the owner asks.

Section 2.8's sandbox is C2. The real-adapter and sbx checks are its and C3's black-box steps, so the unit tests stay deterministic without Docker.

## 5. Test plan

Each chunk agent runs only its classes. Nobody runs the full suite per chunk.

| Chunk | Run |
|---|---|
| C1 | `TalkingToAnAgentTests`, `ResizingPanelsTests` |
| C2 | `RunningTheAgentInASandboxTests` |
| C3 | `LinkingBoardEventsToPromptsTests`, `UsingTheBoardOverMcpTests`, `ServingAgentsFromTheAppTests`, `WritingBoardEventsTests` |
| C4 | `ShowingWhatTheAgentDidTests`, `UsingTheWorklogTests` |
| C5 | `KeepingChatsTests`, `SyncingWithConnectedStorageTests`, `MovingAttachmentsTests` |
| C6 | `FindingPromptsTests` |
| C7 | `SendingAndKeepingAnswersTests`, `ResizingPanelsTests`, `KeepingNotesTests` |
| C8 | `RenderingDiagramsInChatTests` |
| End | One regression run by the merge agent: `dotnet test TaskManager.Tests --filter "Category!=OpenSpecCli"`. After it, one exploratory pass over CDP on the hidden desktop with the real adapter in a real sandbox, on a demo repo with mixed items: ask it to log a note and a decision on one item and edit one file. Check the bubbles and the feed links, that `openspec/` is empty inside, and that a refused tool is refused. Light and dark. Then `Stop-HiddenApp` and `sbx rm` the test sandbox. |

Real-app checks use `tests/hidden-app.ps1` (`New-DemoRepo`, `Start-HiddenApp`, `Eval`/`Click`/`Shot`, `Stop-HiddenApp`) at 1920 px emulated width, never against the real `openspec/`. Each check confirms the hidden app's pid exited.

## 6. What stays per computer and what follows the owner

| Per computer | Follows the owner (through the board storage) |
|---|---|
| Panel open/closed (not saved, as today), panel width (`RightPanelWidth`), input height, overlay divider, event-type filter | Chats (`chats/*.jsonl`, read-only on the computers that did not run them) |
| Sandbox name, template, login, network allowlist, unsandboxed switch, agent command | The board events the agent wrote (they are ordinary board events, #wi246) |
| Tool allowlist and auto-answer per project (security settings, like storage approval) | Notes made from answers (ordinary notes) |
| The ACP session itself (it lives in that computer's sandbox) | |

**Keys.**
- Ctrl+Shift+. opens and closes the panel (app.js already matches `Period` with Ctrl and Shift). Opening focuses the input; closing returns focus to the element that had it.
- Alt+[ and Alt+] resize the panel while the focus is in it (existing).
- In the input: Enter sends, Shift+Enter makes a newline, Esc cancels a running turn, and Esc on an empty idle input moves focus back to the active pane.
- Double-click on the strip opens and closes the overlay.

## Files

- This plan, and [agent-chat-panel-acp-research-2026-12-01.md](agent-chat-panel-acp-research-2026-12-01.md) (sources A1-A38).
- Inputs: [activegraph-acp-research-2026-12-01.md](activegraph-acp-research-2026-12-01.md), [board-from-event-log-2026-12-01.md](board-from-event-log-2026-12-01.md) (#wi246), [acp-dotnet-libraries-research-2026-12-01.md](acp-dotnet-libraries-research-2026-12-01.md) (written by another agent; it settles the library), C:\Users\artyo\Documents\5-mine\agent-sandbox.
- Diagrams (excalidraw, each with its `.svg`): `agent-chat-panel-acp-layout.excalidraw` (the panel, mirroring the owner's wireframe), `agent-chat-panel-acp-runtime.excalidraw` (one prompt end to end), `agent-chat-panel-acp-overlay.excalidraw` (the expanded strip).
