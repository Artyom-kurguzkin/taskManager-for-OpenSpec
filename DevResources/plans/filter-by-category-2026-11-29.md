# Filter by category across open projects (#wi236)

Status: done 2026-11-29 — staged; regression 1540 passed, 0 failed; checked in the real app (#wi236 In Review)

## Why

With several projects open in the browser, there is no way to show only the work items in one status (for example everything In Progress across all projects). The Filters section has contributor, period, commit and changed, but nothing for status, priority, label or feature.

Owner, 2026-11-29: add "filter by category:" to the Filters section; a menu offers status, priority, label, feature; once one or more are picked, their values appear as bubbles, like the feed's filter.

## What the industry does

- Linear: "Filter" opens a menu of fields; each chosen field becomes a chip whose values are picked; values within a field are OR, fields are AND. https://linear.app/docs/filters
- GitHub Projects: `status:"In Progress"` style filters, several values of one field OR, different fields AND, applied to every view of the project. https://docs.github.com/en/issues/planning-and-tracking-with-projects/customizing-views-in-your-project/filtering-projects
- Jira quick filters: one-click toggles above the board, combined with AND. https://support.atlassian.com/jira-software-cloud/docs/configure-quick-filters/
- This app's own feed filter (SideNav, Worklog block): kind pills; with all on, a click keeps only that one; then clicks add or remove; "all" brings everything back. The new pills reuse that exact behaviour and the `nav-pill` look.

## Design

![Pick a category from the menu, its values show as pills, the filter applies to every open project in every browser view](filter-by-category.excalidraw.svg)

1. **Where.** Filters section of the side menu, last row, after "changed": label `filter by category:` and a `+ add` button.
2. **Category menu.** `+ add` opens the app's Menu with: status, priority, label, feature. A category already shown has a tick; picking it again removes it. Several can be shown at once.
3. **Value pills.** Each shown category is a row: its name and a × that removes the row, then one pill per value, then "all" when not every value is on (the feed's `nav-feed-all`).
   - Values: status = the statuses of every open project merged by name (the same merged column list the board uses), in column order. Priority = high, lower. Label = the built-in labels plus any typed ones, plus "Unlabeled". Feature = the feature names of every open project, merged by name, plus "Unassigned".
   - Clicks follow the feed: with all values on, a click keeps only that value; then clicks toggle; the last value cannot be turned off; "all" turns every value back on (which is the same as no filter for that category).
4. **Rule.** Within a category an item passes when it has any picked value (OR). Across categories it must pass each (AND). The category filters combine with contributor, period, commit and changed (AND).
5. **Scope.** One filter for all open projects, because the options are already one set shared by every project the board shows. It applies to board, list, calendar and analytics. Analytics today counts only the active project; that stays as it is (not part of this item), but the filter applies to what it counts.
6. **Saved.** In `BoardOptions` as `Categories`: category to picked values, null or missing category = no filter. It is saved per view like the other filters, and saved arrangements carry it.
7. **Feedback.** The Filters heading's summary names it ("status: In Progress"); the board's empty states already say when filters hide everything. Hidden-column counts stay correct because counting goes through the same filter.
8. **Feature by name.** Feature paths differ between projects, so the filter stores names and an item passes when any of its features has a picked name.

## Edge cases

- A picked value that no longer exists (a status renamed or a label removed) is dropped from the pills; if a category is left with nothing picked it shows all.
- Projects added or removed: the value lists are rebuilt from the open projects; picks are kept by name.
- Grouping by the same field (status columns, filter status = In Progress): the other columns become empty and are drawn as they are with any filter today.
- Subtasks unit on the board: the filter applies to the work item, so its subtask cards follow it.
- Keyboard: the pills are buttons, reached with Tab, like the feed's.

## Chunks

| # | Chunk | Owns | Check |
|---|---|---|---|
| A | Filter model | `BoardModel.cs` (`Visible`, value lists by name across projects, summary text), `BoardOptions` field, `SettingsStore` (round trip) | Unit tests, new class `FilteringByCategoryTests`: "Status filter keeps only items in the picked statuses across projects" · "Two categories must both match" · "Values of one category match any" · "A feature filter matches by name across projects" · "Unlabeled and Unassigned match items without one" · "A category with every value picked filters nothing" · "Category filter survives a settings round trip" · "Filters summary names the category and its values" |
| B | Side menu | `SideNavOptions.razor` (row, Menu, pills, ×, all), `app.css` only if the feed's classes do not fit | Real app over CDP, two projects open: In Progress across both in board, list, calendar, analytics; light, dark and Ayu Mirage screenshots; UI only, no unit tests |

B depends on A's option shape; A's brief fixes it first (`IReadOnlyDictionary<string, IReadOnlyList<string>>? Categories`) so both run in parallel.

## Verification

Hidden app, two demo projects open with items in several statuses. Add status, keep In Progress: every view shows only In Progress items of both projects. Add priority, keep high: only high In Progress items. "all" on status brings the other statuses back. × removes the row. Restart: the filter is still there. Screenshots of each view in light, dark and Ayu Mirage.
