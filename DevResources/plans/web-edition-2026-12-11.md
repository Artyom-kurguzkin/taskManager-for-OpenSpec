# Web edition of Repo Tasks (#wi228)

Status: plan only, written 2026-12-11, detailed the same day. Nothing is built. Work item #wi228 (app hosting). Stage 0 (the spike) decides whether the rest goes ahead.

How to use this file: every task below is sized for one subagent and ends in checks another agent can run. A builder (the cheapest model that can do it, named per task) does the task. A reviewer on Opus then runs the checks, runs the whole suite, and merges. Nobody commits.

## 1. Why

Owner, 2026-12-08 to 2026-12-11: a simplified Repo Tasks that runs in a browser from a hosted page, so people can try it without installing. Project data stays on the user's computer unless the project is connected to shared storage. Settings has a button that installs the full desktop app.

Today the app is Blazor components inside a Photino window, all in one project, `TaskManager/`. The components can run in a browser as Blazor WebAssembly. The window, the agent endpoint and everything that starts a process cannot.

## 2. What the web edition is

| Area | Web edition |
|---|---|
| Board, list, calendar, work items, notes, features, roadmap, analytics | Same as desktop |
| SQLite index and search | Kept |
| Board sync with connected storage | Kept, S3-compatible storage only (Cloudflare R2) |
| Git history, linked commits | Not available |
| Agent panel, chats, MCP endpoint, sandbox | Not available |
| Open in editor, open folder in Explorer, extra windows, self-update | Not available |
| Opening a project | Pick an `openspec/` folder, or paste a connection string |
| Saving | "Save as": the user picks where the `openspec/` folder is written |
| Unsaved work | Kept as a draft in the browser's own storage |
| Moving an item to Completed | Marked Completed in its file; a desktop app archives it later |
| Install | Settings button that downloads the latest GitHub release |

## 3. Decisions

Each is the owner's unless marked "default", which means I chose it while planning and the owner has not ruled on it.

