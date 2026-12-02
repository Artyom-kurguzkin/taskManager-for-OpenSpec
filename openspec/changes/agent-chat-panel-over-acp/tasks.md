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
