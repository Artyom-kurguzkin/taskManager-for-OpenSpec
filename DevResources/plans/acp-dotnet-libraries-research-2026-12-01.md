# .NET libraries for the Agent Client Protocol: use one, or write our own

Research date: 2026-12-01. Question (owner, 2026-12-01): are there good .NET ACP libraries that fit our needs and are well supported; if not, write our own. Follows [activegraph-acp-research-2026-12-01.md](activegraph-acp-research-2026-12-01.md), whose .NET section had no verified dates or versions. No code was changed. No drawing is included, because the brief for this research said none.

How the facts were gathered: repository metadata from the GitHub REST API (stars, issues, licence), full commit history from blobless `git clone --bare` of each repository (commit counts, first/last dates, authors, tags, file tree), package metadata from the NuGet service index (versions, publish dates, licence, target frameworks, dependencies), and the READMEs and source read from those clones. Star and download counts are as of 2026-12-01. "Last 90 days" means since 2026-09-02. Nothing was built or run; behaviour statements come from reading source and are marked as such.

## Recommendation

**Write our own thin client. Do not depend on any of the .NET libraries today.** Re-check DotHarness.Acp in about three months (around 2027-03-01); it is the only one that could clear the bar later.

The facts that decide it:

1. **No library is both usable on .NET 10 and shown to be maintained.** The three that are actively maintained or newest each miss one test. `DotHarness.Acp` (net10.0, Apache-2.0, zero dependencies, pinned to the newest stable schema v1.35.0) was created 2026-11-27: 3 commits, 1 author, 334 downloads, so "maintained" cannot be judged yet. `SvcSystems.AI.AgentClientProtocol` is the most active (38 commits in 33 days, schema updates by workflow, an ACP conformance workflow) but targets `net11.0` only, so a .NET 10 app cannot reference it. `AcpKit` has the best handling of unknown values and works on net8/net10, but its last commit is 2026-09-10 (82 days ago) and it still tracks schema v1.21 while v1.35.0 is out.
2. **Every candidate has one contributor** (the Svc repository adds two bots). None has more than 20 stars, none has an issue answered by a maintainer: `acp-csharp` has pull requests from February and July 2026 with no comment and no merge; `dotacp` has one open issue ("replace Newtonsoft.Json with System.Text.Json", 2026-08-08, no reply). Depending on one-person, weeks-old code that we would end up patching is the same cost as owning it, without the control.
3. **What we need is small, and the protocol moves weekly, so tolerance matters more than coverage.** The client we need uses about 9 of the 25 stable v1 methods. The stable v1 schema went from v1.19.0 (2026-07-10, what `dotacp` tracks) to v1.35.0 (2026-11-23): 16 minor versions in 4.5 months, and the stable `SessionUpdate` union already has 19 kinds. The older libraries throw a `JsonException` on an update kind they do not know (`libACP` knows 10 of the 19, `acp-csharp` 8, `dotacp` throws in its discriminator converter). Our own client can keep every inbound payload as `JsonElement` and decode only the kinds we show, which is the cheapest way to stay tolerant.

If the owner prefers a dependency anyway, the order is: `DotHarness.Acp` (fits .NET 10, newest schema) then `AcpKit.Client.V1` (best tolerance, stale). Both are Apache-2.0 so their ideas, and with attribution their code, can also be borrowed (the open-string-enum struct, the `Unknown` update arm, the raw-frame tap in AcpKit; the pinned-schema lock file and update-upstream workflow in DotHarness).

## Comparison table

Columns are condensed. "Client side" means the client role (we call the agent, the agent calls us). v1 stable client surface = `initialize`, `authenticate`, `session/new` (with `mcpServers`), `session/load`, `session/resume`, `session/prompt`, `session/cancel`, streamed `session/update`, `session/request_permission`, `fs/*`, `terminal/*`, `$/cancel_request`.

