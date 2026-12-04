# Tasks

## 1. MCP should not allow to mark real users as authors

- [x] 1.1 Reproduce: agent passes a person's name to board_log / board_note / board_update (tests red)
- [x] 1.2 One check where agent names enter the writer: git user.name or non-agent contributor becomes agent [model], answer says so
- [x] 1.3 Chat panel passes its chosen model to the board tools
- [x] 1.4 Delta spec integration-with-agents
- [x] 1.5 Full suite green; hand back unstaged on main
- [x] 1.6 Found by the fix (4 Dec): the screenshot's row was a commit 'mentions' row, made by an agent committing under the owner's git user.name - the app's own agent runs (sandbox launcher, chat session) must commit as agent [model] (GIT_AUTHOR_NAME / GIT_COMMITTER_NAME), and a commit whose trailer says Co-Authored-By: Claude shows the agent, not the owner, in the worklog row
- [x] 1.7 Found by the fix (4 Dec): who is a person is judged by current agentBy stamps only, so a former agent name becomes a person - judge by the repository's commit authors (git shortlog) + git user.name instead, cached per repository
- [x] 1.8 Found by the fix (4 Dec): a commit row shows 'fileâ€¦' - git output is read in the wrong encoding (GitCli must read UTF-8)
- [x] 1.9 Found by 1.6 (4 Dec): the agent's git identity is set when its process starts, before the chat's model is known, so first commits read 'agent [Claude]' - take the model saved in the chat settings at start, and when a session picks another model set the sandbox's git user.name to 'agent [<model>]' (sbx exec git config) before the first prompt
- [x] 1.10 Found by 1.9 (4 Dec): a model picked mid-session does not change the commit identity (call SetCommitIdentityAsync on the model change, before the next prompt); the delta spec requirement 'The app's agents commit as agents' still says env for the sandbox - it is git config now
- [x] 1.11 Bug n983 (4 Dec): an agent is not a contributor - board_update `contributors` keeps persons only (agent names dropped, warned), agent names already saved are not shown by the board or MCP reads and the owner's next edit drops them; AgentGuide no longer tells agents to add themselves
- [x] 1.12 Owner (4 Dec): agent required on every write, a person's name or a missing name is refused, never renamed; contributors naming an agent refused
- [x] 1.13 Bug #wi215 n1011 (4 Dec): the item page's Details contributors field draws the agent stamp (agentBy) as a contributor chip - draw saved contributors only; the unreviewed-agent review control gets its own agent row

## 2. #wi248 MCP: agents cannot move or create work items · merged 2026-12-05

- [x] 2.1 Remove status changes from the agent tools (board_update status and any side-effect move)
- [x] 2.2 Remove work item creation from the agent tools (board_create and any other path)
- [x] 2.3 Rewrite the MCP instructions, tool descriptions and the REPO-TASKS.md guide
- [x] 2.4 Fix the #wi247 tests and fake agent scripts that create items or set a status
- [x] 2.5 Check through a hidden app's MCP endpoint; hand back unstaged

## 3. #wi260 MCP should return feed attachments · merged 2026-12-05

- [x] 3.1 board_get detailed lists note and description attachments; board_attachment returns the file (image/text/blob), traversal refused
- [x] 3.2 board_attach stores the file, records the event and the reference; 10 MB limit; agent required
- [x] 3.3 Both tools over HTTP MCP, the chat bridge and the shim; server instructions + AgentGuide v24
- [x] 3.4 Delta spec on integration-with-agents, board_validate
