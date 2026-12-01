# Outline of headings in the side menu (#wi243)

Owner, 2026-12-01: "md viewer (when reading plans or notes or task description include headings) should include outline in the menu".

## Why

A long plan, note or description is read by scrolling. The side menu already holds the page's own tools (the Worklog block with its Days list); a list of the headings belongs there: see the shape of the text, jump to a part.

## Design

![where the outline comes from and what it does](markdown-outline.excalidraw.svg)

Read it from the green box: the page's markdown goes through one pure function, the result is handed to the window's `UiService` for the pane the page sits in, and the expanded side menu draws it. A click goes back to the page as a scroll; scrolling marks the heading in view.

- **Reading.** `MarkdownOutline.Of(text)` (TaskManager/Helpers/MarkdownOutline.cs) parses with `Ui.Pipeline`, the pipeline that renders the page, and returns `OutlineEntry(Level, Text, Id)` for h1 to h4. The id is the one Markdig's AutoIdentifiers (GitHub style) puts on the rendered heading, so the two cannot differ. A `#` line inside a code block is not a heading.
- **Ids in the page.** `Ui.Pipeline` now has `UseAutoIdentifiers(GitHub)`: every heading of every rendered markdown has an id. Duplicates get `-1`, `-2`.
- **Handing over.** `UiService.SetOutline(owner, pane, entries)` / `ClearOutline(owner)` / `Outline` follow the Worklog's pattern: per pane, the menu shows the active pane's. `Outline` is empty with fewer than two headings. Pages: `DocPage` (plans and documents), `NotePage` (also while typing, on the 250 ms preview pause), `Worklog` (the work item's description).
- **Showing.** `SideNav` draws an Outline block (`nav-view nav-outline`, heading `nav-h`, plain `nav-out` rows) only when expanded and the active pane's page has an outline: never on the board, list, calendar or analytics, never on the icon rail. Rows are indented by level relative to the shallowest heading present.
- **Jump.** The text sits in an element marked `data-outline`. `rtm.jumpToHeading(pane, id)` (wwwroot/js/app.js) finds the heading inside that pane (`section.pane[data-pane]` when split) and scrolls it into view.
- **In view.** `rtm.watchOutline(pane)`: an IntersectionObserver on the headings (top fifth of the window) recomputes the heading at or above a line near the top and sets `is-cur` on its row (accent colour, bold, no box). A MutationObserver re-observes when the text is drawn again. `SideNav.OnAfterRenderAsync` starts and stops it when the list or pane changes.

## Test plan

Class `ReadingWithAnOutlineTests` (written first, red against stubs):

1. The outline lists a markdown text's headings with their level and id.
2. Heading ids in the rendered page match the outline's.
3. A note with headings shows an Outline section in the side menu (rows, ids, indent; none when collapsed to the rail).
4. A text with fewer than two headings shows no outline.

Existing classes of the changed files, run again: `AddingEntriesFromTheCollapsedMenuTests` (SideNav), `UsingThePagesTests` (note and document pages), `UsingTheWorklogTests` (description), `SecurityOfConnectedStorageTests` (markdown). The full suite is the merge agent's job.

Real app (hidden desktop, CDP): a document with headings, light and dark; a click scrolls; scrolling moves the mark; split window scrolls the right pane.

## Not in this change

Headings of notes and decisions inside the worklog feed; h5 and h6; an outline on the icon rail; a collapsed or searchable outline.
