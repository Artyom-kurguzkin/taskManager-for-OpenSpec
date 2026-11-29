# Resize panels by dragging or Alt+[ / Alt+] (#wi239)

Status: done 2026-11-30 — staged; ResizingPanelsTests + SplittingPanesTests + UsingThePagesTests 105 passed; checked in the real app (#wi239 In Review)

## Why

Owner, 2026-11-30: the side menu, the right panel and the split panes have fixed sizes; resize them by dragging or with Alt+[ and Alt+], and the same for panels added later.

## What the industry does

- WAI-ARIA Window Splitter pattern: a focusable `role="separator"` with `aria-valuenow/min/max`, arrow keys move it, Enter/double-click restores. https://www.w3.org/WAI/ARIA/apg/patterns/windowsplitter/
- VS Code: sashes between views and editor groups; drag to resize, double-click to reset, keyboard "increase/decrease view size" commands. https://code.visualstudio.com/docs/getstarted/userinterface
- Windows Terminal: Alt+Shift+arrow resizes the focused pane. https://learn.microsoft.com/windows/terminal/panes
- CSS `grid-template-columns` with custom properties lets a drag change one variable per border, no layout code in C#.

## Design

![Every border between panels is a splitter; drag it or use Alt+[ / Alt+] on the focused panel](resize-panels.excalidraw.svg)

1. One splitter (JS `rtm.splitters`, a thin `role="separator"` strip, `col-resize` cursor) on each border: side menu | main, pane | pane, main | right panel. Pointer capture while dragging; the two neighbours trade the width.
2. Widths are CSS custom properties: `--menu-w` on `nav.side.expanded` (default 240px), `--right-w` on the right panel (280px), and pane fractions on `main.panes` (`grid-template-columns` built from them).
3. Limits: menu 180–480px, right panel 200–600px, a pane at least 320px.
4. Alt+] grows the panel holding focus by 32px, Alt+[ shrinks it; focus in the side menu = menu, in the right panel = right panel, in a pane = that pane (its right neighbour pays, the left one for the last pane); with one pane, main growing means the menu shrinks. On the splitter itself the arrow keys move it (WAI-ARIA).
5. Double-click a splitter: both neighbours back to their default.
6. Saved: `MenuWidth` and `RightPanelWidth` in the app settings, written when a drag ends or a key resize settles; pane widths are not saved (panes are not).
7. The collapsed menu (icon rail) is not resizable; the splitter appears only when it is expanded. Narrow-window layout (menu as top bar) has no splitters.

## Test plan

- Unit: `ResizingPanelsTests` (new): "Menu and right panel widths survive a settings round trip", "A saved width outside the limits is brought inside them". Plus `SplittingPanesTests` (pane markup touched).
- Real app over CDP, hidden desktop, 1920 wide with two panes and the right panel open: drag each of the three splitters, Alt+] / Alt+[ in menu, pane and right panel, double-click reset, restart keeps the menu width; light and dark screenshots.
- No full suite.
