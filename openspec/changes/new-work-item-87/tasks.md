# Tasks

## 1. Tasks

- [x] 1.1 all menu's should have triggarable labels like the menu too #n1153
- [x] 1.2 MenuKeys: keys avoid digits; a digit only where letters alone cannot tell entries apart (Opus 5 / Opus 5.5) <!-- agent: Claude integrator -->
- [x] 1.3 Side menu entries (SideNav, SideNavOptions, section heads) end with their key [ay], from MenuKeys over the entry texts <!-- agent: Claude wi284 builder -->
- [x] 1.4 app.js: typing a key presses the entry outside editable fields and popups; an entry in a non-active pane activates it first <!-- agent: Claude wi284 builder -->
- [x] 1.5 Setting Menu letter labels (default on) shows or hides the labels and keys; the F keyboard hints setting, shortcut and code are removed <!-- agent: Claude wi284 builder -->
- [x] 1.6 Tests, delta specs and the whole suite green <!-- agent: Claude wi284 builder -->
- [x] 1.7 Digits as a last resort: MenuKeys works the keys out with letters, and again with digits only when letters leave an entry keyless; model-list tests restored (every model gets a key) <!-- agent: Claude integrator -->
- [x] 1.8 Stable side-menu keys: MenuKeyBook works keys out over every side-menu entry text (MenuKeyBook.Texts), so folding a section or opening the right menu never changes another key <!-- agent: Claude integrator -->
- [x] 1.9 Side menu field labels: key after the colon, label column widened so keys are not clipped; section-head keys in lowercase <!-- agent: Claude integrator -->
- [x] 1.10 this is unreadable #n1160
- [x] 1.11 still not all menus have letter shortcut #n1161
- [x] 1.12 Red fills (New work item, Add entry, the error bar, the window's close button, the chat strip's marks) carry black text through --alert-fill and --on-alert: var(--on-fill); the key inherits its control's colour <!-- agent: Claude wi284 builder2 -->
- [x] 1.13 Keys on every control of the side menus: Details fields, worklog kind pills, Show all days, the settings outline, the chat's event types, find and Start chat, the examine panel's link; one fixed list per page (MenuKeyBook.KeysOf) <!-- agent: Claude wi284 builder2 -->