1. **Split the host from the UI.** A UI project holds the components and the app code they need. The host project holds what differs between desktop and web.
2. **One host project, built two ways by a flag.** `dotnet publish TaskManager -p:Web=true` builds the browser app; without the flag, the desktop app as today. Task S1 proves that one project file can do both. If it cannot, work stops and the owner decides what to do.
3. **SQLite stays in the web edition.**
4. **No git and no agent panel in the web edition.**
5. **Saving is a save-as.** The page works on a copy in memory and writes the `openspec/` folder where the user points.
6. **Completed is recorded, not archived, on the web.** A desktop app does the real archive when it next opens or syncs the project.
7. **Install goes to GitHub releases.**
8. **Drafts live in browser storage. A project with connected storage also syncs,** through the same sync engine the desktop uses (`BoardSync`), not a second mechanism.
9. **Sharing is a connection string the user pastes in.** It holds what the desktop's board-storage settings hold: endpoint, bucket, prefix and the two keys. Projects stay separated by prefix.
10. **The web edition never saves the connection string.** It is held in the page's memory and is gone when the tab closes or reloads.
11. **No extra protection for now.** Connected storage is used by the owner and a few beta testers. TLS in transit, R2's own encryption at rest. Per-project encryption keys, keys limited to one prefix and key vaults are deferred to the public rollout.
12. **Installing gives a local copy that syncs.** The desktop app takes the same connection string.
13. **Chats are never synced.** They stay on the computer that ran them. Done in the desktop code on 2026-12-11 (decision notes #n1116, #n1117).
14. **Plans are detailed enough to hand out as checkable tasks.**
15. Default: **the library projects need no build symbol.** Code that must behave differently in a browser asks `OperatingSystem.IsBrowser()`. Only the host project has a `WEB` symbol.
16. Default: **`AppMode.Web`** (true in the browser) is what components check to hide features.
17. Default: **`wwwroot/` stays in the host project,** shared by both builds, so no file path in the pages changes. The web build has its own start page file.
18. Default: **the browser copy of a project lives in the page's in-memory file system** under `/work/<project>/`, and the draft store copies it to IndexedDB.
19. Default: **the SQLite index is not kept in the draft.** It is rebuilt from the files when a project opens.
20. Default: **the connection string format** is one line: `rtm-storage:` followed by base64url of the JSON `{"provider":"s3","endpoint":…,"bucket":…,"prefix":…,"accessKey":…,"secretKey":…}`.
21. Default: **browser checks run in Playwright,** in a new test project, `TaskManager.Web.Tests`. This adds one test-only dependency.
22. Default: **the browser copy stays even when sync is on,** because the sync engine needs a local copy and the page should work offline.

## 4. Facts the plan rests on

Checked in the code and the NuGet cache on 2026-12-11.

**Size of the host project today (files):** `Components` 63, `AppState` 27, `Helpers` 25, `Agents` 20, `wwwroot` 14, `Mcp` 8, `BackgroundJobs` 3, `Api` 1.

**Files outside `Agents/`, `Mcp/`, `Api/` that mention agent code or Photino** (each needs a decision in task A2):
- `AppState/`: `AppMode.cs`, `CacheState.cs`, `ChatIndex.cs`, `Panes.cs`, `Workspace.cs`
- `BackgroundJobs/BoardSyncService.cs`
- `Components/Chat/` (11 files) and `Components/Pages/Chat/` (2 files): all chat UI
- `Components/Layout/`: `MainLayout.razor`, `PaneHost.razor`, `SideNav.razor`
- `Components/Pages/Settings/SettingsPage.razor`, `Components/Pages/Worklog/Worklog.razor`
- `Helpers/`: `Failures.cs`, `WebViewHealth.cs`, `WindowFrame.cs`

**Code a browser cannot run as it is** (known sites; task S4 produces the full list):

| What | Where | In the browser |
|---|---|---|
| Named mutex | `OpenSpecStore/FolderLock.cs`, `OpenSpecStore/IdAllocator.cs` | Not supported. One page is one process, so no lock is needed. |
| File watcher | `OpenSpecStore/OpenSpecStoreModule.cs`, `GitHistory/GitWatcher.cs` | Not supported. Nothing else writes the in-memory copy. |
| Starting a process | `WorkItems/Infrastructure/OpenSpecCli.cs`, `GitHistory/Infrastructure/GitCli.cs`, `OpenSpecStore/Verification.cs`, `Helpers/EditorLauncher.cs`, `Helpers/FolderOpener.cs`, `Helpers/UpdateHelper.cs` | Not supported. |
| Windows key protection (DPAPI) | `AppState/BoardStorage.cs` | Not supported. Keys are held in memory (task J2). |
| Windows calls | `Helpers/WindowFrame.cs`, `Helpers/WebViewHealth.cs`, `Helpers/AppLog.cs` (console attach), `Helpers/UiWatchdog.cs` | Stay in the desktop host. |
| Connection handler | `BoardSync/Storage/S3Storage.cs:31` (`SocketsHttpHandler`) | Not supported. Use the browser's handler. |
| SQLite WAL mode | `AppState/IndexDb.cs:180` | Likely not supported on the in-memory file system. Use another journal mode. |
| App folders | `Helpers/Paths.cs` (`LocalApplicationData`), `AppState/SettingsStore.cs` (`ApplicationData`) | No such folders. Set `RTM_HOME` and `RTM_SETTINGS` at startup. |
| Blocking waits on unfinished work | Not counted reliably yet | Hang or throw. Task S4 lists them. |

**Things that already work in a browser:**
- `S3Storage` and `S3Signer` use plain `HttpClient`, SHA-256 and HMAC, with no SDK. `IBoardStorage` is asynchronous throughout.
- The NuGet package `SQLite 3.53.4` (pulled in by `SQLitePCLRaw.bundle_e_sqlite3 3.0.5`) contains `runtimes/browser-wasm/nativeassets/net9.0/e_sqlite3.a` and adds it to a browser build automatically. There is a `net8.0` and a `net9.0` copy, none for `net10.0`; task S2 proves it links.
- The sync's project check needs no git: `SyncOptions.ProjectId` is null when there is no repository.

**Desktop-only services registered in `Program.cs`** (the web start-up registers none of them, or a stand-in): `AppUpdates`, `EditorLauncher`, `FolderOpener`, `WindowLauncher`, `MainWindowLauncher`, `AgentStatus`, `FolderPicker`, `FilePicker`, `WindowFrame`/`IWindowChrome`, `IAgentLauncher`, `ChatStore`, `ChatSession`, `ChatSessions`, `BoardBridge`.

**Shared services both hosts register:** `SettingsStore`, `BoardStorageSettings`, `SyncSetup`, `BoardSyncService`, `Workspace`, `UiService`, `AppMode`, Radzen.

**The page's content rules** (`wwwroot/index.html`) allow connections to the page's own address only. The web start page must also allow WebAssembly (`script-src 'self' 'wasm-unsafe-eval'`) and connections to the storage (`connect-src 'self' https:`).

**The bucket setting the owner of a connected storage makes once** (R2 dashboard, bucket, Settings, CORS policy), with the web edition's address filled in:

```json
[{"AllowedOrigins":["https://artyom-kurguzkin.github.io"],
  "AllowedMethods":["GET","PUT","DELETE","HEAD"],
  "AllowedHeaders":["*"],
  "ExposeHeaders":["ETag"],
  "MaxAgeSeconds":3600}]
```

## 5. Target layout

```
TaskManager.Ui/            new. Razor class library, RootNamespace TaskManager (namespaces do not change).
  Components/              all components except Chat/ and Pages/Chat/
  AppState/                all except ChatIndex.cs and IndexDb.Chats.cs
  BackgroundJobs/          as today
  Helpers/                 all except the desktop-only ones listed in task A1
  Web/                     new: IProjectFiles and the other small seams (task A2)
TaskManager/               the host.
  Program.cs               desktop start, as today            (left out of the web build)
  Program.Web.cs           new: browser start                 (left out of the desktop build)
  Agents/ Mcp/ Api/        desktop only                       (left out of the web build)
  Components/Chat/, Components/Pages/Chat/   desktop only
  Helpers/                 the desktop-only helpers
  Web/                     new: the browser implementations   (left out of the desktop build)
  wwwroot/                 shared; index.html (desktop), index.web.html (web), js/web-files.js, js/web-drafts.js
TaskManager.Tests/         as today, plus a reference to TaskManager.Ui
TaskManager.Web.Tests/     new: Playwright checks, test category Web
```

## 6. Rules for every task

- Read `CLAUDE.md` and `openspec/REPO-TASKS.md` in full first.
- Never commit, stash, reset or discard. The owner has uncommitted work in the tree.
- Never edit `openspec/` by hand; use the `repo-tasks` tools. Never create a work item or change a status.
- Post a `board_log` on #wi228 when a task starts and when it ends, with the test totals line.
- The desktop app must behave exactly as before after every task. The whole suite (`dotnet test TaskManager.Tests`) stays green.
- Never publish with the `dist` profile into `dist\`: it stops the owner's running app. Publish to a scratch folder (`-p:UpdateDist=false -o <folder>`).
- Do only the task. Anything else you notice goes in your report.

## 7. Tasks

Model: the cheapest that can build it. Every task is then reviewed, tested and merged by an Opus subagent.

### Stage 0: the spike (throwaway branch `spike/web`, nothing is merged)

Goal: four yes-or-no answers and one list. Speed matters more than tidiness here; the code is thrown away.

| ID | Task | Model | Done when |
|---|---|---|---|
| S1 | In a git worktree, make `TaskManager/` build as a browser app with `-p:Web=true` while still building as the desktop app without it. Use explicit, conditional SDK imports in the project file, a separate `obj-web/` folder, `RuntimeIdentifier=browser-wasm`, the desktop packages and folders removed under the flag, and a minimal `Program.Web.cs` that shows one static component. Leave out whatever blocks the build and write down what you left out. | sonnet | Both `dotnet build TaskManager` and `dotnet build TaskManager -p:Web=true` succeed from a clean tree, one after the other, in either order. The report says whether one project file works or two are needed, with the working project file attached. |
| S2 | In the S1 build, open a SQLite database on the in-memory file system through `Microsoft.Data.Sqlite`, create an FTS5 table, insert, search, close, reopen. Try `journal_mode=WAL`, then `DELETE`, then `MEMORY`. Open a second read-only connection to the same file while the first is open. | sonnet | A page that prints the result of each step. The report names the journal modes that work, whether two connections work, the publish size, and the exact workload command that was needed (`dotnet workload install wasm-tools`). |
| S3 | In the S1 build, read a small `openspec/` folder picked by the user (File System Access API, with `<input webkitdirectory>` as fallback) into `/work/demo/openspec/`, then run the real `OpenSpecStoreApi.Open` and the items query on it and print the item titles. | sonnet | The titles of a sample project appear in Chrome. The report lists every exception hit on the way and the line it came from. |
| S4 | No code. List every place in `OpenSpecStore/`, `WorkItems/`, `Notes/`, `Features/`, `LinkedTestRuns/`, `BoardSync/`, `GitHistory/` and `TaskManager/` (outside `Agents/`, `Mcp/`, `Api/`) that blocks on unfinished work (`.Wait()`, `.Result` on a task, `.GetAwaiter().GetResult()`, `WaitOne`, `Thread.Join`, `Monitor.Wait`), uses a named mutex, a semaphore wait, a file watcher, a process, a thread, DPAPI, the registry or a native call. For each: file and line, what it is, whether the web edition reaches it, and the proposed fix (skip in browser, make asynchronous, leave). Do not count `string.Join`, a property called `Result`, or `Task.Run` without a wait. | sonnet | A table saved as `DevResources/plans/web-edition-blocking-sites-2026-12-11.md`, with a count per project. |
| S5 | In the S1 build, make one signed `GET` and one conditional `PUT` to an R2 bucket through the real `S3Storage`, with the CORS rule of section 4 on the bucket. Then remove the rule and record exactly what the browser and the code report. | sonnet | The report shows both calls succeeding, and the error text without the rule. Needs a test bucket and keys from the owner. |
| S6 | Reviewer: read S1 to S5, decide go or no-go, size stage C from the S4 table, and correct this plan where the spike proved it wrong. | opus | A decision note on #wi228 and this file updated. |

### Stage A: split host and UI (desktop only, no behaviour change)

| ID | Task | Model | Done when |
|---|---|---|---|
| A1 | Create `TaskManager.Ui/TaskManager.Ui.csproj` (Razor class library, `RootNamespace` `TaskManager`, references to the seven module projects, the packages Markdig, Radzen.Blazor, Microsoft.Data.Sqlite and the SQLite bundle). Move with `git mv`: `_Imports.razor` (copy; the host keeps its own), `Components/` except `Chat/` and `Pages/Chat/`, `AppState/` except `ChatIndex.cs` and `IndexDb.Chats.cs`, `BackgroundJobs/`, and `Helpers/` except `AppUpdates.cs`, `UpdateHelper.cs`, `UiWatchdog.cs`, `WebViewHealth.cs`, `WindowFrame.cs`, `RunMarker.cs`, `Failures.cs`, `AgentGuide.cs`. `TaskManager` references `TaskManager.Ui`. Add both to `RepoTaskManager.slnx`. Do not fix compile errors caused by agent references; list them for A2. | haiku | The files are moved, the solution file lists the project, and the report lists every compile error with file and line. |
| A2 | Make it compile. For each file in section 4's list that now sits in `TaskManager.Ui`, cut its tie to agent code with the smallest of these: (a) a type or delegate moved into `TaskManager.Ui/Web/` (for example `AgentStatus`); (b) a component slot: a `UiSlots` singleton holding the component types the host supplies (chat pane, chat page, chat settings page, chat overlay), rendered with `<DynamicComponent>` and skipped when null; (c) a small interface in `TaskManager.Ui/Web/` that the desktop host implements. `ChatIndex.cs` and `IndexDb.Chats.cs` stay in the host as a partial of the same class if that compiles across projects; if it does not, the chat tables move behind an interface the index calls when present. The host's `Program.cs` fills the slots. | sonnet | `TaskManager.Ui` has no project or package reference to Photino, ModelContextProtocol or anything under `Agents/`, `Mcp/`, `Api/`. `grep -rE "Photino|TaskManager\.(Agents|Mcp|Api)" TaskManager.Ui` finds nothing outside comments. The solution builds with no new warnings. |
| A3 | Point the tests at the new layout: `TaskManager.Tests` references `TaskManager.Ui`; fix `InternalsVisibleTo`, namespaces and file paths the tests use. Publish profile `dist` still produces the exe and `wwwroot`. | haiku | `dotnet test TaskManager.Tests` passes with the same total as before the stage (491 on 2026-12-11, or the then-current number). `dotnet publish TaskManager -p:PublishProfile=dist -p:UpdateDist=false -o <scratch>` produces the exe and `wwwroot`. |
| A4 | Reviewer: full suite, publish to a scratch folder, start that exe with its own `RTM_HOME`, `RTM_SETTINGS` and `RTM_PORT`, open this repository, and check the board, an item page, a note, Settings and the agent panel. | opus | Suite green; the five screens work; `board_log` on #wi228 with the totals line. |

### Stage B: the web build of the host

Depends on A. B1 first; B2 to B4 can then run side by side (they touch different files).

| ID | Task | Model | Done when |
|---|---|---|---|
| B1 | Make `TaskManager.csproj` build two ways, using the project file proven in S1. Under `Web=true`: browser target, `obj-web/` and `bin-web/`, `DefineConstants` gets `WEB`, the desktop packages are dropped (Photino.Blazor, ModelContextProtocol, ModelContextProtocol.AspNetCore, System.Security.Cryptography.ProtectedData, Microsoft.Win32.SystemEvents, Microsoft.Diagnostics.Runtime), `Program.cs`, `Agents/`, `Mcp/`, `Api/`, the chat components and the desktop helpers are removed from compilation, `app.manifest` and the icon are not applied, and `wwwroot/index.web.html` is published as `index.html`. Add `Program.Web.cs` (compiled only under `WEB`): sets `RTM_HOME=/rtm` and `RTM_SETTINGS=/rtm/settings.json`, starts `AppLog` on the browser console, registers the shared services of section 4 and `AppMode { Web = true }`, mounts `App`. Add `index.web.html`: as `index.html`, with `blazor.webassembly.js`, no `chat.js`/`chat.css`, and the content rules of section 4. | sonnet | `dotnet publish TaskManager -p:Web=true -o <scratch>` produces a folder a static file server can serve. Opening it shows the empty app shell (side strip and an empty board) with no error in the browser console. The desktop build and the whole suite are unaffected. |
| B2 | Add `AppMode.Web` (`OperatingSystem.IsBrowser()` by default). Hide in the web edition: the agent panel and its menu entries, git history panels and linked commits, "open in editor", "open folder", "open in a new window", the update section of Settings, the agents section of Settings, the logs-folder and settings-folder choices. Hiding means the control is not rendered, not that it is disabled. One bUnit test per hidden area with `AppMode.Web = true`. | sonnet | The new tests pass. With `Web = false` every existing test still passes. The report lists each control hidden, with file and line. |
| B3 | Guard the code a browser cannot run, in the library projects, with `OperatingSystem.IsBrowser()`: no named mutex in `FolderLock` and `IdAllocator` (the lock is a no-op there); no `FileSystemWatcher` in `OpenSpecStoreModule` (the existing 5-second verify in `Workspace.StartVerifying` stays as the only check); `GitCache` and `GitHistory` answer "not a git repository" without starting a process; `OpenSpecCli` answers "could not run" without starting a process; `Verification` skips its process step. One unit test per guard that passes a "browser" switch (a static `Func<bool>` the test can set), because the tests do not run in a browser. | sonnet | The new tests pass and prove no process, mutex or watcher is created under the switch. Whole suite green. |
| B4 | Create `TaskManager.Web.Tests` (xunit, Microsoft.Playwright, category `Web`): a fixture that publishes the web build once to a temp folder, serves it on a free port with a minimal static server that sets the `.wasm` content type, opens Chromium, and fails any test on a browser console error. First test: the shell loads. Document in the README how to install the browsers and how to run the category. | sonnet | `dotnet test TaskManager.Web.Tests` passes locally. `dotnet test TaskManager.Tests` does not run these tests and is not slowed by them. |
| B5 | Reviewer: suites, then by hand in Chrome and Firefox: the shell loads, nothing desktop-only is visible. | opus | Both suites green; `board_log` with totals. |

### Stage C: single-thread fixes

Depends on S4 and A. One task per group of the S4 table; the groups below are the expected ones and S6 adjusts them. The tasks touch different projects, so they can run side by side.

| ID | Task | Model | Done when |
|---|---|---|---|
| C1 | `OpenSpecStore`, `WorkItems`, `Notes`, `Features`, `LinkedTestRuns`: fix every site S4 marks "reached by the web edition" as S4 proposes. | sonnet | Every such row in the S4 table is ticked with the file and line of the fix. Whole suite green. |
| C2 | `TaskManager.Ui/AppState` (`Workspace`, `ItemsCache`, `NotesCache`, `BoardWriter`, `IndexDb`, `WriterLock`, `SettingsStore`, `UiService`): the same. Long scans yield to the page at least every 50 ms of work so it stays responsive. | sonnet | As C1. A test that a scan of 500 generated items yields at least once. |
| C3 | `TaskManager.Ui/Components`: the same for the components S4 lists. | sonnet | As C1. |
| C4 | `BoardSync` and `BackgroundJobs/BoardSyncService.cs`: the same. In `S3Storage`, use `HttpClientHandler` when `OperatingSystem.IsBrowser()`. | sonnet | As C1. The existing sync tests pass unchanged. |
| C5 | Web check: in `TaskManager.Web.Tests`, a test that loads a generated project of 200 items into `/work/` through a test-only page hook, opens the board, opens an item, edits its title, and searches for it. | sonnet | The test passes with no console error. |
| C6 | Reviewer. | opus | Both suites green; every S4 row is ticked or marked "not reached"; `board_log`. |

### Stage D: SQLite index in the browser

Depends on B1 and S2.

| ID | Task | Model | Done when |
|---|---|---|---|
| D1 | In `IndexDb`, choose the journal mode S2 proved when `OperatingSystem.IsBrowser()`; keep WAL elsewhere. If S2 showed a second read-only connection does not work in the browser, readers share the writer's connection there. The index file lives under `/rtm/index/`. | sonnet | A unit test for the mode choice under the browser switch. The C5 web test still passes, and its search step returns the edited title. Whole suite green. |
| D2 | Make CI and the README able to build it: `dotnet workload install wasm-tools` documented and added to the workflows that build the web edition. | haiku | A clean clone builds the web edition following the README only. |
| D3 | Reviewer. | opus | Both suites green; `board_log`. |

### Stage E: open folder, new project, save as

Depends on B and C.

| ID | Task | Model | Done when |
|---|---|---|---|
| E1 | Define `IProjectFiles` in `TaskManager.Ui/Web/`: `Task<string?> OpenFolderAsync()`, `Task<string?> NewProjectAsync(string name)`, `Task<(bool Success, string Message)> SaveAsAsync(string root)`, `Task<(bool Success, string Message)> SaveAsync(string root)` (to the folder picked before, when there is one), `bool HasUnsavedChanges(string root)`, `event Action Changed`. The desktop host registers none. Components show "Open folder", "New project", "Save" and "Save as" only when the service exists. | sonnet | bUnit tests: the four controls render with a fake `IProjectFiles` and do not render without one. |
| E2 | `wwwroot/js/web-files.js` and `TaskManager/Web/BrowserProjectFiles.cs`. Open: `showDirectoryPicker({mode:'readwrite'})` where it exists, else a hidden `<input type="file" webkitdirectory>`. The picked folder may be the `openspec/` folder or its parent. Copy every file under `openspec/` into `/work/<folder name>/openspec/`, then return `/work/<folder name>`. Refuse with a clear message when there is no `openspec/` folder. Skip nothing silently: report files that could not be read. | sonnet | Web test: set the input to a sample project folder, the board shows its items. Web test: a folder without `openspec/` shows the message. |
| E3 | Save as and Save. Chromium: write every file of `/work/<name>/openspec/` into the picked folder, delete files there that no longer exist in the working copy, only inside `openspec/`, and remember the folder handle for Save during this visit. Other browsers: build a zip with `System.IO.Compression.ZipArchive` and download `<name>-openspec.zip`. `HasUnsavedChanges` compares the working copy with what was last opened or saved, by file hash. Warn on closing the tab when it is true. | sonnet | Web test: open, edit a title, save as zip, unzip in the test, and the item's file holds the new title and every other file is byte-identical. Web test: the close warning is armed after an edit and disarmed after a save. |
| E4 | New project: create `/work/<name>/openspec/` with what the desktop app creates for a new repository. First find how the desktop does it (search for where `openspec/` is created). If it uses the OpenSpec CLI, write the same files in C# and add a test that the result passes `OpenSpecStoreApi.Open` and holds the same file list as the CLI's output recorded in the test. | sonnet | Unit test as described. Web test: new project, add an item, save as zip, and the zip opens in the desktop app's reader (`OpenSpecStoreApi.Open` in the test). |
| E5 | Reviewer, including by hand in Chrome: open a real folder, edit, Save, and check the files on disk; then open the saved folder in a desktop build. In Firefox: open and save as zip. | opus | Both suites green; the hand checks described; `board_log`. |

### Stage F: Completed on the web, archived on the desktop

Depends on B3. Changes desktop behaviour, so it needs a delta spec on #wi228.

| ID | Task | Model | Done when |
|---|---|---|---|
| F1 | In `WorkItems/Commands.cs`, moving an item to Completed in the browser writes the status and its event and does not archive. On the desktop, when a project is opened and after each sync, every item whose status is Completed but whose folder is still under `openspec/changes/` is archived through the existing path, one at a time; a failure is logged and the item is left for the next pass. Write the delta spec with `board_update` (find the capability with `board_features`). | sonnet | Unit tests: under the browser switch, Completed leaves the folder in place with the status written; on the desktop, opening a project that holds such an item archives it; a failing archive leaves it and does not stop the others. `board_validate` 228 is clean. |
| F2 | Reviewer. | opus | Whole suite green, including the `OpenSpecCli` category; `board_log`. |

### Stage G: drafts

Depends on E.

| ID | Task | Model | Done when |
|---|---|---|---|
| G1 | `wwwroot/js/web-drafts.js` and `TaskManager/Web/DraftStore.cs`: copy `/work/` and `/rtm/settings.json` to IndexedDB (database `rtm-drafts`, one record per file path, holding bytes and a hash) at most once every 2 seconds after a change, and before the page hides. On start, restore them before the app reads anything. Ask the browser to keep the storage (`navigator.storage.persist()`). Never store a connection string or a key: the store takes an allow-list of folders, and a test proves a secret held in memory does not reach it. Not stored: the SQLite index, the logs. | sonnet | Web test: open a project, edit, reload the page, and the edit is there without opening anything. Web test: the IndexedDB content holds no key after a connection string was pasted. |
| G2 | A "Close project" action that removes a project's draft, and a list of drafts on the start page with their last-changed time. | haiku | Web test: close a project, reload, and it is gone from the list. |
| G3 | Reviewer. | opus | Both suites green; `board_log`. |

### Stage J: sync and sharing

Depends on C4 and G. J1 changes the desktop too.

| ID | Task | Model | Done when |
|---|---|---|---|
| J1 | Connection string, both editions. `StorageLink.Format(provider, values)` and `StorageLink.Parse(text)` in `TaskManager.Ui/AppState/`, format as decision 20, with a clear error for anything malformed. In `BoardStorageSection.razor`: a "Copy connection string" button (with one sentence saying it opens the whole bucket to whoever has it) and a "Paste connection string" box that fills the existing fields. | sonnet | Unit tests: round trip, each malformed case. bUnit test: paste fills the five fields. |
| J2 | In-memory keys. `BoardStorageSettings` gets a mode, chosen when `OperatingSystem.IsBrowser()`, in which the values marked `OnThisComputer` are kept in a dictionary and never written to a file, and DPAPI is not called. The address values stay where they are. | sonnet | Unit test under the browser switch: after setting keys, no file under the data folder contains them, and `ComputerValue` returns them until the object is dropped. |
| J3 | Web start page: a "Connect to shared project" box that takes a connection string, creates `/work/<prefix or bucket>/`, connects the storage with `BoardStorageSettings`, and runs the first sync, so a project opens with no folder on disk. The Folder provider is not offered in the browser. When the storage answers with a blocked request, show the CORS rule of section 4 with the page's own address filled in, not the raw error. After a reload the project opens from its draft with sync paused and a "Paste the connection string to resume sync" bar. | sonnet | Web test against a local S3-compatible server started by the fixture: paste, the board fills, edit, and the object store receives the change. Web test: reload shows the bar and sync resumes after pasting. Web test with CORS off: the rule text is shown. |
| J4 | Two-edition check: the desktop sync engine (in a test, as `KeepingChatsTests.Connected` does it) and the web edition on the same storage each see the other's edit to one item's title, and an edit made on both sides merges as the desktop's own tests expect. | sonnet | The web test passes. |
| J5 | Reviewer, including by hand: a real R2 bucket with the CORS rule, the web edition in Chrome and a desktop build on the same project. | opus | Suites green; the hand check; `board_log`. Needs the owner's test bucket. |

### Stage H: install button

Depends on B2.

| ID | Task | Model | Done when |
|---|---|---|---|
| H1 | In Settings, web edition only: "Install the desktop app", a link to `https://github.com/<AppUpdates.Repository>/releases/latest/download/RepoTaskManager-win-x64.zip`, with the repository name taken from the existing constant (move the constant to `TaskManager.Ui` if needed). On a system that is not Windows the text reads "The desktop app is for Windows" and the link stays. | haiku | bUnit tests: shown with `Web = true`, absent with `Web = false`, the address built from the constant. |

### Stage I: hosting

Depends on B1 and D2.

| ID | Task | Model | Done when |
|---|---|---|---|
| I1 | `.github/workflows/pages.yml`: on push to `main` and on manual run; checkout with full history; .NET 10; `dotnet workload install wasm-tools`; `dotnet publish TaskManager -c Release -p:Web=true -o site`; rewrite `<base href="/">` to `/<repository name>/` in `site/wwwroot/index.html`; copy `index.html` to `404.html`; add `.nojekyll`; upload and deploy with the official Pages actions. A second job builds the web edition on pull requests without deploying. | sonnet | The workflow passes `actionlint`, and the publish, rewrite and copy steps run locally in PowerShell and produce a folder that serves correctly from a sub-path with a local static server. |
| I2 | Reviewer: after the owner enables Pages for the repository and pushes, open the public address in Chrome and Firefox, open a sample folder, and reload a deep link. | opus | The hand check; `board_log`. Needs the owner (Pages must be turned on, and the push). |

## 8. Order

```
S1 → S2, S3, S5 (side by side)      S4 (any time)      → S6 go / no-go
A1 → A2 → A3 → A4
B1 → B2, B3, B4 (side by side) → B5
C1, C2, C3, C4 (side by side) → C5 → C6        D1 → D2 → D3 (side by side with C)
E1 → E2 → E3, E4 → E5          F1 → F2 and H1 (side by side with E)
G1 → G2 → G3
J1, J2 (side by side) → J3 → J4 → J5
I1 → I2 (I1 any time after D2)
```

## 9. What the owner has to provide

- A test R2 bucket and keys for S5 and J5.
- GitHub Pages turned on for the repository, and the push, for I2.
- A word on the defaults in section 3 (decisions 15 to 22) if any should be different.

## 10. Risks

- **Threading** is the largest unknown. S4 sizes it; until then stage C is an estimate.
- **SQLite version match:** the package has .NET 8 and 9 browser builds and the app is on .NET 10. S2 proves it or not.
- **One project file for two build SDKs** may not hold. S1 proves it; if it fails, work stops and the owner decides.
- **Two builds forever:** every later feature must compile for both. The pull-request job in I1 catches a break.
- **Browser support:** saving straight to a folder works in Chromium only; others get a zip.
- **Sync depends on the bucket's CORS rule.** Without it nothing works; J3 turns the error into instructions.
- **A connection string opens the whole bucket,** not one project. Accepted for the beta group (decision 11).
- **Completed items look open** to other OpenSpec tools until a desktop app archives them.
- **Draft size:** large attachments would make the draft slow. G1 stores `openspec/` only; attachments outside it are not in the web edition.

## 11. Not in this plan

- The "report bug" form and its relay server: #wi18, which waits for this item.
- Per-project encryption, keys limited to one prefix, key vaults: deferred to the public rollout (decision 11).
- Hosting the app server-side for many users: ruled out, the app is built for one user per process.
- Attachments, test results and plans that live outside `openspec/`: not shown in the web edition.
