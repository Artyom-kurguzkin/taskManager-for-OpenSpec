## ADDED Requirements

### Requirement: Every write names its agent
The board tools are used by agents only. Every tool that writes (board_log, board_note, board_update) SHALL require `agent`, the agent's own name, and its schema SHALL list it as required. A call without `agent`, or with a blank one, SHALL be refused saying the call must be signed with the agent's name, and nothing SHALL be written; no environment variable, caller or default SHALL stand in for it.

#### Scenario: A write without agent
- **WHEN** an agent calls board_log, board_note or board_update without `agent`, or with a blank one
- **THEN** the call is refused, saying it must be signed with the agent's name
- **AND** nothing is written

#### Scenario: The tools list
- **WHEN** an agent lists the board tools
- **THEN** board_log, board_note and board_update list `agent` as required, and no read tool takes it

### Requirement: Agents never sign as a real person
A write through the board tools whose `agent` is a person (see Who is a person) SHALL be refused, the answer naming the name and why it is a person's, and nothing SHALL be written. The name SHALL NOT be replaced by another.

#### Scenario: An agent passes a commit author's name
- **WHEN** an agent calls board_log, board_note or board_update with `agent` set to someone who authored a commit in the repository
- **THEN** each call is refused, saying that name is a person, a commit author
- **AND** the item's events, notes, title and agent stamp are as they were

#### Scenario: An agent passes the git user.name
- **WHEN** an agent calls board_log with `agent` set to the repository's git user.name
- **THEN** the call is refused, saying that name is the git user.name, and no event is written

#### Scenario: An agent passes a saved contributor's name
- **WHEN** an agent calls board_log with `agent` set to a teammate who never committed but is saved as a contributor on an item
- **THEN** the call is refused, naming that item, and no event is written

### Requirement: Who is a person
A person SHALL be the repository's git user.name, anyone who authored a commit in the repository (all branches), or a name the owner saved as a contributor on any item, compared without case. A name of the form `agent [..]`, a name found only in Co-Authored-By trailers and an agent's name saved as a contributor by an older version SHALL NOT be persons. The commit authors SHALL be kept per repository and read again when HEAD moves.

#### Scenario: A former agent's name and a co-author's name
- **WHEN** an agent signs with an agent's name an older version saved as a contributor, or with a name found only in a Co-Authored-By trailer
- **THEN** the event keeps that name

### Requirement: Own names stay
An agent's own name SHALL be kept as given, and writes the owner makes in the app SHALL stay signed by the owner.

#### Scenario: An agent's own name and the owner's writes
- **WHEN** an agent signs with its own name and the owner then writes in the app
- **THEN** the agent's event carries the agent's name and the owner's event carries the owner's name

### Requirement: The chat panel signs with its agent's name
A board call from the chat panel's agent SHALL reach the tools with `agent` set: the name the agent gave, else the chat agent's own name. The chat SHALL never pass a person's name, and a person's name the agent gives SHALL be refused as for any agent.

#### Scenario: The chat's agent leaves agent out
- **WHEN** the chat's agent calls board_note and board_update without `agent`
- **THEN** the notes and the subtask are written, signed with the chat agent's own name

#### Scenario: The chat's agent gives a person's name
- **WHEN** the chat's agent calls board_log with `agent` set to a commit author
- **THEN** the call is refused and no event is written

### Requirement: Agents are not contributors
A write through the board tools SHALL NOT add the agent to an item's contributors. A `contributors` that names anyone who is not a person (an agent, the caller too) SHALL be refused, nothing of the call being written. A saved contributor that is an agent (`agent [..]`, the item's agent, a Claude) and no person SHALL NOT be shown, and the owner's next edit of the list SHALL write without it.

#### Scenario: An agent logs, notes and updates
- **WHEN** an agent calls board_log, board_note and board_update on an item
- **THEN** the item's contributors are as they were

#### Scenario: An agent passes itself in contributors
- **WHEN** an agent calls board_update with a new title and `contributors` naming a commit author, itself and `agent [Opus 5.5]`
- **THEN** the call is refused, naming the two agents, and the title and contributors are as they were
- **AND** the same call with the commit author alone saves the commit author

#### Scenario: An agent saved by an older version
- **WHEN** an item's saved contributors hold an agent's name and a teammate who never committed, and the owner then adds a person
- **THEN** the board and board_get show the teammate and the person, not the agent
- **AND** the saved list has the agent gone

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
