# Zoom an individual pane or menu (#wi264)

Status: implemented 2026-12-08 on branch wi264a (chunks A, B, C), checked in the running app; waiting for the owner's review. No title-bar target: #wi266 removes the window bar (decision #n1103).

## Why

Owner, 2026-12-05: "zoom should not affect the whole, but the currently focused window/pane. if my mouse is hovered over the header or some button or other elements within the side menus - then zoom should affect menus, but not panes." Note #n1034 mentions how Zed zooms individual UI elements.

Today Ctrl +/- and Ctrl+0 use WebView2's built-in page zoom, which scales the whole window. Ctrl+wheel is already blocked (`app.js`, #n1022). Panes, menus and the title bar are elements of one page, not frames, so the built-in zoom cannot scale just one of them.

## What others do

- Zed: separate font sizes for the buffer (`buffer_font_size`, zoomed with Ctrl +/-) and the UI (`ui_font_size`). Zoom applies to the editor, not the chrome. https://zed.dev/docs/configuring-zed
- VS Code: `window.zoomLevel` is whole-window only. Editor font zoom (`editor.mouseWheelZoom`) is a separate setting, and terminal font size is separate again.
- Browsers: zoom is per site or per tab, never per element.

Nobody zooms per region by hover. That makes this our own design, so it has to stay simple and predictable.

## Design

1. **Zoom targets:** each pane (`section.pane`), the side menu, the right menu, and the title bar together with the pane tabs. Each target has its own zoom level, from 50% to 200% in the browser's steps (50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200).
2. **Which target:** the one under the mouse. When the mouse is outside the window (keyboard only), the tracked pane (the yellow dot) is zoomed. Splitters and gaps belong to no target, so nothing happens.
3. **Keys:** Ctrl+= / Ctrl++ zooms in, Ctrl+- zooms out, Ctrl+0 resets. They are added to the existing shortcut map in `app.js` (`zoom-in`, `zoom-out`, `zoom-reset`), so they can be rebound like the others, and the browser's own zoom is blocked with `preventDefault`. Ctrl+wheel stays the calendar's resolution and is otherwise blocked as now.
4. **How it scales:** CSS `zoom` on the target element. Chromium reflows the content inside it (text wraps, scrollbars fit), unlike `transform: scale`. The target's size on screen stays the same: a zoomed pane keeps its width, and only its content gets bigger or smaller. Zooming a menu makes it wider or taller, and the panes get what is left.
5. **Feedback:** a short toast, "Pane 2: 125%" or "Side menu: 90%", using the existing `.toasts`.
6. **Saved:** pane zoom is a field on `Pane` (`Zoom`, null meaning 100%), saved with the layout like `Width`. Split copies it. The three menu levels are saved per machine with the other window settings. A new window starts at 100% everywhere.
7. **Popups:** anything positioned to the window rather than to the pane (`.menu-pop`, `.dialog`, `.palette`, `.toasts`, `.actionbar`) is not inside a target and stays at 100%. If an owner check finds a popup that should follow its pane (a card's menu, for example), it gets the opener's zoom set on it when it opens. That is decided case by case, not up front.
8. **Scope:** the built-in zoom stays at 100%. If the window was left at another zoom, it is reset once at startup so the two kinds of zoom never stack.

## Risks

- **Pointer math:** with CSS `zoom`, `getBoundingClientRect` and `clientX` are in window pixels, but `offsetWidth`, `scrollLeft` and sizes held in CSS custom properties are in the zoomed element's own pixels. These places mix the two and must be checked at 50%, 100% and 200%:
  - roadmap bar drag and Ctrl+wheel scale (`_rmDrag`, `rmScrollTo`, `data-pd`)
  - pane splitters and `_paneWidths` (the splitter sits between targets, but the widths it reads are inside them)
  - list sticky-header and scroll-to-row code (`app.js` ~519, ~1186)
  - FLIP card animation (`app.js` ~877)
  - board card drag-and-drop drop targets
  - the menu-pop anchor (`app.js` ~136)

  The fix where needed: divide window-pixel deltas by the target's zoom, read from `getComputedStyle(el).zoom` or a `data-zoom` attribute, through one helper, `_zoomOf(el)`.
- **Fixed layouts:** `vw`/`vh` and fixed pixel sizes inside a pane do not follow the zoom the same way. Check the item page, the chat input height (`_inputNow`) and the calendar.

## Chunks

| # | Chunk | Owns | Check |
|---|---|---|---|
| A | Keys and targets | `app.js`: shortcut map entries, hover-target lookup, `zoom` style on the target, toast, startup reset of the built-in zoom | Black box in the real app: hover each region, press Ctrl +/-/0, and only that region scales |
| B | Saving | `Pane.Zoom`, layout save/load, Split copies it; menu levels in per-machine settings; a .NET call to set it from JS | Unit tests: `Pane` zoom saved and restored, Split copies it, clamped to 50–200% |
| C | Pointer math | `_zoomOf(el)` and the call sites listed under Risks | Real app at 50%, 100% and 200%: roadmap drag and wheel-scale, card drag, splitters, list scroll, menus anchor to their buttons |

A comes first. B and C can run in parallel after it: B touches .NET and the layout save, C touches only the `app.js` call sites that A does not.

## Verification

In the real app with two panes (board and roadmap), light and dark:
- Hover pane 1 and press Ctrl+= twice: only pane 1 reaches 125%, and pane 2 and the menus are unchanged.
- Hover the side menu and press Ctrl+-: only the menu shrinks, and the panes fill the freed width.
- With the mouse outside the window, Ctrl+0 resets the tracked pane.
- Restart: every level is restored.
- Roadmap bar drag and card drag land in the right place at 50% and 200%.
