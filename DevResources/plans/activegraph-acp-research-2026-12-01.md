# ActiveGraph and ACP: research for the event log and an agent door

Research, 2026-12-01. Owner's ask: "I found this thing - https://activegraph.ai maybe it can also be useful as i am planning to include acp for this project in the future." Read-only: no code, test or openspec file was changed. All facts come from pages fetched on 2026-12-01; numbers in square brackets are the sources at the end. Compared against [board-from-event-log-2026-12-01.md](board-from-event-log-2026-12-01.md) (#wi246) and [event-log-audit-2026-12-01.md](event-log-audit-2026-12-01.md) (#wi245).

## Summary

1. **ActiveGraph** is a one-author, open-source (Apache-2.0) **Python** runtime for long-running LLM agents: an append-only event log is the truth, a graph of tasks/beliefs/evidence is a projection of it, and runs can be replayed, forked and diffed [1][2][9]. First dated release 2026-05-19, latest 1.12.0 on 2026-09-26, self-described "experimental" [3][13]. No price, no hosted service, no .NET, no HTTP server [1][7].
2. **ACP:** ActiveGraph never mentions any ACP [1][4][7][8]. The owner almost certainly means the **Agent Client Protocol** (editor/client to coding agent, JSON-RPC over stdio, v1 stable, v2 in Preview since 2026-11-20) [15][22]. It is not the IBM Agent Communication Protocol (merged into A2A) nor the Agentic Commerce Protocol (Stripe/OpenAI checkout) [34][35].
3. **Event log: skip it as a dependency.** Its log is per run with one writer and logical ids (`evt_001`), stored in SQLite or Postgres [5][6][7]; the plan needs per-field last-writer-wins across computers, text lines in git and .NET, which it does not offer.
4. **ACP: worth planning, it is the real fit.** The app becomes an ACP client: it starts an agent on a work item, shows `session/update` in the item's feed, answers `session/request_permission` in its own UI, and hands the board MCP server to the agent in `mcpServers` [18][19][20][21]. No official .NET SDK exists; four community ones do (all young), and the protocol is small enough to write a thin client over StreamJsonRpc [25][33].
5. **Recommendation: borrow ideas from ActiveGraph (four, below), do not use it; plan ACP as its own work item after #wi246 C1**, and add one optional `cb` (caused-by) field to the event envelope now, since unknown fields are ignored.

![Where ACP and ActiveGraph would sit relative to the app, the event log, MCP and the agents](activegraph-acp.excalidraw.svg)

How to read it: the left box is the coding agents. Today they reach the app only through MCP (bottom arrow, into the event log). The yellow box is the new ACP client: it is the second door, and its session updates land in the same event log, which the feed shows. The dashed red box is ActiveGraph: no arrow connects it to the app, only ideas flow from it.

## 1. What ActiveGraph is