| Library | NuGet id, latest, date | Repo, author, stars, issues/PRs open | Licence | First / last commit; commits last 90d; releases | Target, dependencies | Schema / protocol | Client side | Unknown update kinds | Tests, CI, AOT | Alarms |
|---|---|---|---|---|---|---|---|---|---|---|
| **DotHarness acp-dotnet** | `DotHarness.Acp` 0.2.0, 2026-11-28 (+ `.Experimental`, `.Registry`, `.Transports.Remote`) | DotHarness/acp-dotnet; org, one committer (AkiKurisu); 1 star; 0 | Apache-2.0 | 2026-11-27 / 2026-11-28; 3; v0.1.0 and v0.2.0 on consecutive days | net10.0 only; none | Pinned schema-v1.35.0 (newest stable); v1 base and extended, v2 preview in a separate package | Yes: all 25 v1 methods typed (spec file claims every defined message); stdio and custom transport; no process-launch helper found | `JsonException("Unrecognized union branch")`; the connection reports it as a notification error and goes on (read from `AcpConnection.Receive.cs`, not run) | Tests incl. generator tests; CI verify, release, update-upstream workflows; AOT not claimed (uses source-generated JSON metadata) | 3 days old, 3 commits, 1 author; downloads 334 |
| **SvcSystems.AI.AgentClientProtocol** | `SvcSystems.AI.AgentClientProtocol` 1.0.0-alpha.12, 2026-11-14 | IvanJosipovic/...; one person (+ renovate, github-actions bots); 0 stars; 2 open PRs (bot) | MIT | 2026-10-15 / 2026-11-17; 38; 12 alphas in 30 days | **net11.0 only** (SDK 11.0.100, `runtime-async`); none | v1 schema, updated by workflow (last 2026-11-10) | Yes, the most complete: handshake, create/load/list/resume/delete/close, prompt as `IAsyncEnumerable`, cancel, permission, fs, terminal, elicitation, extensions, security policy; also an agent host | Source-generated model; `allowUnknownDiscriminators` and fallback config exist in the generator (not traced to `SessionUpdate`) | Unit, integration, ACP conformance (TCK) workflow, codecov; NativeAOT and trimming claimed and analyzed | Cannot be used from .NET 10; alpha; one author; 0 stars |
| **AcpKit** | `AcpKit.Client.V1` 0.1.0, 2026-09-11 (+ Core, Protocol.V1/V2, Agent.V1/V2) | vezaynk/acpkit; one person (Slava Knyazev); 0 stars; 0 | Apache-2.0 | 2026-08-16 / 2026-09-10; 5; 5 versions, 0.0.1 to 0.1.0 | net8.0, net10.0; `System.IO.Pipelines` on net8 only | Schema v1.21.0 and v2.0.0-alpha.3 (stale by 14 minors) | Yes: `AgentConnection` with `IAcpClient`, raw peer, handshake-shape detection | **Handled by design**: `SessionUpdateUnknown` arm keeps the payload; open-enum structs; `_` vendor notifications callback; inbound/outbound frame taps | Conformance corpus tests; CI incl. live and schema-regen workflows; no reflection, AOT claimed | No commits for 82 days; README says "early, no production consumer"; 3.3k downloads |
| **dotacp** | `dotacp.client` + `dotacp.protocol` 2026.7.19, 2026-07-19 | timxx/dotacp; one person (Weitian Leung); 6 stars; 1 issue, no reply | Apache-2.0 | 2026-02-26 / 2026-07-16; 0; 10 versions Feb to Jul | netstandard2.0, net472, net8, net9, net10; **Newtonsoft.Json 13**, **StreamJsonRpc 2.7.76** | Schema v1.19.0 (2026-07-10), stale by 16 minors | Yes: `IAcpClient` with all handlers, `Connection`; plus unstable surface; no process helper | Throws in `DiscriminatorConverter` on unknown discriminator; unknown string enum values are preserved | Unit tests, build/test/publish workflows, codecov; not AOT (Newtonsoft, reflection) | 138 days since last commit; heavy dependencies; open issue to drop Newtonsoft |
| **libACP** | `LibAcp` 0.1.0, 2026-05-18 | sargeMonkey/libACP (now devsanity-ai/libACP); org, one person under two git identities; 1 star; 0 | MIT | 2026-05-17 / 2026-11-17; 3; one release (fixes since are unpublished "0.1.1-alpha.1") | net8.0, net10.0; `Microsoft.Extensions.Logging.Abstractions`, `System.IO.Pipelines` (net8) | v1 stable, hand-written types, 10 of 19 current update kinds | Yes: full stable client surface listed in README; **Windows `.cmd`/`.bat` resolution and process-tree kill on dispose** | Throws `JsonException("Unknown SessionUpdate kind")`; no `usage_update`, `notice`, `plan_update`, subagent kinds | xUnit tests, CI on Linux, Windows, macOS; AOT not claimed | Published package lacks the hardening in the repo; 7 commits |
| **acp-csharp** | `AgentClientProtocol` 0.1.5, 2025-11-05 (re-uploads: `AgentClientProtocol4CSharp` 0.3.0, `Yetsmarch.AgentClientProtocol` 0.2.0, 2026-04, same repo URL) | nuskey8/acp-csharp; one person; 20 stars; 2 open (1 issue, 1 PR) | MIT | 2025-10-31 / 2025-11-05; 0; 5 versions in 6 days | net8, net9, net10, netstandard2.1; `System.Text.Json` | Early v1 (8 of 19 update kinds) | Client and agent connections; fs, terminal | Throws on unknown `SessionUpdate` | No tests found in the tree; no CI | **Abandoned**: no commit for 391 days; PRs 9 (schema sync, 2026-02) and 10 (2026-07) unanswered; unknown uploader of the two re-packaged IDs |
| **Acp.Net** (F#) | `Acp.Net` 0.0.1-rc1, 2026-09-28 (+ `Acp.Net.CSharp`) | dburriss/acp-net; one person; 0 stars; 0 | MIT | 2026-08-04 / 2026-09-28; 4; one RC | net8.0; **FSharp.Core 10, FSharp.SystemTextJson, FSharp.Control.TaskSeq** | v1 stable, ported from the Kotlin SDK | README claims full v1 stable incl. permission, fs, terminal | Not checked | Tests and build workflows; no AOT claim | F# runtime dependencies for a C# app; one RC only |
| **Capastrum.Acp** | `Capastrum.Acp` 1.0.0, 2026-10-20 (+ Protocol, Server, JsonRpc, MCP packages) | jrfrigat/Capastrum; one person; 1 star; 0 | MIT | 2026-10-20 / 2026-10-20; 14 (all on one day); v1.0.0 | net10.0 only; own `Capastrum.JsonRpc` | v1, typed contracts | Host (client) and agent; stdio, WebSocket, HTTP | Not checked | Tests and CI present | All history in one day; a 7-package suite for two protocols; 195 downloads |
| **AcpSdk** | `AcpSdk` 1.2.0, 2026-02-04 | `arbDEVbest/AgentClientProtocol_CsharpSDK`: **404 on 2026-12-01** | MIT | n/a (source gone) | net8, net9, netstandard2.1; **StreamJsonRpc 2.22, Nerdbank.Streams, System.IO.Pipelines** | Unknown | Package says unified client and server | Not checkable | Not checkable | Source repository no longer public; 741 downloads |
| **Agentic.ACPLibrary** (listed on the ACP community page) | none found on NuGet | `AgenticDesktop/ACPLibrary` redirects to `ShihaoShenDev/AcpSharp`: **404** | unknown | n/a | n/a | n/a | n/a | n/a | n/a | The only listing of it on the official page points to a deleted repository |
| Not assessed in depth | `Andy.Acp.Core` (repo `rivoli-ai/andy-acp` 404), `Acp.Sdk` (repo `acp-sdk/acp-sdk` 404), `SalmonEgg.Acp` (part of an app repo with 7 open items), `Acp.NetCore` (repo `xqdgithub/Acp.NetCore`, README has placeholder `your-org` badges and says "Agent Communication Protocol", last commit 2026-07-24), `Acplite.Sdk` (a bridge that makes Claude CLI and others speak ACP as an agent, not a client), `Acp.Net.Process` / `Acp.Net.Testing` (process runner and fake-agent helpers, not a protocol library), `DotHarness.Acp.Registry` (registry reader), `DotHarness` siblings, `AcpKit.Bridge`, `XamlVisualEditor.Acp`, `OpenCodeSharp.Acp`, `E2E.Acp`, `UnityAgentClient.Core` (each embedded in an app or an agent-specific wrapper) | | | | | | | | | |

### One-line verdicts

| Library | Verdict |
|---|---|
| DotHarness.Acp | Best fit on paper (net10, no dependencies, newest schema, v1 complete) but three days old with one author; re-check in about three months. |
| SvcSystems.AI.AgentClientProtocol | Most active and most complete, but `net11.0` only, so unusable from our .NET 10 app today; revisit if we move to .NET 11. |
| AcpKit | Best tolerance and AOT design, usable on .NET 10, but stale since 2026-09-10 and 14 schema minors behind. |
| dotacp | Oldest active one, but Newtonsoft plus an old StreamJsonRpc, throws on unknown kinds, no commit for 138 days. |
| libACP | Good Windows process handling and MIT, but hand-typed (10 of 19 update kinds, throws on unknown) and its fixes are unpublished. |
| acp-csharp | Abandoned since 2025-11; do not use. |
| Acp.Net (F#) | F# runtime dependencies in a C# app, one RC; no. |
| Capastrum.Acp | One day of history and a seven-package suite; no. |
| AcpSdk, Agentic.ACPLibrary, Andy.Acp.Core, Acp.Sdk | Source repositories are gone (404); cannot be verified, do not depend on them. |

### How each was judged against our needs

| Need | DotHarness | Svc | AcpKit | dotacp | libACP | acp-csharp |
|---|---|---|---|---|---|---|
| Runs on .NET 10 | yes | **no (net11)** | yes | yes | yes | yes |
| Client: initialize, session/new with mcpServers, prompt, update, permission, cancel, load | yes | yes | yes | yes | yes | partly (old schema) |
| fs/* and terminal/* handlers | yes | yes | yes | yes | yes | yes |
| Spawns the child process (Windows `.cmd`, kill tree) | no helper | yes (`ProcessOptions`, owns the process) | no (sample only) | no | **yes** | no |
| Tolerant of unknown update kinds | drops with error report | not traced | **keeps payload** | throws | throws | throws |
| Small dependency footprint | none | none | `System.IO.Pipelines` on net8 only | Newtonsoft, StreamJsonRpc | Logging abstractions | none |
| Permissive licence | Apache-2.0 | MIT | Apache-2.0 | Apache-2.0 | MIT | MIT |
| Commits and releases in last 3 months | yes (3 days of history) | yes | commits yes, none since 09-10 | no | commits yes, release no | no |
| More than one contributor | no | no (bots) | no | no | no | no |
| Issues answered | none to answer | PRs answered by the author | none | no | none | no |

## The "write our own" option

### What the client has to implement (from the published v1 schema, release schema-v1.35.0, 2026-11-23)

The stable v1 `meta.json` lists 25 methods. Our client needs the ones in bold; the rest can be declined by not advertising the matching capability, and they must answer "method not found" if the agent calls them anyway.

| Direction | Methods |
|---|---|
| We call the agent (13) | **`initialize`**, `authenticate`, **`session/new`** (`cwd` absolute, `mcpServers`), **`session/load`** and `session/resume` (only if the agent advertises them), **`session/prompt`**, **`session/cancel`** (notification), `session/set_mode`, **`session/set_config_option`**, `session/list`, `session/close`, `session/delete`, `logout` |
| The agent calls us (11) | **`session/update`** (notification), **`session/request_permission`**, `fs/read_text_file`, `fs/write_text_file`, `terminal/create`, `terminal/output`, `terminal/wait_for_exit`, `terminal/kill`, `terminal/release`, `elicitation/create`, `elicitation/complete` |
| Both ways (1) | **`$/cancel_request`** |

Types to model (stable v1 schema has 203 definitions; we need roughly 45 of them): `InitializeRequest/Response`, `ClientCapabilities`, `AgentCapabilities` (with `promptCapabilities`, `mcpCapabilities`, `sessionCapabilities`), `NewSessionRequest/Response`, `McpServer` (stdio, http, sse), `PromptRequest/Response` with `StopReason` (`end_turn`, `max_tokens`, `max_turn_requests`, `refusal`, `cancelled`), `ContentBlock` (`text`, `image`, `audio`, `resource_link`, `resource`), `SessionNotification` and the `SessionUpdate` union (19 kinds today: `user_message_chunk`, `agent_message_chunk`, `agent_thought_chunk`, `tool_call`, `tool_call_update`, `plan`, `plan_update`, `plan_removed`, `available_commands_update`, `current_mode_update`, `config_option_update`, `session_info_update`, `usage_update`, `notice`, `compaction_update`, `compaction_summary_chunk`, `subagent_update`, `session_message`, `session_message_chunk`), `ToolCall`/`ToolCallUpdate` with `ToolKind` (10 values), `ToolCallStatus` (4), `ToolCallContent` (`content`, `diff`, `terminal`, `session`), `RequestPermissionRequest/Response` with `PermissionOptionKind` (`allow_once`, `allow_always`, `reject_once`, `reject_always`) and outcome (`cancelled`, `selected`), the JSON-RPC envelope and error codes.

### Size

Measured from the libraries' own source (lines of C#, `git show` of the default branch) to anchor the estimate:

| What | Measured example |
|---|---|
| JSON-RPC peer over newline-delimited JSON, id correlation, process launch with Windows command resolution | libACP `JsonRpc` + `Streaming` + `Platform`: 1,487 lines (includes logging hooks and line-length hardening) |
| JSON-RPC layer plus client connection and interface | acp-csharp: 735 lines |
| Hand-written core of a complete v1 client and agent, without types | DotHarness `src/DotHarness.Acp`: 1,972 lines |
| Types, hand-written | libACP `Schema/`: about 2,500 lines for 10 update kinds and the stable surface |
| Types, generated for all of v1 stable | DotHarness `generated/v1-base/Dtos.g.cs`: 12,602 lines; plus 326 of bindings |

Our estimate (ours, not measured; one engineer, tests first):

| Piece | Lines of C# | Notes |
|---|---|---|
| NDJSON reader/writer on a `Stream` pair, request/response correlation, notification dispatch, inbound request handling with in-order delivery per session, `$/cancel_request`, error mapping, clean shutdown on EOF | 350 to 500 | Plain `System.Text.Json` (`JsonDocument`/`Utf8JsonReader`) and `System.Threading.Channels`; no extra package. StreamJsonRpc is not needed and brings Newtonsoft-era baggage; `AcpSdk` and `dotacp` use it. |
| Child-process launch on Windows and later Linux/macOS: resolve `npx`/`.cmd`, redirect stdio with UTF-8, stderr to the log, kill the process tree on dispose | 150 to 250 | Reference behaviour: libACP `Platform`. |
| Typed request/response records for the bold methods and the 45 types above, with `JsonElement` fallbacks for unions and open strings | 700 to 1,000 | Union decoding keeps `Unknown(kind, raw)` instead of throwing; that is the tolerance the libraries lack. |
| Session layer: fold `session/update` in order into our feed events (the mapping in the earlier plan), permission request to UI and back, cancel, MCP server hand-off | 300 to 500 | Needed with any library too. |
| Fake agent for tests (replays a transcript) and the tests | 600 to 1,000 | Includes a recorded real session from the Claude adapter once available. |
| **Total** | **about 2,100 to 3,250 including tests; about 1,500 to 2,250 without** | Comparable to a library's whole core (DotHarness 1,972). |

Time (estimate): roughly 4 to 6 working days to a client that runs one Claude session end to end with permissions and cancel, plus 1 to 2 days for Windows process hardening against the real adapter. If we later want all 25 methods typed from the schema, add a generator (below): 2 to 4 days.

### What the official SDKs do that we would mirror

| SDK (current version) | What it does |
|---|---|
| TypeScript `@agentclientprotocol/sdk` 2.12.0 | Types and validators generated from the published JSON schema with `@hey-api/openapi-ts` (`npm run generate`, with a `generate:check` that fails when the committed output differs); separate `v1` and `v2` source folders; a `protocol-router` that routes methods to typed handlers; stdio and WebSocket transports; examples for both roles. |
| Rust `agent-client-protocol` 5.6.1 | Depends on the schema crate `agent-client-protocol-schema` pinned exactly (`=1.22.0`); derive macros for handlers; a conductor and proxy crates; test crate. |
| Python `agent-client-protocol` 0.12.1 | Pydantic models generated with `datamodel-code-generator==0.92.0` (pinned). |
| Kotlin, Java | Listed on the ACP site as official libraries; not read for this note. |

Common to all three: models generated from the schema with the generator version pinned, a check in CI that regeneration is clean, separate stable and unstable (and v2) surfaces, a router from method name to typed handler, and a transport layer apart from the protocol layer. Mirror those four, not the code.

### Keeping up with protocol changes

| Approach | Notes |
|---|---|
| Vendor `schema/v1/schema.json` and `meta.json` (about 300 KB and 1 KB) from the tagged release `schema-vX.Y.Z` of `agentclientprotocol/agent-client-protocol`, record the tag and a hash, and refresh by a script plus a CI check | This is what DotHarness (lock file with digests), AcpKit (`schema/v1/stable/VERSION`) and Svc (`update-acp-schema` workflow) do. `meta.json` gives method names and direction without name heuristics. |
| Generate C# with a generic tool | `quicktype` and `NJsonSchema` handle plain objects, but ACP's tagged unions (`sessionUpdate`, `type`, `outcome`), open string enums and "unknown variant must survive" rules are not covered by them out of the box; I did not run them against this schema, so this is unverified. Evidence that it is hard: all four serious .NET libraries (dotacp, DotHarness, Svc, AcpKit) wrote their own generators (a console tool, a console tool, a Roslyn source generator, a Roslyn-based generator). |
| Hand-type the 45 types we use and add a contract test that loads the vendored schema and checks our records against it (property names, required fields, discriminator values) | Cheapest. A new schema minor then shows as a failing test list ("`SessionUpdate` has 20 kinds, we know 19") instead of a runtime exception. Recommended start. |
| Write our own small generator later, only if the hand-typed set grows past about 100 types | Borrow the design from DotHarness `tools/Acp.ProtocolGen` (Apache-2.0): one normalized contract model from the schema, emitters for DTOs and bindings, pinned input, fail rather than emit a partial surface. |

### Our own client: rules to build in from the start

1. Keep unknown `sessionUpdate` kinds, unknown enum strings and unknown fields as raw JSON; show a neutral row or ignore, never fail the turn.
2. Advertise only capabilities we implement (no `fs`, no `terminal` at first); answer other reverse requests with JSON-RPC method-not-found.
3. Stdout carries protocol frames only; stderr goes to the log; credentials in `env` and `headers` never go to logs.
4. Do not trust the reported `protocolVersion` (AcpKit documents an agent that echoes the requested version while answering in v1 shapes); build against v1 and make v2 opt-in.
5. A permission request pending when the user cancels must be answered with outcome `cancelled`.
6. Test against a replayed transcript from the real Claude adapter, not only a hand-made fake.

## What could not be verified

- Whether any library works against the real Claude Code ACP adapter (`claude-agent-acp`) on Windows: nothing was built or run, in line with "change no code". The decisive test for any candidate, and for our own client, is one real session.
- Unknown-kind behaviour was read from source, not executed. For DotHarness the connection survives and reports a notification error; for libACP and dotacp the effect on the connection (dropped notification versus a closed connection) was not traced; for Svc the generator's unknown-discriminator setting exists but I did not trace whether `SessionUpdate` uses it.
- Download counts and stars are small and say little; GitHub issue and PR lists were read for three repositories only (acp-csharp, dotacp, Svc). Open PR counts for the others come from the repository's combined open count (0).
- `Andy.Acp.Core`, `AcpSdk`, `Acp.Sdk`: source repositories return 404, so their code, tests and history are unverifiable; only NuGet metadata was read. `Acp.NetCore` source was not read beyond its README. `Capastrum` and `Acp.Net` client behaviour is from their READMEs, not source.
- Who uploaded `AgentClientProtocol4CSharp` and `Yetsmarch.AgentClientProtocol` (same repository URL and author field as `nuskey8`'s package, published 2026-04): not established.
- Whether .NET 11 is generally available on 2026-12-01: not checked; it matters only for the Svc library.
- Kotlin and Java official SDKs and the ACP TCK were not read; the earlier plan's statement that the official SDKs are "Rust and TypeScript at 1.0.0" (2026-06-25) is superseded by the current versions above (TypeScript 2.12.0, Rust 5.6.1, Python 0.12.1), read from their manifests.
- The line and day estimates for our own client are estimates, not measurements.

## Sources

Dates are the page's own date or, for APIs and repositories, the date fetched. P = primary.

| # | P | Source | Date | What it shows |
|---|---|---|---|---|
| 1 | P | [ACP community libraries](https://agentclientprotocol.com/libraries/community.md) | 2026-12-01 | Lists three .NET libraries: acp-csharp, Acp.Net (MertBasar0), Agentic.ACPLibrary; no official .NET SDK |
| 2 | P | [ACP docs index (llms.txt)](https://agentclientprotocol.com/llms.txt) | 2026-12-01 | Official libraries listed: Kotlin, Java, Python, Rust, TypeScript; v1 and v2 protocol pages |
| 3 | P | [ACP schema releases](https://github.com/agentclientprotocol/agent-client-protocol/releases) (REST: `/releases`) | 2026-11-23 | schema-v1.35.0 and schema-v2.0.0-beta.4 published; Rust crate 1.22.0 |
| 4 | P | [schema/v1/schema.json and meta.json at schema-v1.35.0](https://github.com/agentclientprotocol/agent-client-protocol/tree/schema-v1.35.0/schema/v1) | 2026-11-23 | 203 definitions, 25 methods with direction, 19 `SessionUpdate` kinds, enum values (computed from the files) |
| 5 | P | [ACP v1 schema page](https://agentclientprotocol.com/protocol/v1/schema.md) | 2026-12-01 | Method list and capability gates (read to 100,000 of 203,731 characters) |
| 6 | P | [TypeScript SDK package.json](https://github.com/agentclientprotocol/typescript-sdk/blob/main/package.json) | 2026-12-01 | Version 2.12.0; schema generation with `@hey-api/openapi-ts`, `generate:check` script; v1 and v2 folders |
| 7 | P | [Rust SDK Cargo.toml](https://github.com/agentclientprotocol/rust-sdk/blob/main/Cargo.toml) | 2026-12-01 | SDK crates 5.6.1, schema crate pinned `=1.22.0`, Apache-2.0 |
| 8 | P | [Python SDK pyproject.toml](https://github.com/agentclientprotocol/python-sdk/blob/main/pyproject.toml) | 2026-12-01 | Version 0.12.1; `datamodel-code-generator==0.92.0` |
| 9 | P | [DotHarness/acp-dotnet](https://github.com/DotHarness/acp-dotnet) (clone, `specs/acp-sdk.md`, README, workflows) | 2026-11-28 last commit | net10, coverage claims, pinned schema-v1.35.0, release automation, 3 commits |
| 10 | P | [NuGet DotHarness.Acp](https://www.nuget.org/packages/DotHarness.Acp) | 2026-11-28 | 0.2.0, Apache-2.0, net10.0, no dependencies, 334 downloads |
| 11 | P | [IvanJosipovic/SvcSystems.AI.AgentClientProtocol](https://github.com/IvanJosipovic/SvcSystems.AI.AgentClientProtocol) (clone, README, csproj, issues) | 2026-11-17 last commit | net11.0 only, client and agent, security policy, TCK workflow, 38 commits, 12 alphas |
| 12 | P | [NuGet SvcSystems.AI.AgentClientProtocol](https://api.nuget.org/v3-flatcontainer/svcsystems.ai.agentclientprotocol/index.json) | 2026-11-14 | 1.0.0-alpha.1 to alpha.12; nuspec target group net11.0, MIT |
| 13 | P | [vezaynk/acpkit](https://github.com/vezaynk/acpkit) (clone, README, log) | 2026-09-10 last commit | Open enums, `SessionUpdateUnknown`, AOT, schema v1.21.0 and v2.0.0-alpha.3, "early" status |
| 14 | P | [NuGet AcpKit.Client.V1 / Core / Protocol.V1](https://api.nuget.org/v3-flatcontainer/acpkit.client.v1/index.json) | 2026-09-11 | 0.1.0, Apache-2.0, net8.0 and net10.0, dependencies |
| 15 | P | [timxx/dotacp](https://github.com/timxx/dotacp) (clone, READMEs, issues) | 2026-07-16 last commit | 124 commits, one author, Newtonsoft and StreamJsonRpc, schema v1.19.0, open issue on Newtonsoft |
| 16 | P | [NuGet dotacp.client / dotacp.protocol](https://api.nuget.org/v3-flatcontainer/dotacp.client/index.json) | 2026-07-19 | 2026.7.19, Apache-2.0, netstandard2.0 to net10.0, dependencies |
| 17 | P | [sargeMonkey/libACP](https://github.com/sargeMonkey/libACP) (now devsanity-ai/libACP; clone, README, source) | 2026-11-17 last commit | MIT, net8/net10, v1 stable surface, Windows command resolution, 10 update kinds, throws on unknown |
| 18 | P | [NuGet LibAcp](https://api.nuget.org/v3-flatcontainer/libacp/index.json) | 2026-05-18 | 0.1.0 only, MIT |
| 19 | P | [nuskey8/acp-csharp](https://github.com/nuskey8/acp-csharp) (clone, issues and PRs) | 2025-11-05 last commit | Last commit 391 days ago, 20 stars, PRs 9 and 10 unanswered, 8 update kinds, throws on unknown |
| 20 | P | [NuGet AgentClientProtocol, AgentClientProtocol4CSharp, Yetsmarch.AgentClientProtocol](https://api.nuget.org/v3-flatcontainer/agentclientprotocol/index.json) | 2025-11-05 and 2026-04-21 | Versions and dates; re-uploads share the repository URL |
| 21 | P | [dburriss/acp-net](https://github.com/dburriss/acp-net) and [NuGet Acp.Net](https://www.nuget.org/packages/Acp.Net) | 2026-09-28 | F# implementation, FSharp dependencies, 0.0.1-rc1 |
| 22 | P | [jrfrigat/Capastrum](https://github.com/jrfrigat/Capastrum) and [NuGet Capastrum.Acp](https://www.nuget.org/packages/Capastrum.Acp) | 2026-10-20 | Seven-package MCP and ACP suite, 14 commits on one day, net10 |
| 23 | P | [MertBasar0/acp-net](https://github.com/MertBasar0/acp-net), [cristipufu/acplite](https://github.com/cristipufu/acplite), [xqdgithub/Acp.NetCore](https://github.com/xqdgithub/Acp.NetCore) | 2026-08-10, 2026-10-27, 2026-07-24 | Process runner and test helpers; a CLI bridge for ACP agents; a README with placeholder badges |
| 24 | P | [AgenticDesktop/ACPLibrary](https://github.com/AgenticDesktop/ACPLibrary) (301 to ShihaoShenDev/AcpSharp, then 404); `arbDEVbest/AgentClientProtocol_CsharpSDK`, `rivoli-ai/andy-acp`, `acp-sdk/acp-sdk` (404) | 2026-12-01 | Listed or packaged projects whose source no longer exists |
| 25 | P | [NuGet search for ACP packages](https://azuresearch-usnc.nuget.org/query?q=agent+client+protocol&prerelease=true) | 2026-12-01 | The package inventory behind the table (searches: "agent client protocol", "acp agent", "acp client"); not guaranteed exhaustive |
| 26 | P | [GitHub repository search](https://api.github.com/search/repositories?q=agent-client-protocol+dotnet) | 2026-12-01 | Repositories in C# mentioning ACP; the source of the second tier |
| 27 | | [activegraph-acp-research-2026-12-01.md](activegraph-acp-research-2026-12-01.md) | 2026-12-01 | The earlier plan this note verifies |
