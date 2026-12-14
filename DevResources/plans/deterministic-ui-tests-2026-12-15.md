# Deterministic UI tests (2026-12-15)

Goal: no flaky tests, no real waiting. Flakes come from real threads and real time in tests.

1. **One background seam.** Pages run reads with raw `_ = Task.Run(...)`: RepoPage.ReadOnPool/ReadOnPoolOnce, ExaminePanel.Read, ItemDetails.ReadSummary, NotePage, SideNavOptions, ChatList, BoardPage, SettingsPage, UiService.Busy. Route them through one `Ui.BackgroundOf(services)` (a registered `Func<Action, Task>`, default `Task.Run`, like the caches' `Background`). The bUnit test setup registers an inline runner, so the read is done before the test looks.
2. **Clock everywhere.** Real `Task.Delay`s in UI/agent paths use the `TimeProvider` (`Task.Delay(span, time)`): ChatSession/ChatSession.Adopt 10 s waits, UiService.Busy 50 ms, ChatBottomBar CloseDelay, ChatIndex/ItemsCache search debounce, IndexDb checkpoint. Tests use a fake clock and advance it.
3. **Fake agent signals.** Tests wait on the turn's end task, never on a timeout (RunningTheAgentInASandboxTests "A turn running when the owner starts a new chat is cancelled…", KeepingChats "-32002").
4. **Remove the band-aids.** `Fakes/StaleHandlers.cs` Poll/RetryAsync go; plain bUnit `WaitForAssertion`/`WaitForElement`, elements found again after each render.
5. **Check fast.** Each formerly flaky class 20× with `--filter`, then the full suite once.
