## ADDED Requirements

### Requirement: Promote a feed entry to a work item
The menu of a bug or subtask entry in the worklog SHALL offer "Promote to a work item", which SHALL create a Backlog work item the way New work item does, tick the subtask (resolve the bug) in the old item, keep the note where it is, and record a `note-promoted` event in the old item's feed and a `made-from-note` event in the new one. A plain note or a decision SHALL not offer it.

#### Scenario: Promote a subtask
- **WHEN** the user opens the menu of the subtask entry "still to do" (#n7 of #wi123, in feature billing) and picks Promote to a work item
- **THEN** a Backlog item titled "still to do" exists in billing with the user as contributor, its description holds the note's text followed by "from #wi123 #n7", the subtask is ticked in #wi123, #wi123's feed shows "promoted subtask #n7 to #wi130" (the item a link) and the new item's "made from #n7 of #wi123"

#### Scenario: Promote a bug
- **WHEN** the user promotes the open bug "it breaks" of #wi123
- **THEN** the new item is titled "it breaks" and labelled bug, and the bug in #wi123 is resolved

#### Scenario: Title from the text
- **WHEN** the promoted entry's title is still the default (New note, Bug)
- **THEN** the first line of its text is the new item's title

### Requirement: Move a note to another work item
The menu of a note, decision or bug entry that is not a subtask's SHALL offer "Move to another work item…": a picker of the other open work items (number, title, status) with a search box at its top. Picking one SHALL move the note into that item under the same number, together with the files copied for it, and SHALL record a `note-moved` event in the old item's feed and a `note-moved-in` event in the new one. A note made a subtask SHALL not offer the move.

#### Scenario: Search and move
- **WHEN** the user opens the menu of note #n12 in #wi123, picks Move to another work item…, types "other" and picks #wi130 "Other home"
- **THEN** #n12 is in #wi130's feed with its text, its attachment is under wi130/n12/ of the attachments folder and named so in the note, it is no longer in #wi123's feed, #wi123's feed shows "moved #n12 to #wi130" and #wi130's "moved here #n12 from #wi123"

#### Scenario: The picker's keys and search
- **WHEN** the picker opens
- **THEN** the search box has the focus, typing filters the list by number, title and status as you type ("wi130" leaves #wi130 alone), Down goes into the list, Up/Down move, Enter picks and Esc closes

#### Scenario: What is offered
- **WHEN** the picker opens on a note of #wi123
- **THEN** #wi123 itself and archived items are not listed