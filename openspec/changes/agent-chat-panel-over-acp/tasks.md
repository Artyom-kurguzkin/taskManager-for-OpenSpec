# Tasks

## 1. Tasks

- [x] 1.1 C1 End-to-end slice and fake agent (IAgentConnection, ACP client, ChatSession, minimal ChatPanel) <!-- agent: Claude -->
- [x] 1.2 C2 Sandbox launcher (sbx create/exec, hidden board folders, path mapping) <!-- agent: Claude -->
- [x] 1.3 C3 Board tools for the session and the via link <!-- agent: Claude -->
- [x] 1.4 C4 The column: bubbles, permissions, open in feed <!-- agent: Claude -->
- [x] 1.5 C5 Chat store and sync <!-- agent: Claude -->
- [x] 1.6 C6 Prompt strip and overlay <!-- agent: Claude -->
- [x] 1.7 C7 Input pane, bottom bar, answer to note <!-- agent: Claude -->
- [ ] 1.8 C8 Excalidraw in replies (later, when the owner asks) <!-- agent: Claude -->
- [ ] 1.9 Regression run and real-app check <!-- agent: Claude -->
- [x] 1.10 Bug: the agent panel does not show at the owner's window size (about 1280 CSS px wide). It is hidden under 1400 CSS px by app.css and MainLayout's narrowWindow.
- [x] 1.11 Bug: the chat's Settings popover is cut off on its left (headings read "onnection", "gent command"); it grows past the panel's edge and the panel clips it. A stray ")" shows beside it. Model and mode menus to be checked for the same.
- [x] 1.12 Remove the chat input's bubble (border, rounded corners, own background, resize grip): plain text on the panel's background under the drag line. Owner: "i hate this input bubble. remove it".
- [x] 1.13 Bug: with no Claude login in the sandbox a prompt ends with a bare "Authentication required" and Try again; it must say to log in to Claude in the sandbox and offer Log in right there <!-- agent: Claude -->
- [x] 1.14 Feed: entries must not be highlighted blue when hovered (owner: "dont want that") <!-- agent: Claude -->
- [x] 1.15 Flaky test: "Turn into note writes a note on the active pane's item, stamped as the agent's" failed in 2 of 7 full runs; find the cause (test or a real race) and fix it <!-- agent: Claude -->
- [x] 1.16 Bug (owner screenshot, 2 Dec): chat Settings popover is misformatted with a long sandbox name — the name drops under its label and wraps mid-name, the 'Run agents without a sandbox' label wraps, the rows do not line up, and the popover runs past the window edge <!-- agent: Claude -->
- [x] 1.17 Bug (owner, 2 Dec): in a project with no sandbox yet, Settings → Log in has nothing to connect to (it runs sbx exec against a sandbox that does not exist). Log in must create the sandbox first, showing progress, then open the login terminal <!-- agent: Claude -->
- [x] 1.18 Bug (owner, 2 Dec): the chat is not working in the real app. In 'Business Intelligence And Finance Tools' no sandbox, no chat file and no log line appear; in repo-task-manager turns end in 'Authentication required'. Reproduce with the real sandbox path, find the root cause, fix <!-- agent: Claude -->
- [x] 1.19 Change (owner, 2 Dec): the sandbox starts with the app, not after the first message — when the app opens a project (and when the owner switches project) the project's sandbox is created if missing and started in the background, with its state shown in the chat panel <!-- agent: Claude -->
- [x] 1.20 Bug (owner, 2 Dec): the model picker says 'Default (recommended)' — it must name the specific model in use, never a 'default' or 'recommended' label <!-- agent: Claude -->
- [x] 1.21 Bug (found in diagnosis, 2 Dec): inside the sandbox git reports every tracked file under openspec/ as deleted (empty read-only overlay, SandboxLauncher.cs:124), and the agent tells the owner about it and may act on it <!-- agent: Claude -->
- [x] 1.22 Bug (found in diagnosis, 2 Dec): a project that is a git worktree (.git is a file) fails on the first send — the git config step after sbx create errors with 'not a git repository' (SandboxLauncher.cs:132) and leaves the sandbox half set up <!-- agent: Claude -->
- [x] 1.23 Gap (found in diagnosis, 2 Dec): the empty chat panel gives no hint, and nothing is logged when a send starts or a sandbox is created; sbx and docker calls have no timeout <!-- agent: Claude -->
- [x] 1.24 Bug (found in checks, 2 Dec): the chat bottom bar wraps with a dangling '|' separator at the end of a line; and a stray menu backdrop was already open in the hidden app and swallowed the first click on the model button — find where it comes from <!-- agent: Claude -->
- [x] 1.25 Bug (found in checks, 2 Dec): any click or text-selection drag inside a reply or event bubble opens its menu (Turn into note / Copy), whose backdrop then swallows the next click — selecting text in a reply must not open the menu <!-- agent: Claude -->
- [x] 1.26 Bug (owner screenshot, 2 Dec): model and mode are greyed out until the first message is sent — the owner must be able to pick the model and mode straight away, before sending anything <!-- agent: Claude -->
- [ ] 1.27 Bug (owner screenshot, 2 Dec, dark theme): the bottom bar shows a divider only before Settings, none between attachments, model and mode; and the 'Sandbox ready' line is cut off by the bottom edge of the window <!-- agent: Claude -->
- [ ] 1.28 Bug (found in checks, 2 Dec): with the real adapter the default model shows as 'default', not the model's name — the adapter's description of its default choice no longer matches another choice's name <!-- agent: Claude -->
- [ ] 1.29 Bug (found in checks, 2 Dec): after a prompt was sent, switching project leaves the chat talking to the old project's session <!-- agent: Claude -->
- [ ] 1.30 Bug (found in checks, 2 Dec): two tests fail now and then for timing reasons (Log in opens nothing…; A project that opens gets its sandbox created once…); and a missing adapter shows a raw .NET process error instead of a plain message <!-- agent: Claude -->
