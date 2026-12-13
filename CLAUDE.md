# Working in this repository

Read `openspec/REPO-TASKS.md` in full (not the first screen of it) before any work on the board's items. It holds the rules; the `repo-tasks` MCP tools are the only way to touch `openspec/`.

## Finishing the job

- Work on an item to the end. Come back to the owner only when it is done: every chunk merged, the whole test suite green, the change checked in the running app, the board updated.
- Merge the subagents' branches into the current branch yourself, **uncommitted**, and run the whole suite. Do not ask first: merging into the working tree is not committing. Never commit unless asked.
- If `git merge` refuses because of the owner's staged or unstaged changes, apply the diff instead (`git diff <base> <branch> | git apply`). Never stash, reset or check out over their work.
- A question with a sensible default is no reason to stop: take the default, say so, keep going. Ask only what only the owner can decide, and keep working on everything else meanwhile.
- The owner's statuses are theirs: say when an item looks ready to move, never move it.

## Product rules the owner has set

- Board, list and calendar are one browser: they share the same logic and functionality (grouping, hiding, collapsing, empty groups, menus). A change to one applies to all three.

## Running the app

- `dotnet publish TaskManager -p:PublishProfile=dist` builds `dist\TaskManager.exe` (the app the owner runs and the MCP server agents use).
