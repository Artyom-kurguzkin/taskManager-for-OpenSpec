# Hide the window bar (#wi266)

Status: chunks A and B done on branch wi266a 2026-12-08 (Claude wi266a), tested and checked in the running app; waiting for the supervisor to merge. Decision taken (#n1102): option A, a grip beside the window buttons.

## Why

Owner, 2026-12-08: the 32px window bar (icon, "Repo tasks", the hint slot, minimise / maximise / close) "looks like a waste of space". The app should use that space. Hints should move to a footer that can be turned off in settings (on for new users). The window buttons should appear only when the mouse is over the area where they normally sit.

![The bar today](../../local/task-tracking/wi266/pasted-20261208-122058.png)

## What's there today (#wi255 1.18–1.21)

- `MainLayout.razor`: `header.win-bar` holds the icon, title, `.win-hint`, `.win-buttons` and the top resize strips (`.win-edge`). The layout leaves room for it with `--bar-h: 32px` (`#app`, `nav.side`, `aside.right-panel`).
- `app.js`:
  - a press on the bar becomes a native caption drag (`WindowFrame.Drag`, HTCAPTION, so snap and drag-to-restore work), and a double-click maximises or restores;
  - the hint listener (~line 1352) writes the hovered or focused control's `data-hint` into `.win-hint`;
  - `place()` reports the three buttons' rectangles to .NET (`WindowButtonsPlaced`).
- `WindowFrame.cs`: an input sink, an invisible child window above the web view, covers exactly the three buttons and answers the system's hit test, so HTMAXBUTTON brings up the snap-layouts flyout. The page never sees the mouse there. The sink reports hover and press back (`ButtonLit` → `rtm.windowButton`).

## What others do

- Browsers in fullscreen or kiosk mode, and macOS fullscreen apps: the bar slides in when the pointer reaches the top edge.
- VS Code / Windows Terminal, "compact" title bar: content sits next to the window buttons, and empty bar space stays draggable.
- Zed: the title bar is part of the app's own toolbar, and window buttons share the row with app controls.

## Design

1. **No bar:** `header.win-bar` and its icon, title and hint go. `--bar-h` becomes 0, so the side menu, panes and right menu start at the top of the window. The window's title still shows in the taskbar and Alt-Tab, as now.
2. **Window buttons on hover:** the three buttons stay where they are (the top-right corner, 3 × 46 × 32 px), drawn as a floating strip (`.win-buttons`, `position: fixed`) and invisible until hovered.
   - The input sink keeps covering that rectangle. Because the sink always takes the mouse there, the corner is reserved: the page must keep it free. The top of the right menu, or of the last pane when the right menu is hidden, gets right padding equal to the strip's width (a CSS variable, `--win-btn-w`).
   - Showing: the sink already reports hover (`ButtonLit`). Hover over any of the three shows the strip (opacity 0 → 1, with no delay so the press is never on a hidden button). Leaving hides it after about 300 ms.
   - Snap layouts on maximise keep working unchanged.
   - Not maximised: the top resize strips (`.win-edge`) move out of the bar into a thin fixed strip at the top of the window, as now.
3. **Hints footer:** a one-line footer (`footer.hint-bar`, `--t-xs`, muted) at the bottom of the window across its full width. The existing hint listener writes into it instead of `.win-hint`. No other change to how hints work.
4. **Setting:** "Show hints" (`ShowHints`, default **true**) in the Settings page, saved with the other per-machine UI settings. Off: no footer, and the space goes to the app.
5. **Browser mode** (no native window, `Window` is null): there is no bar and no buttons today, so only the hints footer applies.

## Decision: moving the window (taken, #n1102: A)

Today the whole bar is the drag area. Options:

- **A. Grip in the hover zone (recommended):** when the buttons appear, a grip (about 60 px, `⋮⋮`) appears to their left. Pressing it starts the same native drag, and double-clicking it maximises or restores. It is discovered together with the buttons, and nothing else changes.
- **B. Empty space at the top of the side menu and pane headers** is draggable, like VS Code's compact title bar. It is the most natural for regular users, but every header has to mark what is empty space, and new controls can take it away.
- **C. Alt+drag anywhere.** It is invisible to anyone who doesn't know it, so it only works as an extra on top of A or B.

Win+arrow keys and taskbar snapping keep working whatever is chosen.

## Chunks

| # | Chunk | Owns | Check |
|---|---|---|---|
| A | Bar removal and hints footer | `MainLayout.razor` (bar markup out, footer in), `app.css` (`--bar-h: 0`, `.hint-bar`, the reserved corner), the hint listener's target in `app.js`, the `ShowHints` setting and its Settings page row | Unit test: `ShowHints` defaults to true and is saved. Real app: no bar, footer shows hints, setting off removes the footer |
| B | Hover window buttons and drag grip | `.win-buttons` as a floating strip, show and hide from `rtm.windowButton`, the grip (option A) calling `Window.Drag()`, `.win-edge` strip moved | Real app, maximised and not: hover the corner and the buttons appear; minimise, maximise and close work; the snap flyout still shows; dragging the grip moves and snaps the window; top-edge resize works |

A first, then B, which needs A's reserved corner. Both edit `MainLayout.razor` and `app.css`, so run them one after the other, not in parallel.

## Risks

- **Reserved corner:** anything at the top right of the right menu or the last pane (a button, a pill) would sit under the sink and stop working. Check every page that can be in the last pane: board, list, calendar, roadmap, item, note, settings, chat.
- **Discoverability:** a new user sees no window buttons. The footer shows "Window buttons: top-right corner" once, the first time the app starts with the new layout.
- **Light and dark captions:** `--cap` and `--cap-ink` coloured the bar from the theme. The floating strip uses them as its background when shown, so close is still red on hover.

## Verification

In the real app, in light and dark, maximised and not:
- The board starts at the very top of the window.
- Hovering a control shows its hint in the footer; with "Show hints" off, there is no footer.
- The corner buttons appear on hover and work, and the snap flyout shows on maximise.
- The window can be dragged and snapped (via the chosen option), and resized from the top when not maximised.
- Nothing in any page is hidden under the reserved corner.

## Result (2026-12-08)

- `MainLayout.razor`: no `header.win-bar`; `.win-buttons` (grip + minimise / maximise / close) floats in the top-right corner, the `.win-edge` strips sit at the top while not maximised, `footer.hint-bar` while `ShowHints` is on. The first start without the bar sets `data-idle` on the footer ("Window buttons: top-right corner", CSS `:empty::before`) and saves `WindowButtonsShown`.
- `app.css`: `--foot-h` (22px while the footer is there, `:has`) replaces `--bar-h`; the strip is invisible until `.lit` (sink hover) or `:hover` (grip), hides 300 ms after leaving; the reserved corner is `--win-corner-w` (198px), applied to the right column's header rows (`.sheet > .head`, `.rm-h`), the end of the board (`.board` padding), the pane tabs and the right menu's top.
- `app.js`: the grip (not the bar) drags and double-clicks; `windowButton` toggles `.lit` and writes the hint to the footer; the hint listener writes to the footer.
- Settings: "Show hints" row (`#f-show-hints`), `AppSettings.ShowHints = true`, `WindowButtonsShown = false`.
- Tests: `HidingTheWindowBarTests` (6); the 4 bar tests of `ShowingHintsInTheWindowBarTests` were replaced.
- Known: a single cursor jump (SetCursorPos) from one window button to another can leave the strip hidden, because the input sink receives a late WM_NCMOUSELEAVE and resets; real mouse movement re-lights it on the next move. That is #wi255's sink, unchanged here.
- Not checked in the app: the right menu's reserved top (Ctrl+Shift+> could not be sent by the kit).