| Question | Finding | Source |
|---|---|---|
| What it does | "A persistent world for long-running agents": a shared graph of objects (tasks, beliefs, evidence, decisions) and typed relations, derived from an append-only event log. Behaviors (functions, classes or LLM-backed) subscribe to events and emit new ones; no component calls another. | [1][2][9] |
| Data model | Event = `id` (monotonic **per run**, unique per run, `evt_001` repeats across forks), `type` (dotted, e.g. `object.created`), `payload` (JSON), `actor`, `caused_by` (id of the triggering event), `timestamp` (display only, behaviors must not depend on it). | [5] |
| Event/graph model | Commit-first: validate, append to the store, then project and notify. Mutations are events (`add_object` emits `object.created`, `patch_object` emits `patch.applied`). Patches use optimistic concurrency and a rejection is also an event. | [5][4] |
| Replay and fork | Replay re-runs a run from its log; strict mode fails on divergence. `fork(at_event=...)` branches a run at any event and reuses cached LLM calls; fork, test, promote workflow. | [4][3][9] |
| API | Python only: `@behavior`, `@llm_behavior`, `graph.add_object/patch_object/emit`, `Runtime`, CLI `activegraph` (`inspect`, `export-trace`, quickstart). Anthropic and OpenAI providers. Python 3.11+. | [1][4][7] |
| Storage | In-memory, SQLite (default), Postgres, behind an `EventStore` protocol; URLs `sqlite:///dev.db`, `postgres://...`. Optional FalkorDB for the graph projection only. Plain-file log: not offered. | [6][7][11] |
| Concurrency | "Each run has a single logical writer"; a stale writer gets `ConcurrentWriterError` and must reload. The runtime is single-threaded. Different runs may be written concurrently. | [7][3] |
| Server or cloud | Library plus CLI. "No web UI, HTTP server, websocket or SSE transport, or distributed runtime." Hosting is not described; no hosted product found. | [7][1] |
| Outbound | `EventSink` streams accepted events to adapters (first-party JSONL sink) through bounded queues: "the sanctioned seam for UI or transport adapters". | [7] |
| Licence | Apache-2.0 in the repo and changelog (changed to Apache-2.0 in 1.0.5.post1, 2026-05-19). The roadmap admits the website once said MIT; a search summary still says MIT. Trust the repo. | [2][3][8] |
| Price | Not stated anywhere found. It is a free `pip install`. | [1] |
| Maturity | First dated release 1.0.3 on 2026-05-19 (0.9 on 2026-05-16); 1.12.0 on 2026-09-26; the site shows v1.13.0, the changelog lists 1.13.0 as unreleased. About 11 minor releases in four months, with behaviour changes (1.11: single writer, patch ops limited; 1.13: load and fork fail closed). 712 stars, 66 forks, 247 commits, 19 blog posts 2026-05-20 to 2026-08-29. | [2][3][10] |
| Team | Yohei Nakajima (creator of BabyAGI, managing partner at a VC firm); the sources name no other maintainer. A FalkorDB engineer contributed the FalkorDB store (PR #39). | [9][11][12][13] |
| Papers | "The Log is the Agent" (arXiv 2605.21997, 2026-05-21, systems paper, no benchmark against other frameworks); "Regimes" (arXiv 2606.10241). | [9] |
| Independent view | Only a conference-talk write-up and a vendor post: both thin, promotional in tone, no benchmarks or production reports. The project calls itself experimental. | [11][12][13] |
| What "ACP" means there | Nothing. No ACP, no MCP, no A2A, no TypeScript or .NET SDK in the home page, docs index, production guide, roadmap, README or the changelog excerpts read. | [1][2][4][7][8] |

## 2. ACP

### Which ACP

| Name | What it is | Relates to ActiveGraph? | Source |
|---|---|---|---|
| **Agent Client Protocol** | Zed-led open standard (Apache-2.0) between editors/clients and coding agents, like LSP for agents. Local agents are subprocesses speaking JSON-RPC over stdio; remote over HTTP/WebSocket is still work in progress. | No | [15][17][29] |
| IBM/BeeAI **Agent Communication Protocol** | Agent-to-agent REST protocol launched March 2025, merged into Google's A2A under the Linux Foundation in August 2025. | No | [34] |
| **Agentic Commerce Protocol** | Stripe, OpenAI (and Meta per Stripe's docs) checkout protocol for agents buying from merchants; dated spec release 2026-04-17. | No | [35] |

### State of the Agent Client Protocol

- **Versions.** Stable wire version is 1. v2 went to **Preview on 2026-11-20** after 17 alphas (Draft July 2026); no stable date; remote transports and prompt steering are not in the Preview. Version is negotiated in `initialize`, so v1 clients see no change [17][22].
- **SDKs.** Official: Rust and TypeScript (1.0.0 on 2026-06-25), Python, Java, Kotlin. **No official .NET/C#.** Community .NET: `acp-csharp` / `AgentClientProtocol` on NuGet (MIT, 20 stars, `ClientSideConnection`, `AgentSideConnection`, protocol 1 in its quick start) [33a], `AcpSdk` (MIT, StreamJsonRpc based, AOT, net8/net9, 1.2.0 of 2026-02-04, 745 downloads) [33b], `libACP` (MIT, 1 star, net8 and net10, protocol 1, client with `SessionUpdateAsync` and `RequestPermissionAsync`) [33c], `Acp.Net` (Apache-2.0, 6 stars, a process runner and test helpers, explicitly not a full SDK) [33d], plus `dotacp`, `Acplite` and others found only through NuGet search [25][33].
- **Agents.** The docs list 52, among them Claude Agent (through Zed's adapter `claude-agent-acp`, Apache-2.0, ~2.8k stars), Codex CLI, Gemini CLI, GitHub Copilot (public preview), Cursor CLI, Goose, OpenCode, OpenHands, Kiro CLI, Junie, Cline, Qwen Code. The registry launched in January 2026 with nine agents [26][28][29][31].
- **Clients.** Editors (Zed, JetBrains, VS Code, Neovim, Emacs, Sublime, Visual Studio) and a long non-editor list: CLIs, desktop and web apps, mobile, chat bots, notebooks, and **task boards and orchestrators**: Paca (humans and ACP agents share a board and sprints), AgentRQ, Orchestrator.inc (Kanban following each PR), Kronos, GetPullRequest, Orca, Raven, SpurCode [27]. That is the pattern this app would follow, and the list is a UX comparison set.

### How it works (v1)

![How an ACP session runs: initialize, session/new, prompt turn with updates and permissions](activegraph-acp-session.excalidraw.svg)

How to read it: the client is the app, the agent is a subprocess. Time runs down; solid arrows are requests, dashed are notifications.

1. **Start.** The client spawns the agent and sends `initialize` (protocol version, capabilities: `fs.readTextFile/writeTextFile`, `terminal`, elicitation); `authenticate` if needed [18].
2. **Session.** `session/new` takes an absolute `cwd` and `mcpServers` (stdio is mandatory for agents; HTTP/SSE by capability) and returns a `sessionId`. `session/load` resumes a session only if the agent advertised `loadSession`, and the agent replays history as updates [19].
3. **Prompt turn.** `session/prompt` with the user's content. The agent streams `session/update` notifications: `agent_message_chunk`, `agent_thought_chunk`, `plan`, `tool_call`, `tool_call_update`, plus `usage_update`, notices, mode and command updates. The turn ends with the `session/prompt` response carrying `stopReason`: `end_turn`, `max_tokens`, `max_turn_requests`, `refusal`, `cancelled`. `session/cancel` is a notification [18][20].
4. **Tool calls.** `tool_call` has `toolCallId`, `title`, `kind` (`read`, `edit`, `delete`, `move`, `search`, `execute`, `think`, `fetch`, `switch_mode`, `other`) and `status` (`pending`, `in_progress`, `completed`, `failed`); content may be text, a diff (`path`, `oldText`, `newText`) or a terminal [21].
5. **Permissions.** Before a tool runs the agent may call the client method `session/request_permission` with options of kind `allow_once`, `allow_always`, `reject_once`, `reject_always`. The client answers `selected(optionId)` or `cancelled`, may auto-decide by user settings, and must answer `cancelled` after a cancel. The agent remembers "always" choices; unknown outcomes are never approval [21]. v2 replaces the tool-call coupling by a `subject` (tool call or command) and a required prompt `title` [23].
6. **Client-side methods** (optional by capability): `fs/read_text_file`, `fs/write_text_file`, `terminal/*`, `elicitation/create` [18]. `_meta` and `_`-prefixed methods allow extensions.

### How it sits beside MCP

ACP is **client to agent** (sessions, prompt turns, streamed progress, permissions, diffs); MCP is **agent to tools and data**. They do not overlap, run together, and ACP reuses MCP's JSON types. The client can pass its own MCP servers to the agent in `session/new`, so the board's `board_*` tools can be given to every agent the app starts [18][19][32]. (That the board MCP server is a stdio process started with `--mcp`, configured through `RTM_HOME` and `RTM_PORT`, is from the project's own notes, not from these sources.)

## 3. Fit for this project

### (a) Could ActiveGraph replace or back the event log?

| The plan needs (#wi246) | ActiveGraph has | Verdict |
|---|---|---|
| One JSON line per event in `events.log` inside the repo, readable and git-mergeable | SQLite or Postgres rows; JSONL only as an outbound sink | Mismatch |
| Event id `origin-random` as dedup key, union of lines from two computers | Ids monotonic per run, repeat across forks; a run has one writer | Mismatch |
| Hybrid logical clock, order by `c` | Order by per-run id; timestamp is display-only | Mismatch |
| Per-field last-writer-wins, tombstones, sets, subtask anchors | Optimistic-concurrency patches, a rejection is also an event; no merge of concurrent logs | Mismatch |
| Offline-first on two computers, storage on a folder or S3/R2 | Single writer per run, no server, no sync; Postgres is the only multi-process route | Mismatch |
| Fold is pure, replay writes files, drift report | Deterministic projection and strict replay that fails on divergence | **Same idea** |
| .NET app, no extra runtime | Python 3.11+ only | Mismatch |

ActiveGraph confirms the plan's direction (log as truth, projection as cache, strict replay), but it solves another problem: the memory and audit of one LLM agent run, not the merge of a shared board. It cannot replace or back the log.

### (b) Could it help with ACP in this app?

No. It has no ACP or MCP surface and no server [7]. The ACP client does not need it: session updates are just more events. The mapping would be, in the plan's envelope (worklog-only kind **W**, so nothing replays them into files):

| ACP | Event in the item's log |
|---|---|
| `session/new` | `started`, fields `sess`, `agent`, `cwd` |
| `agent_message_chunk` stream | one `found`/note-like event per finished message, not per chunk (the plan's "one editing session is one event" rule) |
| `tool_call`, `tool_call_update` | one event per tool call, replaced on status change by the same writer |
| `session/request_permission` and the answer | `decision` event (who allowed what) |
| `stopReason` | `done` (`end_turn`), `blocked` (`refusal`, `max_*`), `done` with a cancelled note |
| anything the agent does through `board_*` | the normal item events, with `cb` pointing at the tool call's event |

### (c) What it would cost

| | ActiveGraph | ACP client |
|---|---|---|
| Dependency | A Python package and runtime beside a .NET app; a bridge for every call | A JSON-RPC client over a child process: `StreamJsonRpc` (what `AcpSdk` builds on) or a community SDK |
| Service | None required (SQLite default); Postgres for multi-process | None; agents run as local subprocesses |
| Data leaving the computer | None by itself; LLM calls only if its behaviors are used | Whatever the chosen agent sends to its vendor; same as running that agent today. Credentials in `env`/`headers` must stay out of logs [19] |
| .NET support | None, no other SDK language | No official SDK; four community SDKs, all young (1 to 20 stars, 745 downloads for the biggest), so read the code before depending on one, or write about ten methods ourselves against schema v1 |
| Risk | One author, fast releases, "experimental" | v2 Preview, so build for v1, keep v2 opt-in (the maintainers say v1 clients see no change) [22]; the agents' adapters (Node based for Claude) need installing and a login |

## Recommendation

**ActiveGraph: skip as a dependency, borrow four ideas.**

1. **A caused-by link (`caused_by`, [5]).** Add an optional `cb` to the event envelope: the id of the event that triggered this one. It makes an agent session's events and the edits it made through `board_*` one chain, and costs nothing now because readers ignore unknown fields.
2. **Strict replay that fails on divergence [4].** The plan's shadow replay with `projection-drift` is the same thing; keep it, and make it a test mode that fails (the plan's convergence test) rather than only reporting.
3. **Rejections are events [4].** The plan already says an edit of a removed target stays in the log and is reported once; log that decision as an event too, so "why did my edit not show" has an answer in the worklog.
4. **Fork a run at an event, to test [3].** For tests only: copy a `TestRepo`'s logs up to event N and replay, to check the fold from every prefix of a real log.

(Also noted, not adopted now: snapshot plus archive compaction, 1.5.0 [3]; the plan keeps tombstones forever and the logs are small.)

**ACP: yes, as its own work item, after #wi246 C1 (envelope).** Order: a thin ACP client (initialize, session/new with the board MCP server, prompt, cancel, update and permission handling) against one agent through its adapter (Claude, then Codex or Gemini) with v1; then the feed mapping above; then the UI (start an agent on this item, permission prompts, session in the feed). Decide before building: use `AcpSdk` or write the client (about ten methods on StreamJsonRpc); the second avoids a dependency that may not follow v2.

### Alternatives that do the same job as the event log

| Alternative | One line |
|---|---|
| **Plan as written** (hand-built log, HLC, per-field LWW) | Fits files-in-git, .NET and offline; the cost is that we own the fold and the tests, which the plan already budgets. |
| **cr-sqlite** [38] | SQLite extension with per-column last-writer-wins (MIT, 3.8k stars); would need SQLite as the store, not readable lines in git; .NET use and release status not confirmed. |
| **Automerge** [36] | Mature CRDT documents with a sync protocol (MIT, 6.8k stars); Rust core with JS/WASM and C bindings, no .NET listed, binary format instead of readable files. |
| **Loro** [37] | CRDT with history, time travel and shallow snapshots (MIT, 6.3k stars); Rust, JS, Swift bindings, no .NET listed, same readability problem. |
| **git-bug** [39] | Offline-first tracker stored in git, syncing through normal remotes (10.9k stars); Go and GPL-3.0, so ideas only; closest in spirit to the plan. |
| **Marten** [40] | .NET event store with projections on PostgreSQL (MIT, 3.5k stars); a server database and no offline merge between computers. |

## What could not be confirmed

- ActiveGraph: pricing and any hosted offering (none stated, not proven absent); contributor count; the exact v1.0 final date (changelog's first dated entry 1.0.3 is 2026-05-19, announcement post 2026-05-20); whether 1.13.0 is released (site says v1.13.0, changelog says unreleased); the PyPI page did not load; the changelog was read for its first 100,000 characters plus the tail from 100,000, GitHub's Releases and Contributors sections did not render.
- No independent review or production report of ActiveGraph exists in what was found.
- ACP: the repo's Releases page is empty in the capture, so the schema/crate release number was not read; the registry's current agent count (docs list 52, launch had nine, one blog says 50); the JetBrains registry blog returned 403 and is cited from the search snippet only; the IBM, Stripe and A2A pages were read as search results, not in depth.
- .NET SDKs: protocol version, last commit dates and AOT/trimming behaviour were not verified for any of them except what each README states.
- git-bug's Lamport-clock design is cited in the plan [17 there]; the repo page fetched here does not state it. cr-sqlite's maintenance status and .NET use were not shown on its page.
- Star counts are as of 2026-12-01.

## Sources

Dates are the page's own date where it shows one; "undated" means none was visible. P = primary (the product's, spec's or repo's own page).

| # | P | Source | Date | What it teaches |
|---|---|---|---|---|
| 1 | P | [ActiveGraph home](https://activegraph.ai) | 2026-12-01 (fetched; shows v1.13.0) | What it is, Python only, Apache-2.0, links, no ACP, no price |
| 2 | P | [GitHub yoheinakajima/activegraph](https://github.com/yoheinakajima/activegraph) | 2026-12-01 (fetched) | Apache-2.0, 712 stars, 66 forks, 247 commits, v1.12.0 (2026-09), no ACP/MCP |
| 3 | P | [CHANGELOG.md](https://github.com/yoheinakajima/activegraph/blob/main/CHANGELOG.md) | 1.0.3 2026-05-19 to 1.12.0 2026-09-26 | Release cadence, SQLite/Postgres single writer, fork, replay, licence change |
| 4 | P | [docs llms.txt](https://docs.activegraph.ai/llms.txt) | 2026-12-01 (fetched) | Doc map: events, patches, replay, forking, policies, no ACP/MCP |
| 5 | P | [Docs: Events](https://docs.activegraph.ai/concepts/events/index.md) | 2026-12-01 (fetched) | Event fields, per-run ids, `caused_by`, commit-first, no multi-writer rules |
| 6 | P | [Docs: Store API](https://docs.activegraph.ai/reference/api/store/index.md) | 2026-12-01 (fetched) | In-memory, SQLite, Postgres, `seq`, snapshots, archive; no plain file |
| 7 | P | [Docs: Operating in production](https://docs.activegraph.ai/guides/operating-in-production/index.md) | 2026-12-01 (fetched) | Single-threaded, one writer per run, no HTTP server, JSONL sink, no MCP/ACP |
| 8 | P | [ROADMAP.md](https://github.com/yoheinakajima/activegraph/blob/main/ROADMAP.md) | 2026-06/07 | Website said MIT while repo is Apache-2.0; no MCP/ACP/other SDKs/hosting |
| 9 | P | [arXiv 2605.21997, The Log is the Agent](https://arxiv.org/abs/2605.21997) | 2026-05-21 | The design claims: log first, replay, cheap fork, lineage; systems paper |
| 10 | P | [ActiveGraph blog](https://activegraph.ai/blog) | 2026-05-20 to 2026-08-29 | 19 posts, no ACP/MCP/pricing/hosting |
| 11 | | [FalkorDB: Beyond In-Memory Graphs](https://www.falkordb.com/blog/beyond-in-memory-graphs/) | 2026-06-28, updated 2026-08-30 | Event store vs graph store split; vendor post, no measurements |
| 12 | | [StartupHub: ActiveGraph unveiled](https://www.startuphub.ai/news/yohei-nakajima-unveils-activegraph-agent-runtime) | 2026-07-22 | Secondary summary of the talk; experimental, few specifics |
| 13 | P | [AI Engineer World's Fair talk page](https://ai.engineer/talks/khVX_BUnEwU-active-graph-agent-runtime-babyagi-4) | 2026 (day not shown) | Author's own pitch: experimental event-sourced runtime |
| 14 | | [Search results for ActiveGraph reviews](https://huggingface.co/papers/2605.21997) | 2026-05 (listing only) | No independent critique found; paper mirrored on Hugging Face |
| 15 | P | [Agent Client Protocol home](https://agentclientprotocol.com) | 2026-12-01 (fetched) | Editors to agents, stdio JSON-RPC, remote still in progress, reuses MCP JSON |
| 16 | P | [ACP llms.txt](https://agentclientprotocol.com/llms.txt) | 2026-12-01 (fetched) | Doc map: v1 and v2, SDKs (TS, Rust, Python, Java, Kotlin), RFDs |
| 17 | P | [GitHub agent-client-protocol](https://github.com/agentclientprotocol/agent-client-protocol) | 2026-12-01 (fetched) | Apache-2.0, 4.8k stars, stable wire version 1, schema v1/v2 |
| 18 | P | [ACP v1 overview](https://agentclientprotocol.com/protocol/v1/overview.md) | 2026-12-01 (fetched) | Roles, initialize, methods, capabilities, `session/update` |
| 19 | P | [ACP v1 session setup](https://agentclientprotocol.com/protocol/v1/session-setup.md) | 2026-12-01 (fetched) | `session/new`, `session/load`, `mcpServers`, absolute `cwd`, credential handling |
| 20 | P | [ACP v1 prompt turn](https://agentclientprotocol.com/protocol/v1/prompt-turn.md) | 2026-12-01 (fetched) | Update kinds, stop reasons, cancellation |
| 21 | P | [ACP v1 tool calls and permissions](https://agentclientprotocol.com/protocol/v1/tool-calls.md) | 2026-12-01 (fetched) | Tool call fields, kinds, status, `session/request_permission` options |
| 22 | P | [ACP v2 Preview announcement](https://agentclientprotocol.com/announcements/acp-v2-preview.md) | 2026-11-20 | v2 timeline, subagent sessions, idempotency key, remote not yet |
| 23 | P | [ACP v2 permission requests RFD](https://agentclientprotocol.com/rfds/v2/permission-requests.md) | 2026-07-02, Preview 2026-11-20 | `subject` replaces the tool-call field; binding rejections |
| 24 | P | [Rust and TypeScript SDKs 1.0](https://agentclientprotocol.com/announcements/sdk-1-0-releases.md) | 2026-06-25 | Official SDKs are Rust and TypeScript at 1.0.0 |
| 25 | P | [ACP community libraries](https://agentclientprotocol.com/libraries/community.md) | 2026-12-01 (fetched) | Three community .NET libraries listed, no official one |
| 26 | P | [ACP agents list](https://agentclientprotocol.com/get-started/agents.md) | 2026-12-01 (fetched) | 52 agents including Claude, Codex, Gemini, Copilot, Cursor, Goose |
| 27 | P | [ACP clients list](https://agentclientprotocol.com/get-started/clients.md) | 2026-12-01 (fetched) | Editors plus non-editor clients: task boards and orchestrators |
| 28 | P | [claude-agent-acp](https://github.com/agentclientprotocol/claude-agent-acp) | 2026-12-01 (fetched) | Claude Agent SDK as an ACP agent; permissions, client MCP servers, standalone binaries |
| 29 | P | [Zed: Agent Client Protocol](https://zed.dev/acp) | 2026-12-01 (fetched) | Zed's own statement: open, Apache, agents and editors listed |
| 30 | P | [Zed: ACP progress report](https://zed.dev/blog/acp-progress-report) | 2025-10-02 | Early state: Gemini CLI, Claude via adapter, Goose; Zed drives it |
| 31 | | [JetBrains: ACP agent registry](https://blog.jetbrains.com/ai/2026/01/acp-agent-registry/) | 2026-01 (search snippet; page returned 403) | Registry launched with nine agents, JetBrains and Zed |
| 32 | | [CircleCI: ACP vs MCP](https://circleci.com/blog/acp-vs-mcp-whats-the-difference-for-agentic-coding/) | 2026-07-02 | ACP editor to agent, MCP agent to tools, used together |
| 33a | P | [acp-csharp (AgentClientProtocol on NuGet)](https://github.com/nuskey8/acp-csharp) | 2026-12-01 (fetched) | MIT, 20 stars, client and agent connections, protocol 1 |
| 33b | P | [AcpSdk on NuGet](https://www.nuget.org/packages/AcpSdk) | 2026-02-04 | MIT, StreamJsonRpc, AOT, net8/net9, 745 downloads |
| 33c | P | [libACP](https://github.com/sargeMonkey/libACP) | 2026-12-01 (fetched) | MIT, net8/net10, protocol 1, client handlers; 1 star |
| 33d | P | [Acp.Net](https://github.com/MertBasar0/acp-net) | 2026-12-01 (fetched) | Apache-2.0, process runner and test helpers, not a full SDK |
| 34 | P | [IBM Research: Agent Communication Protocol](https://research.ibm.com/projects/agent-communication-protocol) | undated (merger August 2025 per search) | The other ACP, merged into A2A under the Linux Foundation |
| 35 | P | [Stripe: Agentic Commerce Protocol](https://docs.stripe.com/agentic-commerce/protocols/acp) | spec release 2026-04-17 (search snippet) | The third ACP: checkout between agents and merchants |
| 36 | P | [Automerge](https://github.com/automerge/automerge) | 2026-12-01 (fetched) | MIT, 6.8k stars, Rust core with WASM and C, no .NET listed |
| 37 | P | [Loro](https://github.com/loro-dev/loro) | 2026-12-01 (fetched) | MIT, 6.3k stars, Rust, JS, Swift; history and shallow snapshots |
| 38 | P | [cr-sqlite](https://github.com/vlcn-io/cr-sqlite) | 2026-12-01 (fetched) | MIT, 3.8k stars, per-column LWW in SQLite |
| 39 | P | [git-bug](https://github.com/git-bug/git-bug) | 2026-12-01 (fetched) | GPL-3.0, offline-first tracker stored in git, 10.9k stars |
| 40 | P | [Marten](https://github.com/JasperFx/marten) | 2026-12-01 (fetched) | MIT, .NET event store on PostgreSQL, 3.5k stars, net9/net10 |
| 41 | | [board-from-event-log-2026-12-01.md](board-from-event-log-2026-12-01.md) | 2026-12-01 | The project's plan used as the yardstick |
| 42 | | [event-log-audit-2026-12-01.md](event-log-audit-2026-12-01.md) | 2026-12-01 | The 59-row audit behind the plan's catalogue |

## Files

This research, `activegraph-acp.excalidraw(.svg)` (the placement diagram) and `activegraph-acp-session.excalidraw(.svg)` (the ACP session).
