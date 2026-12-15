# Tasks

## 1. Tasks

- [x] 1.1 chat settings #n978
- [x] 1.2 promts filter #n979
- [x] 1.3 right menu #n980
- [x] 1.4 (1.1) bottom bar: Settings label at rest, attachments/model/mode slide up on hover (CSS transition) <!-- agent: Claude wi255 -->
- [x] 1.5 (1.1) stored chat: decisions looked up again when the notes index lands (FindingPromptsTests fix) <!-- agent: Claude wi255 -->
- [x] 1.6 (1.3) right menu: SideNav Right, sections drag between menus (MenuSectionHead draggable, drop on either nav), RightMenuSections in settings, hidden when empty <!-- agent: Claude wi255 -->
- [x] 1.7 (1.3) Description jump stays outside the Days fold (main's SideNav had lost it; FoldingMenuSectionsTests) <!-- agent: Claude wi255 -->
- [x] 1.8 (1.3) FindingPromptsTests: clicks found again after a stale-handler render (UnknownEventHandlerId under load) <!-- agent: Claude wi255 -->
- [x] 1.9 (1.2) panes: Panes.Open/Swap/Track/Restore/SetWidths, no four-pane cap; chat pane = address chat (ChatPage), items never open in a chat pane <!-- agent: Claude wi255 -->
- [x] 1.10 (1.2) command palette on Alt+\ (Browser view, Search not yet, Chat) opens a new pane beside the tracked one; Ctrl+Shift+> opens/tracks/closes the chat pane (right panel gone) <!-- agent: Claude wi255 -->
- [x] 1.11 (1.2) yellow dot on the tracked pane; Ctrl+Alt+Left/Right swap, Ctrl+Shift+Left/Right track (app.js) <!-- agent: Claude wi255 -->
- [x] 1.12 (1.2) ChatSessions: each chat pane its own ChatSession, cascaded to the chat components <!-- agent: Claude wi255 -->
- [x] 1.13 (1.2) prompts filter (ChatOverlay InMenu) as the Prompts section of the side menu for the tracked chat pane <!-- agent: Claude wi255 -->
- [x] 1.14 (1.2) pane layout (kinds, order, widths) saved in the user settings (PaneLayout) and restored at start <!-- agent: Claude wi255 -->
- [x] 1.15 Found by 1.2 (4 Dec): opening a new pane resets every pane to equal widths and widths are kept only for panes on screen - keep the existing panes' widths, the new pane takes its share from the tracked pane (or an equal slice), and remember widths of panes moved to the tab strip <!-- agent: Claude -->
- [x] 1.16 Owner's answers (4 Dec): Ctrl+Shift+> opens the RIGHT MENU panel (the side menu of 1.3), not a chat pane; a second window restores the same pane layout (keep); the chat Settings label opens Settings as a PAGE in a pane (pane = page), not a popover <!-- agent: Claude -->
- [x] 1.17 Bug (owner, 4 Dec): the Alt+\ palette opens without focus - it must open with the first option focused, Up/Down (and Tab) move the selection, Enter picks, Esc closes, disabled entries are skipped; the same keyboard rule for every popup menu in the app (rail Add entry, Details popover, menus from Menu) <!-- agent: Claude -->
- [x] 1.18 Owner (4 Dec): tooltips are clunky - remove them everywhere (title attributes and custom tooltips); instead the window manager bar (the app's custom title bar) shows the hovered control's hint text, one short line that fits; one mechanism for the whole app <!-- agent: Claude -->
- [x] 1.19 Flake (4 Dec): OpeningPanesTests PromptsFilterInTheLeftMenu failed once in a full run with bUnit UnknownEventHandlerId (a redraw between find and click), passed on reruns - find which redraw of the test's own workspace lands after the panel drew (the open's 300 ms write burst? the prompts section's Reread on Changed?) and make the open settle before the test acts, in the host not the test <!-- agent: Claude -->
- [x] 1.20 Owner (4 Dec, the circled bar in the screenshot is the Windows title bar): the hint must sit in the window manager bar itself - the window goes chromeless and the app draws its own title bar (drag region, title, minimise/maximise/close, double-click to maximise, snap/drag works) with the hint text in it; the 22 px in-page hint bar goes <!-- agent: Claude -->
- [x] 1.21 Title bar leftovers (4 Dec): the Windows 11 snap-layout flyout over the maximise button (WM_NCHITTEST must answer HTMAXBUTTON for that area, HTMINBUTTON/HTCLOSE likewise), Alt+Space opens the system menu, and the separate windows' bar are not checked in the running app <!-- agent: Claude -->
- [x] 1.22 focused pane owns the keys #n982: arrows move work items only from the board pane itself (app.js _keyPane), panes focusable <!-- agent: Claude wi255e -->
- [x] 1.23 Bubble menu on double-click only (plain click nothing; Enter/Space too), reliable on replies, events and tool calls; New chat from this seeds a new chat's message box #n988 #n990 <!-- agent: Claude wi255f -->
- [x] 1.24 Tool calls as code (title line tool: name + status, command and output in separate wrapped monospace blocks); every prompt and bubble shows its day and time (Fri 14:58) #n991 <!-- agent: Claude wi255f -->
- [x] 1.25 Prompts section gone from the side menu; a double-click on the chat's prompt strip opens the prompts filter over the chat pane (not redrawn by chat news) #n992 <!-- agent: Claude wi255f -->
- [x] 1.26 Delta spec integration-with-agents: the three requirements of n988-n992 ADDED (MODIFIED of #wi247's would not archive), the side-menu prompts requirement removed <!-- agent: Claude wi255f -->
- [x] 1.27 No ⋮ button; a click on the prompt strip opens the overlay with only the prompts list; filters, search and chats back to the side menu as their own sections #n1001 <!-- agent: Claude wi255g -->
- [x] 1.28 this looks clunky. here i see the same output being shown twice. Also dont do scrollable elements. instead have long elements be collapsible #n1008
- [x] 1.29 Bug n1009: the prompts browser lists the current chat's prompts as plain lines, a click jumps the chat there and closes it (Shift+click selects for the filter); the prompt strip sits at the pane's right edge #n1009 <!-- agent: Claude wi255h -->
- [x] 1.30 No bubbles #n1010: chat entries plain on the pane, straight dividers as the feed, kind by a solid coloured tag and left mark (prompt, reply, event, tool, plan, permission) <!-- agent: Claude wi255h -->
- [x] 1.31 Flake (4 Dec): SendingAndKeepingAnswersTests TrayByKeyboard, one ArrowRight landed on mode. The tray's keyboard order followed when each MenuItem was made; it is now the drawn order (MenuItem.Order), and the bar reads ConfigOptions once per render <!-- agent: Claude flake3 -->
- [x] 1.32 make the scroller part of the dot thing navigator. it should not stand out as it is now #n1018
- [ ] 1.33 plans should be readable #n1163
- [ ] 1.34 identify work items waiting for action #n1166
- [ ] 1.35 this didnt work at all #n1168
