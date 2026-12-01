# Hide the field the view already groups or colours by (#wi240)

Status: done 2026-11-30 — staged; touched classes 312 passed; checked in the real app (#wi240 In Review)

## Why

Owner, 2026-11-30: when grouping, sub-grouping or colouring by a category (feature, status, label, contributor, and more later), don't show that field again on every item: not the list column, not on board cards (expanded too), maybe not in the calendar.

## What the industry does

- Linear: grouping by a property hides that property from the rows ("Display properties" leave out the grouped one). https://linear.app/docs/display-options
- GitHub Projects board: the field used for columns is not repeated on the cards. https://docs.github.com/en/issues/planning-and-tracking-with-projects/customizing-views-in-your-project/customizing-the-board-layout

## Design

![Before: the status column repeats what the row colour says; after: the column is gone](hide-repeated-fields.excalidraw.svg)

1. `BoardModel.ArrangedFields(BoardOptions o, string view)`: the field names the view arranges by: board columns and rows (board), list group and subgroup (list), calendar grouping (calendar), and the colour field (all three). "none" and field-less values are skipped. Keyed by field name, so a field added later works without new code.
2. List: the grid leaves out the columns of those fields (the column picker's own hidden columns stay as they are).
3. Board: cards, compact and expanded, leave out those fields' chips.
4. Calendar: bars and their labels leave out those fields, where shown.
5. Not touched: analytics, the work item page, the examine panel.

## Test plan

- Unit: `HidingRepeatedFieldsTests` (new): "The fields a view arranges by are its columns, rows, groups and colour" · "None and empty settings arrange by nothing" · "A list coloured by status has no status column" · "A card on a board with status columns shows no status". Plus the existing classes of the files touched (named in the agent's report).
- Real app over CDP, hidden desktop: list coloured by status and grouped by feature; board columns status, rows feature, expanded cards; calendar; light and dark.
- No full suite.
