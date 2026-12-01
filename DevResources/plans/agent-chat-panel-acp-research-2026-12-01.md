# Agent chat panel over ACP: research additions (#wi247)

Additions to [activegraph-acp-research-2026-12-01.md](activegraph-acp-research-2026-12-01.md) (42 sources, numbered [1]-[42] there). The plan [agent-chat-panel-acp-2026-12-01.md](agent-chat-panel-acp-2026-12-01.md) cites these as [A1]-[A38]. Every web page was fetched on 2026-12-01. Lines marked "local" were read from this computer.

| # | Date | Source | What it teaches |
|---|---|---|---|
| A1 | fetched 2026-12-01 | https://agentclientprotocol.com/llms.txt | v1 has pages for session-list, session-delete, session-config-options, session-modes, slash-commands, agent-plan, elicitation, subagents and transports |
| A2 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/content.md | Prompt content blocks: `text`, `image` {data, mimeType, uri?}, `audio`, `resource` (embedded text/blob), `resource_link` {uri, name, mimeType?, size?}; all carry `annotations` |
| A3 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/initialization.md | Integer `protocolVersion`. Agent caps: `loadSession`, `promptCapabilities` {image, audio, embeddedContext}, `mcpCapabilities` {http, sse}. Client caps: `fs.readTextFile/writeTextFile`, `terminal`, `auth.terminal`, `elicitation` |
| A4 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/session-modes.md | `session/set_mode` and `current_mode_update`; "dedicated session mode methods will be removed in a future version" |
| A5 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/session-config-options.md | `configOptions` (select or boolean, with a category: mode, model, model_config, speed, thought_level); `session/set_config_option`; `config_option_update` |
| A6 | 2026-02-04 | https://agentclientprotocol.com/announcements/session-config-options-stabilized.md | Session config options are stable |
| A7 | 2026-06-24 | https://agentclientprotocol.com/announcements/model-config-category-stabilized.md | The `model_config` category is stable |
| A8 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/session-list.md | `session/list` {cwd?, cursor?} returns SessionInfo {sessionId, cwd, title?, updatedAt?}; `session_info_update` |
| A9 | 2026-03-09 | https://agentclientprotocol.com/announcements/session-list-stabilized.md | `session/list` is stable |
| A10 | 2026-04-22 | https://agentclientprotocol.com/announcements/session-resume-stabilized.md | `session/resume` is stable (reconnects without replaying history; `session/load` replays it) |
| A11 | revisions 2025-11-17 to 2026-11-16 | https://agentclientprotocol.com/rfds/session-fork.md | `session/fork` is still unstable |
| A12 | 2026-06-05 | https://agentclientprotocol.com/announcements/session-usage-stabilized.md | `usage_update` is stable |
| A13 | revisions 2025-12-07 to 2026-06-05 | https://agentclientprotocol.com/rfds/session-usage.md | `usage_update` {used, size, cost?{amount, currency}}; per-turn token counts are a separate RFD |
| A14 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/slash-commands.md | `available_commands_update`; a command is an ordinary prompt text starting with `/name` |
| A15 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/agent-plan.md | `plan` entries {content, priority, status}, which replace the whole plan each time; `plan_update`/`plan_removed` |
| A16 | 2026-11-20 | https://agentclientprotocol.com/announcements/plan-operations-stabilized.md | `plan_update` and `plan_removed` are stable; the client opts in with `clientCapabilities.plan` |
| A17 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/authentication.md | `authMethods` (type agent or terminal); `authenticate {methodId}`; `auth_required` error; `logout` |
| A18 | fetched 2026-12-01 | https://agentclientprotocol.com/protocol/v1/transports.md | stdio carries UTF-8 JSON-RPC with one message per line and no embedded newlines; stderr carries logs; there are no Content-Length headers |
| A19 | fetched 2026-12-01 | https://github.com/agentclientprotocol/claude-agent-acp | Package `@agentclientprotocol/claude-agent-acp`; standalone binaries that bundle `claude`; `CLAUDE_CODE_EXECUTABLE`; v1 and v2 surfaces; forwards client MCP servers, including `type: "acp"` |
| A20 | 2026-11-26 | https://github.com/agentclientprotocol/claude-agent-acp/releases | v0.113.0 on 2026-11-26; v0.111.0 bundles Agent SDK 0.3.331 |
| A21 | fetched 2026-12-01 | https://raw.githubusercontent.com/agentclientprotocol/claude-agent-acp/main/package.json | bin `claude-agent-acp`; Node 22 or later; @agentclientprotocol/sdk 2.12.0 |
| A22 | fetched 2026-12-01 | https://raw.githubusercontent.com/agentclientprotocol/claude-agent-acp/main/src/session-mode.ts | Modes: default ("Manual"), acceptEdits, plan, auto (conditional), bypassPermissions (only when allowed) |
| A23 | fetched 2026-12-01 | https://raw.githubusercontent.com/agentclientprotocol/claude-agent-acp/main/src/session-model.ts | The model is the select config option `model`; there is no `session/set_model` |
| A24 | fetched 2026-12-01 | https://raw.githubusercontent.com/agentclientprotocol/claude-agent-acp/main/src/auth-methods.ts | Terminal-type login methods only (`claude auth login`), offered when the client advertises `auth.terminal` |
| A25 | 2026-07-25 | https://github.com/block/buzz/issues/2884 | A third-party client's probe of the adapter: `session/new` returned a mode config option with 6 values |
| A26 | 2026-10-19 | https://www.nuget.org/packages/StreamJsonRpc | StreamJsonRpc 2.26.150 (net8/net9/netstandard) |
| A27 | fetched 2026-12-01 | https://github.com/microsoft/vs-streamjsonrpc/blob/main/docfx/docs/extensibility.md | `NewLineDelimitedMessageHandler` for formatters that write no newlines; `SystemTextJsonFormatter` |
| A28 | fetched 2026-12-01 | https://zed.dev/docs/ai/agent-panel | Zed's agent panel: thread history, review of changes per hunk, model selector, token usage |
| A29 | fetched 2026-12-01 | https://zed.dev/docs/ai/external-agents | Claude Agent installed from the ACP registry; `/login`; mode, model and effort in the composer; `agent_servers` {command, args, env} |
| A30 | 2026-10-07 | https://www.jetbrains.com/help/ai-assistant/acp.html | `acp.json` with `agent_servers` and `default_mcp_settings`; "Get ACP Logs"; ACP agents do not work in WSL |
| A31 | 2026-10-28 | https://www.nuget.org/packages/XamlVisualEditor.Acp | An ACP client in a net10 Avalonia desktop IDE (MIT): the nearest .NET desktop precedent |
| A32 | 2026-07-19 | https://www.nuget.org/packages/dotacp.client | `IAcpClient` on StreamJsonRpc |
| A33 | fetched 2026-12-01 | https://github.com/excalidraw/excalidraw-mcp | Excalidraw as an MCP App: renders inline only in hosts that support MCP Apps |
| A34 | local, commit 246008e | C:\Users\artyo\Documents\5-mine\agent-sandbox (README.md, Dockerfile, sandbox.ps1, test-sandbox.ps1) | One sbx microVM per project; `-Protect` mounts read-only over the folder (it does not hide it); .git is read-only; deny-all network with an allowlist; board tools reach the agent through the sbx MCP gateway, so the token stays on the host; 8 black-box checks pass |
| A35 | local, sbx v0.53.0 | `sbx exec --help`, `sbx create --help` | `exec -i` keeps stdin open (stdio ACP works); a sandbox that is stopped starts on exec; `create claude . /path:ro` and `/path:/inside/path` mounts |
| A36 | local | TaskManager/Api/AgentEndpoint.cs, TaskManager/Mcp/McpShim.cs | The board MCP server is Streamable HTTP inside the app; callers are identified only by the X-Rtm-Repo and X-Rtm-Agent headers |
| A37 | local | WorkItems/Infrastructure/BoardEvent.cs | The #246 envelope reads and writes an optional `cb`; readers ignore unknown fields |
| A38 | local | Docker Engine 29.6.1 (`docker version`) | Docker Desktop is present on this computer |

## What could not be confirmed

- Which `promptCapabilities` the Claude adapter advertises (image and embedded context are likely, but this is unverified).
- That MCP over ACP (`type: "acp"`) works end to end with the adapter's current release; the README lists it, but nobody has run it here.
- Whether sbx accepts a mount at a path inside the workspace mount (`<empty>:<inside>/openspec`), which is what hiding a folder needs. A read-only mount over the folder is proven (A34).
- sbx resource limits (CPU, memory) for local sandboxes: the help text mentions them only for cloud sandboxes.
- npmjs.com did not load. The package name comes from the repository's package.json.
