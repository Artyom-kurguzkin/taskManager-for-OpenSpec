# Proposal

## Why

Owner, 2026-11-30: Alt+\ in a window under 1400px opened panes that were never drawn (only the active one is built below that width), until "Four tabs is the most." appeared with still one pane in sight. Panes that exist but cannot be seen, with no sign of them, are a bug.

## What Changes

- The window shows as many panes side by side as fit (about 480px each), not a fixed 1400px cut-off.
- Alt+\ refuses with a toast when no further pane fits ("Too narrow for another pane: widen the window"), instead of adding one out of sight.
- Panes that do not fit after the window shrinks show as a tab strip above the panes; a click on a tab brings that pane in.
- The cap's toast says panes, not tabs: "Four panes is the most."
