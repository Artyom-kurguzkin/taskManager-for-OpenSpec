# Tasks

## 1. Tasks

- [x] 1.1 Collapsed rail shows an Add entry icon with the same entries as the expanded menu <!-- agent: Claude -->
- [x] 1.2 Collapsed + centred and sized like the other rail icons (#n899) <!-- agent: Claude -->
- [x] 1.3 Collapsed rail stays in the layout: auto-hide removed <!-- agent: Claude -->
- [x] 1.4 smarter work details #n963
- [x] 1.5 work item browser #n967
- [x] 1.6 (1.5) Days and Outline on the item page fold like Organise/Filters/Hidden, folded until opened, saved in OpenMenuSections (one MenuSectionHead for every fold) <!-- agent: Claude wi215 -->
- [x] 1.7 (1.4) Examined item leaves out fields the view arranges or filters by (BoardModel.ArrangedFields with filters) <!-- agent: Claude wi215 -->
- [x] 1.8 (1.4) 14-day feed sparkline replaces the open subtasks count in the examine panel <!-- agent: Claude wi215 -->
- [x] 1.9 Found by 1.5 (4 Dec): the Days section now starts collapsed and takes its 'Description' jump button with it - the jump button must stay reachable when Days is folded; and five older linked tests come from classes no longer in the test project - unlink them (board_validate warns) <!-- agent: Claude -->
- [x] 1.10 create new feed item with shortcut #n984
- [x] 1.11 scroll through tabls with ctrl+tab #n985
- [x] 1.12 by default, show only my (user who is useing the app) entries in the feed #n986
- [x] 1.13 remove shift click #n987
- [x] 1.14 Owner (4 Dec): a just-created work item focuses its title (good); pressing Tab from that title must go straight into description editing (edit mode open, caret in the description) - only right after creation, not for existing items <!-- agent: Claude -->
- [ ] 1.15 Verify in the running app (4 Dec): Ctrl+Tab / Ctrl+Shift+Tab reach the page under WebView2 and cycle the item page's and Settings' tabs; Ctrl+N on the board and on an item; Tab from a new item's title opens the description editor; double-click edits a note <!-- agent: Claude -->
- [x] 1.16 ?
- [x] 1.17 Double-click on a feed entry opens its menu (Edit, make it a subtask/bug/decision), not the editor #n993 <!-- agent: Claude wi215d -->
- [x] 1.18 Add entry > Subtask works like Note: new entry at the top of the feed, green, with a description, promoted to a subtask on save #n995 <!-- agent: Claude wi215d -->
- [x] 1.19 Description and Days as the feed outline below Add entry, divided by a dotted line #n996 <!-- agent: Claude wi215d -->
- [x] 1.20 test subtask #n1002
- [x] 1.21 also the filter indicators should be colored consistently with how corresponding types are colred within the feed #n1004
- [x] 1.22 A note promoted to a subtask (Add entry > Subtask, or Make it a subtask) shows in the feed green, with the Subtask tag, like any subtask entry #n1003 <!-- agent: Claude wi215e -->
- [x] 1.23 Flake: "Ctrl+Tab's tab groups" (EditingTheFeedByDoubleClickTests) failed under load with UnknownEventHandlerIdException: read the page's DOM on the renderer's thread only <!-- agent: Claude flake2 -->
- [x] 1.24 the Worklog styling does not match the rest of the app. Solid coloring only! some of the pills have borders that are of different colors - like on the second piucture the border of the pill is grey fo #n1011
- [x] 1.25 make the tickboxes bigger - it is hard to mark them as complete #n1012
- [x] 1.26 distinguish btween completed and still pending bugs and subtasks within the feed. for example, use empty square for pending ones and ticked ones for ones that are makred as completed #n1013
- [x] 1.27 if i dont write title when creating subtask - it fills it as a note - this is not correct #n1014
- [x] 1.28 when an item is marked as completed, update its due date to mark when it was completed on the calendar #n1015
- [x] 1.29 looks like feed post author has a whole separate collumn wasting a lot of real estate space on the screen. it should share space with note header, but that's it. this empty space i highlighted is a bu #n1020
- [x] 1.30 when editing a work item feed post, description, i should be able to remove attached pictures - can't do it in feed posts currently #n1023
- [x] 1.31 its ok to replicate content and header if they are the same, but in UI i dont need double infomration -> only show the content #n1024
- [x] 1.32 I should be able to promote bugs and subtasks into separate work items from within the feed view (add the option to the double-click menu. #n1032
- [x] 1.33 Feed filter with only Bugs/Subtasks chosen must not show their related events; events show only when Events is also chosen #n1025 <!-- agent: Claude dec5 -->
- [x] 1.34 Subtasks panel (Linked tasks) shows bugs resolved in the feed as unticked; the box must follow the bug's resolved state #n1026 <!-- agent: Claude dec5 -->
- [x] 1.35 Add ore feed types: #n1052
- [x] 1.36 same treatment as subtasks - dont write new note in the heading like that #n1060
