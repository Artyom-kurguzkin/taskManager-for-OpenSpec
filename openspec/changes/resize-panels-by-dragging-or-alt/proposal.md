# Proposal

## Why

Owner, 2026-11-30: the side menu, the right panel and the split panes have fixed sizes. They should be resizable by dragging their borders with the mouse, or from the keyboard with Alt+[ and Alt+], and any panel added later should get the same.

## What Changes

- A splitter on each border between panels: side menu | panes, pane | pane, panes | right panel. Drag to resize; double-click puts the default size back.
- Alt+] grows the panel that holds focus by 32px, Alt+[ shrinks it (the neighbour gives or takes the space).
- Limits: menu 180-480px when expanded, right panel 200-600px, a pane at least 320px.
- Menu and right panel widths are saved in the settings; pane widths last while the panes do.
- One splitter piece used by every border, so later panels get it too.
