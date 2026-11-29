# Hide empty categories in browser views by default (#wi237)

Status: done 2026-11-29 — staged; regression 1540 passed, 0 failed; checked in the real app (#wi237 In Review)

## Why

Owner, 2026-11-29: "in browser views, by default, when a category (feature, status, etc) has 0 items in it, hide it." Empty columns, rows and groups push the work out of view, more so with several projects open or a category filter (#wi236) on.

## What the industry does

- GitHub Projects board: "Hide empty groups" is an option of the view; empty columns stay by default only for the status field so cards can be dropped in. https://docs.github.com/en/issues/planning-and-tracking-with-projects/customizing-views-in-your-project/customizing-the-board-layout
- Linear board: "Show empty groups" display option, off by default. https://linear.app/docs/display-options

## Design

![Before: empty status columns drawn; after: only columns with items, unless "show empty" is on](hide-empty-categories.excalidraw.svg)

1. A column, swimlane row, list group or calendar group whose count of shown items is 0 is not drawn. Shown = after every filter.
2. `BoardOptions.ShowEmpty` (default false) and a "show empty" pill in the Organise section turn it off, so a card can be dragged into an empty status.
3. Empty categories are not added to the Hidden list: that list stays for columns hidden by hand.
4. Board with several projects: a column is empty when it is empty in every project shown; a project's own section follows the same rule for its rows.
5. Analytics charts are unchanged (a zero bar is data, not a group).

## Chunk

| # | Chunk | Owns | Check |
|---|---|---|---|
| C | Hide empty | `BoardModel.cs` (the sections/columns/rows builder and the list grouping, not `Visible`), `BoardOptions` field `ShowEmpty`, the Organise pill in `SideNavOptions.razor` (Organise section only), the roadmap grouping if it builds its own groups | Unit tests, new class `HidingEmptyCategoriesTests`; real app over CDP in board, list, calendar, light and dark |

## Verification

Hidden app on a demo board with empty statuses: board, list and calendar show no empty groups; "show empty" brings them back; dragging a card into an empty status works with it on.
