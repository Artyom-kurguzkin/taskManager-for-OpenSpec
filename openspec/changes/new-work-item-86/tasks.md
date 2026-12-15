# Tasks

## 1. Tasks

- [x] 1.1 Confirmed the path: Worklog.razor SaveAsSubtask called NotesApi.Delete for a Subtask draft with no title or text, ignoring attachments; Conversions.SaveAsSubtask did the same. A draft that holds an attachment now stays as a plain note (image kept) <!-- agent: Claude wi272-283 builder -->
- [x] 1.2 A discarded untouched draft (default title, nothing in it) leaves no row in the feed: Feed.Worklog hides note-deleted events whose title is still the default; the tombstone stays in the log for the sync <!-- agent: Claude wi272-283 builder -->
- [x] 1.3 No UI control deletes a note: the only callers left are the chat's Undo of Turn into note and the internal rollbacks <!-- agent: Claude wi272-283 builder -->
