# Split panes are never hidden (#wi238)

Status: done 2026-11-30 — staged; SplittingPanesTests + UsingThePagesTests 103 passed; checked in the real app at 1280, 1920 and 1100 wide (#wi238 In Review)

## Why

Owner, 2026-11-30: Alt+\ in a window under 1400px added panes that were never drawn (only the active pane is built below that width), until "Four tabs is the most." came up with one pane in sight.

## What the industry does

- VS Code: editor groups always draw side by side and shrink; a group never disappears while it exists. https://code.visualstudio.com/docs/getstarted/userinterface#_side-by-side-editing
- JetBrains: split editors stay visible; when tabs do not fit they go to a dropdown list rather than vanishing. https://www.jetbrains.com/help/idea/using-code-editor.html#split_screen

## Design

![Now: panes hidden without a sign; after: shown if they fit, listed as tabs if not, split refused if none fits](split-panes-never-hidden.excalidraw.svg)

1. `fit` = how many panes of 480px fit beside the side menu, at least 1; the script reports it on resize (replaces the 1399px narrow flag for panes; the right panel keeps its own rule).
2. Shown panes: `fit` of them, a run that holds the active pane.
3. Alt+\ when `All.Count >= fit`: no pane is added; toast "Too narrow for another pane: widen the window." At 4: "Four panes is the most."
4. When some panes are out of sight, a tab strip above the panes lists all of them (number and page), the active one marked; a click activates that pane, which brings it in.

## Test plan

- Unit (bUnit): `SplittingPanesTests` (new facts: split refused when fit is reached, shown run holds the active pane, tab strip lists hidden panes and a click shows one) and `UsingThePagesTests` (the narrow-window fact rewritten for fit).
- Real app, hidden desktop: 1280 wide (fit 2) and 1920 wide (fit 3), Alt+\ three times; light and dark screenshots.
- No full suite.
