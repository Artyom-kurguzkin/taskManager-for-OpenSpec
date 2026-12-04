## ADDED Requirements

### Requirement: Agents never sign as a real person
A write that comes through the board tools (HTTP, the stdio relay or the chat panel) SHALL NOT be signed with a person's name (see Who is a person). Such a name SHALL be replaced by `agent [<model>]` and the tool's answer SHALL say so.

#### Scenario: An agent passes a commit author's name
- **WHEN** an agent calls board_log, board_note or board_update with `agent` set to someone who authored a commit in the repository
- **THEN** the events, the note and the agent stamp are signed `agent [<model>]`
- **AND** the answer says the name was replaced and by what

#### Scenario: An agent passes the git user.name
- **WHEN** an agent calls board_log with `agent` set to the repository's git user.name
- **THEN** the event is signed `agent [<model>]`, not with that name

### Requirement: Who is a person
A person SHALL be the repository's git user.name or anyone who authored a commit in the repository (all branches), compared without case. A name of the form `agent [..]`, a name found only in Co-Authored-By trailers and a contributor who never committed SHALL NOT be persons. The commit authors SHALL be kept per repository and read again when HEAD moves.

#### Scenario: A former agent's name and a co-author's name
- **WHEN** an agent signs with a contributor's name that no commit authored, or with a name found only in a Co-Authored-By trailer
- **THEN** the event keeps that name

### Requirement: The model in a replaced name
The model in `agent [<model>]` SHALL be the one the caller gives (the chat panel's chosen model), else RTM_AGENT, else Claude.

#### Scenario: A chat running Opus 5.5
- **WHEN** an agent in a chat whose chosen model is Opus 5.5 signs with a person's name
- **THEN** the write is signed `agent [Opus 5.5]`

### Requirement: Own names stay
An agent's own name SHALL be kept, and writes the owner makes in the app SHALL stay signed by the owner.

#### Scenario: An agent's own name and the owner's writes
- **WHEN** an agent signs with its own name and the owner then writes in the app
- **THEN** the agent's event carries the agent's name and the owner's event carries the owner's name

### Requirement: The app's agents commit as agents
An agent the app starts (the chat's agent, in the project's sandbox or on this computer) SHALL commit as `agent [<model>]` with a noreply email, never under the owner's git identity. The model SHALL be the chat's chosen model, else the one the chat settings kept, else Claude. In the sandbox the identity SHALL be git config set through `sbx exec`; on this computer it SHALL be the agent's environment.

#### Scenario: A chat's agent starts in the sandbox
- **WHEN** the chat starts its agent in the sandbox with Opus 5.5 chosen
- **THEN** `sbx exec` sets the sandbox's global git user.name to `agent [Opus 5.5]` and user.email to a noreply address
- **AND** the agent's start carries no git environment

#### Scenario: A model is picked during a sandboxed session
- **WHEN** the owner picks another model in a running sandboxed session
- **THEN** `sbx exec` sets the sandbox's git user.name to `agent [<that model>]` before the next prompt is sent
- **AND** the agent is not started again

#### Scenario: A chat's agent starts on this computer
- **WHEN** the chat starts its agent unsandboxed with Opus 5.5 chosen
- **THEN** the agent's environment names `agent [Opus 5.5]` as git author and committer, with a noreply email

#### Scenario: An unsandboxed session shows another model than it started with
- **WHEN** an unsandboxed agent started with Claude and its session shows Opus
- **THEN** the agent is started once more, before the first prompt, with `agent [Opus]` in its environment

### Requirement: A commit row shows the agent that made it
A commit row in the worklog SHALL show as its author the first Co-Authored-By name that is not a person, followed by "with" and the commit's author; a commit without such a trailer SHALL show its author.

#### Scenario: A commit co-authored by an agent
- **WHEN** a commit by Ann Owner carries `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`
- **THEN** its worklog row shows `Claude Opus 5.5 with Ann Owner`

#### Scenario: A commit co-authored by a person
- **WHEN** a commit by Bo Builder carries a Co-Authored-By trailer naming Ann Owner, who authored commits
- **THEN** its worklog row shows `Bo Builder`
