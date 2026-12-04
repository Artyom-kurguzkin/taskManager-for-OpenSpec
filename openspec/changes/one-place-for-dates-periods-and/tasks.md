# Tasks

## 1. 1. Text

- [x] 1.1 every date/period/time format through Ui.cs <!-- agent: Claude -->
- [x] 1.2 one clock: TimeProvider everywhere in the host <!-- agent: Claude -->
- [x] 1.3 one set of colour maps <!-- agent: Claude -->
- [x] 1.4 Bug (owner, 4 Dec): the side menu's period filter (overdue / today / this week / this month / no due date) tests the due date only, so an item with no due date, or started this week and due later, vanishes under 'this week'. Rule: show the items whose timeframe (started..due; open end when a side is missing, created when neither is set) INTERSECTS the selected period. BoardModel.InPeriod. <!-- agent: Claude -->
