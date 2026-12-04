# Tasks

## 1. Tasks

- [x] 1.1 Find the selection code (BoardPage: CardClick, list RowRender, calendar PickFrom, ToggleSelect) <!-- agent: Claude wi253 -->
- [x] 1.2 Tests first: SelectingARangeWithShiftTests (board same column, rows, no rows, list, calendar) <!-- agent: Claude wi253 -->
- [x] 1.3 One range rule: BoardModel.Range over the view's orders (BoardModel.CardOrders, list grid view, RoadmapModel.DateOrder) <!-- agent: Claude wi253 -->
- [x] 1.4 Wire Ctrl (toggle + anchor) and Shift (range) into board cards, list rows and calendar bars <!-- agent: Claude wi253 -->
- [x] 1.5 Full suite green, delta spec general-ux <!-- agent: Claude wi253 -->
- [x] 1.6 Found by the build (4 Dec): the hint overlay's Shift-pick in app.js sends a Shift+click, which now selects a range - it must send a Ctrl+click (add one item) <!-- agent: Claude -->
- [x] 1.7 Found by 1.6 (4 Dec): the hint overlay's Shift-pick now sends Ctrl+click everywhere, so handlers that open on Shift-click (worklog day and entry menus, the side menu's day toggle, Menu's ShiftClick) no longer open from a hint pick - the pick must send Ctrl+click on board/list cards only and keep the target's own gesture elsewhere <!-- agent: Claude -->
- [x] 1.8 n997: the selection bar shows only while two or more items are selected (BoardPage.razor), test first <!-- agent: Claude wi253c -->
