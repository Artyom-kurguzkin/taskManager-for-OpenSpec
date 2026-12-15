// Theme switch, OS dark-mode watch, menu placement, and keyboard handling (Esc).
window.rtm = {
  // Same breakpoint as the work item page's one-column views in app.css (the description and the linked tasks stack).
  isNarrow() { return matchMedia("(max-width: 860px)").matches; },

  // theme: the setting, "system" or an id from js/theme.js's list; html[data-theme] gets the concrete id (unknown: light).
  setTheme(theme) {
    rtmTheme.apply(theme);
    try { localStorage.setItem("rtm.theme", theme); } catch (e) { }   // js/theme.js reads it before the next start's first frame
  },

  // #wi284: "Menu letter labels" is a setting. The side menu draws its labels only while it is on (MenuKey); the popup lists' own [key] suffix hides by this attribute (app.css).
  setMenuLabels(enabled) {
    document.documentElement.dataset.menuLabels = enabled ? "on" : "off";
    if (!enabled) _menuReset();
  },

  // #wi257 1.3: the shortcuts as set (action id -> chord, every action; MainLayout sends the map on start and on every change). The keydown handlers below match against it.
  setShortcuts(map) {
    _shortcuts = { ...map };
    _actions = {};
    for (const [action, chord] of Object.entries(_shortcuts)) _actions[chord] ??= action;   // two actions on one chord: the first (Settings' order) wins
  },

  // Scroll memory (#wi202): the page's own ScrollMemory asks where the view is scrolled to when the user leaves it, and puts it back there on return.
  scrollSpot() { const s = _scroller(); return s ? [s.scrollTop, s.scrollLeft] : [0, 0]; },
  restoreScroll(top, left) {
    let tries = 0, stop = false;   // the page may still be filling (a grid draws its rows after the first render): ask again until it is tall enough, unless the user scrolls meanwhile
    const halt = () => { stop = true; };
    for (const ev of ["wheel", "touchstart", "keydown", "mousedown"]) addEventListener(ev, halt, { once: true, capture: true, passive: true });
    const go = () => {
      if (stop) return;
      const s = _scroller(top, left);
      if (s) {
        const own = s.classList.contains("rm-scroll");   // the calendar keeps its own sideways spot, by day (rtm.rmWatch, #wi259)
        s.scrollTop = top; if (!own) s.scrollLeft = left;
        if (Math.abs(s.scrollTop - top) < 2 && (own || Math.abs(s.scrollLeft - left) < 2)) return;
      }
      if (++tries < 40) setTimeout(go, 50);
    };
    go();
  },

  // Returns whether the OS is in dark mode now, and tells .NET (MainLayout.SystemDarkChanged) when it changes.
  watchDark(dotnet) {
    const q = matchMedia("(prefers-color-scheme: dark)");
    q.addEventListener("change", (e) => dotnet.invokeMethodAsync("SystemDarkChanged", e.matches));
    return q.matches;
  },

  // Returns whether the window is under the 1399px breakpoint, and tells .NET (MainLayout.NarrowChanged) when that changes (UiService.NarrowWindow).
  watchNarrow(dotnet) {
    const q = matchMedia("(max-width: 1399px)");
    q.addEventListener("change", (e) => dotnet.invokeMethodAsync("NarrowChanged", e.matches));
    return q.matches;
  },

  // Returns how many 480px panes fit in the window beside the side menu (at least 1), and tells .NET (MainLayout.FitChanged) when that changes
  // (the window is resized, or the side menu opens or closes).
  watchFit(dotnet) {
    const fit = () => Math.max(1, Math.floor((innerWidth - (document.querySelector("nav.side")?.getBoundingClientRect().width ?? 0)) / 480));
    let last = fit();
    const check = () => { const n = fit(); if (n !== last) { last = n; dotnet.invokeMethodAsync("FitChanged", n); } };
    const ro = new ResizeObserver(check);
    ro.observe(document.documentElement);
    const nav = document.querySelector("nav.side");
    if (nav) ro.observe(nav);
    return last;
  },

  // The layout hands itself over once: the pane keys below call it (MainLayout.SplitPane / ClosePane / OpenWindow).
  watchPanes(dotnet) { _panes = dotnet; },

  // #wi255 1.20, #wi266: there is no window bar (WindowFrame removed the native caption). A left press on the grip left of the window buttons (.win-grip, MainLayout)
  // drags the window (MainLayout.WindowDrag: the native caption drag, so snap works); a second press within the double-click time and a few px maximises or restores
  // (WindowDoubleClicked); a press on a .win-edge resizes from the top (WindowResize). A resize of the page asks whether the window is maximised now (WindowResized),
  // and the buttons dim while the window has no focus, as a native caption does.
  watchWindowBar(dotnet) {
    let last = null;
    document.addEventListener("mousedown", (e) => {
      if (e.button !== 0) return;
      const edge = e.target.closest?.(".win-edge");
      if (!edge && !e.target.closest?.(".win-grip")) return;
      e.preventDefault();
      if (edge) { last = null; dotnet.invokeMethodAsync("WindowResize", edge.dataset.edge); return; }
      const now = performance.now();
      if (last && now - last.at < 500 && Math.abs(e.screenX - last.x) < 4 && Math.abs(e.screenY - last.y) < 4) { last = null; dotnet.invokeMethodAsync("WindowDoubleClicked"); return; }
      last = { at: now, x: e.screenX, y: e.screenY };
      dotnet.invokeMethodAsync("WindowDrag");
    });
    let pending = 0;
    addEventListener("resize", () => { clearTimeout(pending); pending = setTimeout(() => dotnet.invokeMethodAsync("WindowResized"), 80); });
    const focus = () => document.documentElement.classList.toggle("win-inactive", !document.hasFocus());
    addEventListener("focus", focus);
    addEventListener("blur", focus);
    focus();
    // #wi255 1.21: the window answers the system's hit test over the three window buttons (WindowFrame's input sink: HTMAXBUTTON brings the snap layouts), so it needs
    // their rectangles: reported on layout and resize (MainLayout.WindowButtonsPlaced, which skips an unchanged report).
    let placed = "";
    const place = () => {
      const buttons = [...document.querySelectorAll(".win-buttons .win-btn")];
      if (buttons.length !== 3) return;
      const boxes = buttons.map((b) => { const r = b.getBoundingClientRect(); return [r.left, r.top, r.width, r.height]; });
      const key = JSON.stringify([boxes, devicePixelRatio]);
      if (key === placed) return;
      placed = key;
      dotnet.invokeMethodAsync("WindowButtonsPlaced", boxes, devicePixelRatio);
    };
    addEventListener("resize", place);
    const strip = document.querySelector(".win-buttons");
    if (strip) new ResizeObserver(place).observe(strip);
    place();
  },

  // #wi255 1.21: the window reports the pointer over one of its buttons ("min", "max", "close"; "" none), pressed or not: the page never sees the mouse there, so it lights
  // the button (.hot, .down) and shows its hint in the hints footer, as hovering it would. #wi266: and it shows the floating strip (.lit) while one is hovered (app.css
  // hides it again a moment after the pointer leaves).
  windowButton(which, pressed) {
    document.querySelector(".win-buttons")?.classList.toggle("lit", which !== "");
    for (const b of document.querySelectorAll(".win-buttons .win-btn")) {
      const on = which !== "" && b.classList.contains("win-" + which);
      b.classList.toggle("hot", on);
      b.classList.toggle("down", on && pressed);
    }
    const slot = document.querySelector("footer.hint-bar");
    if (slot) slot.textContent = which === "" ? "" : document.querySelector(".win-buttons .win-" + which)?.getAttribute("data-hint") ?? "";
  },

  // The saved widths of the side menu and the right panel (px, or null = the default), put on at start (MainLayout) before the fit count measures the menu.
  setPanelWidths(menu, right) { _setWidth("menu", menu); _setWidth("right", right); },

  // #wi264: the side menu's and the right menu's zoom levels (percent, null = 100%), put on at start and after Ctrl +/- over a menu (MainLayout.Zoom). A pane's zoom is its own style.
  setZooms(menu, right) {
    const root = document.documentElement;
    for (const [name, z] of [["--zoom-menu", menu], ["--zoom-right", right]]) { if (z == null || z === 100) root.style.removeProperty(name); else root.style.setProperty(name, z / 100); }
  },

  // Puts a menu under its activator (flipping above / left when it would leave the window).
  // position: fixed, so scrolling containers such as the board can't clip it.
  place(anchor, pop) {
    if (!anchor || !pop) return;
    const put = () => {
      const r = anchor.getBoundingClientRect(), z = _zoomOf(pop);   // #wi264: a pop inside a zoomed pane: its left / top and sizes are in the pane's own px
      const w = pop.offsetWidth * z, h = pop.offsetHeight * z;
      let x = r.left, y = r.bottom + 6;
      if (x + w > innerWidth - 8) x = Math.max(8, r.right - w);
      if (y + h > innerHeight - 8) y = Math.max(8, r.top - h - 6);
      pop.style.left = `${x / z}px`;
      pop.style.top = `${y / z}px`;
    };
    put();
    pop._placeObserver?.disconnect();   // one per element, however often it is placed
    pop._placeObserver = new ResizeObserver(() => { if (pop.isConnected) put(); else pop._placeObserver.disconnect(); });
    pop._placeObserver.observe(pop);   // content that grows or shrinks after opening (a status line) is placed again, so the menu never leaves the window
    pop.classList.add("placed");   // the focus is MenuList's (rtm.focusFirst)
  },
};

// ── Panes: Alt+\ opens the command palette (a new browser view or chat beside the tracked pane, #wi255 1.2), Ctrl+W closes the tracked pane (the window itself never closes),
//    Alt+Win+\ opens a full window; Ctrl+Alt+Left / Right swaps the tracked pane with its neighbour, Ctrl+Shift+Left / Right tracks the neighbour (not in a text field, where it
//    selects words); Ctrl+Shift+< folds / opens the side menu, Ctrl+Shift+> shows / hides the right menu (#wi255 1.16);
//    Ctrl+N presses Add entry or New work item, Ctrl+(Shift+)Tab cycles the page's tabs (#wi215). They work in text fields too, so they are taken before anything else sees the key. ──
//    #wi257 1.3: the chords are a setting. Each action's default is below (kept in step with AppState/Shortcuts.cs; a test checks), rtm.setShortcuts replaces them with the
//    user's, and a keydown is turned into the same string (_chord: Ctrl, Alt, Shift, Win, then the physical key's name, so other layouts work) and looked up. ──
let _panes = null;
let _shortcuts = {
  "open-palette": "Alt+\\", "open-window": "Alt+Win+\\", "close-pane": "Ctrl+W",
  "swap-pane-left": "Ctrl+Alt+Left", "swap-pane-right": "Ctrl+Alt+Right", "track-pane-left": "Ctrl+Shift+Left", "track-pane-right": "Ctrl+Shift+Right",
  "toggle-menu": "Ctrl+Shift+,", "toggle-right-menu": "Ctrl+Shift+.", "new-entry": "Ctrl+N", "next-tab": "Ctrl+Tab", "previous-tab": "Ctrl+Shift+Tab",
  "grow-panel": "Alt+]", "shrink-panel": "Alt+[",
  "zoom-in": "Ctrl+=", "zoom-out": "Ctrl+-", "zoom-reset": "Ctrl+0",
};
let _actions = {};   // chord -> action id
rtm.setShortcuts(_shortcuts);
const _keyNames = { Comma: ",", Period: ".", Slash: "/", Backslash: "\\", BracketLeft: "[", BracketRight: "]", Semicolon: ";", Quote: "'", Backquote: "`", Minus: "-", Equal: "=" };
/** The chord a keydown makes (as AppState/Shortcuts.Chord), or null for a modifier alone. */
function _chord(e) {
  let k = e.code || "";
  if (!k || /^(Control|Shift|Alt|Meta)/.test(k)) return null;
  k = k.startsWith("Key") ? k.slice(3) : k.startsWith("Digit") ? k.slice(5) : k.startsWith("Arrow") ? k.slice(5) : (_keyNames[k] ?? k);
  return (e.ctrlKey ? "Ctrl+" : "") + (e.altKey ? "Alt+" : "") + (e.shiftKey ? "Shift+" : "") + (e.metaKey ? "Win+" : "") + k;
}
/** The action the key is bound to, or undefined; none while the Settings page's shortcut button takes the key as a new chord (data-capture-key). */
function _action(e) { if (e.target?.closest?.("[data-capture-key]")) return undefined; const c = _chord(e); return _actions[c] ?? _ZOOM_KEYS[c]; }
addEventListener("keydown", (e) => {
  if (!_panes) return;
  const action = _action(e);
  switch (action) {
    case "open-palette": e.preventDefault(); _panes.invokeMethodAsync("OpenPalette"); return;
    case "open-window": e.preventDefault(); _panes.invokeMethodAsync("OpenWindow"); return;
    case "close-pane": e.preventDefault(); _panes.invokeMethodAsync("ClosePane"); return;   // the web view would close the window
    case "swap-pane-left": case "swap-pane-right": e.preventDefault(); _panes.invokeMethodAsync("SwapPane", action.endsWith("left") ? -1 : 1); return;
    case "track-pane-left": case "track-pane-right":
      if (e.target?.closest?.("input, textarea, select, [contenteditable=''], [contenteditable='true']")) break;   // in a text field the (default) Ctrl+Shift+arrows select words
      e.preventDefault(); _panes.invokeMethodAsync("TrackPane", action.endsWith("left") ? -1 : 1); return;
    case "toggle-menu": e.preventDefault(); _panes.invokeMethodAsync("ToggleMenu"); return;
    case "toggle-right-menu": e.preventDefault(); _panes.invokeMethodAsync("ToggleRightMenu"); return;   // #wi255 1.16: the right menu, not a chat pane (those come from the palette)
    case "new-entry":
      e.preventDefault();   // #wi215: Ctrl+N presses the side menu's Add entry on a work item (its list opens focused, so the arrows pick), else New work item
      (document.querySelector("nav.side [data-ctrl-n=entry]") ?? document.querySelector("nav.side [data-ctrl-n=item]"))?.click();
      return;
    case "next-tab": case "previous-tab": {
      // #wi215: Ctrl+Tab / Ctrl+Shift+Tab pick the next / previous tab of the page in the focused pane (else the active one): its Seg marked data-ctrl-tab
      const pane = e.target?.closest?.("section.pane") ?? document.querySelector("main.panes > section.pane.active") ?? document;
      const radios = [...(pane.querySelector("[data-ctrl-tab]")?.querySelectorAll("input[type=radio]") ?? [])];
      if (!radios.length) return;
      e.preventDefault();
      const at = radios.findIndex(r => r.checked);
      radios[(at + (action === "previous-tab" ? -1 : 1) + radios.length) % radios.length].click();
      return;
    }
    case "grow-panel": case "shrink-panel": e.preventDefault(); _resizeFocused(action === "grow-panel" ? 1 : -1); return;   // 32px on the panel holding the focus (see Splitters below)
    case "zoom-in": case "zoom-out": case "zoom-reset": {
      e.preventDefault();   // never the web view's own zoom, which scales the whole window
      const target = _zoomTarget();
      if (target !== undefined) _panes.invokeMethodAsync("Zoom", target, action === "zoom-in" ? 1 : action === "zoom-out" ? -1 : 0);
      return;
    }
  }
  if (e.ctrlKey && !e.altKey && (/^(Equal|Minus|Digit0|NumpadAdd|NumpadSubtract|Numpad0)$/.test(e.code) || /^[=+\-0]$/.test(e.key))) e.preventDefault();   // #wi264: the web view's zoom keys stay blocked when the zoom actions are bound elsewhere
  if (e.key === "Enter" && !e.shiftKey && e.target?.matches?.("textarea.chat-input")) {
    e.preventDefault();   // Enter sends (ChatInput's handler still sees the key); Shift+Enter makes a newline
  } else if ((e.key === "Tab" || e.key === "ArrowUp" || e.key === "ArrowDown") && !e.shiftKey && e.target?.matches?.("textarea.chat-input[data-completing]")) {
    e.preventDefault();   // while the slash list is open these move in it and Tab completes (ChatInput)
  }
}, true);

// ── Zoom (#wi264): Ctrl +/- and Ctrl+0 zoom the region under the mouse, not the window: a pane, the side menu or the right menu (CSS zoom: the content scales and reflows).
//    The script finds the region and MainLayout.Zoom steps, saves and shows the level. Ctrl++ (Shift+=) and the number pad's keys work as well as the chords set. ──
const _ZOOM_KEYS = { "Ctrl+Shift+=": "zoom-in", "Ctrl+NumpadAdd": "zoom-in", "Ctrl+NumpadSubtract": "zoom-out", "Ctrl+Numpad0": "zoom-reset" };
let _mouse = null;   // the pointer's last place in the window; null once it left
addEventListener("pointermove", (e) => { _mouse = [e.clientX, e.clientY]; }, { capture: true, passive: true });
document.addEventListener("pointerout", (e) => { if (!e.relatedTarget) _mouse = null; }, true);
/** The region the zoom keys act on: "pane-N", "menu", "right"; null with the pointer outside the window (MainLayout: the tracked pane); undefined over no region (a splitter, the gaps). */
function _zoomTarget() {
  if (!_mouse) return null;
  const el = document.elementFromPoint?.(_mouse[0], _mouse[1]);
  if (!el) return null;
  const nav = el.closest("nav.side");
  if (nav) return nav.classList.contains("side-right") ? "right" : "menu";
  const pane = el.closest("main.panes > section.pane");
  if (pane) return "pane-" + pane.dataset.pane;
  if (el.closest("main") && !el.closest("main.panes")) return "pane-1";   // one pane: the main area
  return undefined;
}
/** #wi264: the CSS zoom an element is drawn at (its own and its ancestors'). getBoundingClientRect and clientX are in window px; offsetWidth, scrollLeft, a style's px are in the element's own, so window px / zoom. */
function _zoomOf(el) {
  if (!el || el.nodeType !== 1) return 1;
  if (typeof el.currentCSSZoom === "number") return el.currentCSSZoom || 1;
  let z = 1;
  for (let e = el; e && e.nodeType === 1; e = e.parentElement) z *= parseFloat(getComputedStyle(e).zoom) || 1;
  return z;
}

// ── Splitters (#wi239): one mechanism for every border between panels. The elements (data-split="menu" | "pane-1" | "pane-2" ... | "right") are drawn by MainLayout,
//    and "chat-input" by the chat's ChatInput (#wi247 C7): a horizontal one (aria-orientation="horizontal") above the message box, which moves on the vertical axis
//    (drag, Up / Down) and sets --chat-input-h; its height is saved per computer through ChatInput.InputHeightChanged.
//    role="separator" strips; a drag moves the border with pointer capture, a double click (or Enter) puts both neighbours back to their default, Left / Right move it 32px,
//    and Alt+[ / Alt+] resize the panel that holds the focus. The menu's and the right panel's widths are CSS variables on <html> (--menu-w, --right-w) and are saved
//    (MainLayout.PanelWidthsChanged) once a drag ends or the keys paused; the panes' columns are --cols on main.panes and are kept with the pane layout (MainLayout.PaneWidthsChanged). ──
const _LIMITS = { menu: [180, 480, 240], right: [200, 600, 280], "chat-input": [56, 480, 96] }, _PANE_MIN = 320, _STEP = 32;   // [min, max, default] in px
const _width = { menu: null, right: null, "chat-input": null };   // as set; null = the default
const _VARS = { menu: "--menu-w", right: "--right-w", "chat-input": "--chat-input-h" };
const _saved = (kind) => kind === "menu" || kind === "right" || kind === "chat-input";   // the borders whose place is kept
const _rows = (kind) => kind === "chat-input";   // a horizontal border: it moves up and down
let _saveTimer = 0, _chatInput = null, _paneTimer = 0;

function _setWidth(kind, w) {
  const [min, limit] = _LIMITS[kind], max = _rows(kind) ? Math.max(min, Math.min(limit, innerHeight * 0.6)) : limit;   // the message box never takes most of the window
  _width[kind] = w == null ? null : Math.round(Math.min(max, Math.max(min, w)));
  const root = document.documentElement, name = _VARS[kind];
  if (_width[kind] == null) root.style.removeProperty(name); else root.style.setProperty(name, _width[kind] + "px");
}
const _paneEls = () => [...document.querySelectorAll("main.panes > section.pane")];
const _paneWidths = () => _paneEls().map(p => p.getBoundingClientRect().width);
function _setPanes(ws) {
  const main = document.querySelector("main.panes");
  if (!main) return;
  if (!ws) main.style.removeProperty("--cols");
  else main.style.setProperty("--cols", ws.map(w => `minmax(${_PANE_MIN}px, ${w.toFixed(1)}fr)`).join(" "));   // fractions weighted by pixels: a window resize keeps the proportions
}
/** Moves the border after pane i (0-based) by delta px: pane i grows, pane i + 1 pays; neither goes under the minimum. */
function _movePane(i, delta, from) {
  const ws = [...(from ?? _paneWidths())];
  if (i < 0 || i + 1 >= ws.length) return;
  const d = Math.max(_PANE_MIN - ws[i], Math.min(ws[i + 1] - _PANE_MIN, delta));
  ws[i] += d; ws[i + 1] -= d;
  _setPanes(ws);
}
const _menuOpen = () => !!document.querySelector("nav.side.expanded") && !matchMedia("(max-width: 900px)").matches;   // the rail has one width, the top bar none
const _rightOpen = () => !!document.querySelector("aside.right-panel");
const _menuNow = () => _width.menu ?? _LIMITS.menu[2], _rightNow = () => _width.right ?? _LIMITS.right[2];
const _chatBox = () => document.querySelector("textarea.chat-input");
const _inputNow = () => (_chatBox()?.getBoundingClientRect().height ?? 0) / _zoomOf(_chatBox()) || (_width["chat-input"] ?? _LIMITS["chat-input"][2]);   // in the chat pane's own px (#wi264)
/** Moves the border of "menu" | "right" | "pane-N" by delta px to the right (from the start widths of a drag, else from what is now). */
function _moveSplit(kind, delta, start, el) {
  if (kind === "menu") _setWidth("menu", (start?.menu ?? _menuNow()) + delta / _zoomOf(document.querySelector("nav.side")));   // #wi264: --menu-w is in the (zoomed) menu's own px
  else if (kind === "right") _setWidth("right", (start?.right ?? _rightNow()) - delta);
  // delta is down. The chat pane's line is above its box (at the bottom of the pane): dragging up makes the box taller. The feed's Ask box hangs from the top, its line (data-grow="down") under it: dragging down makes it taller (#wi280)
  else if (kind === "chat-input") _setWidth("chat-input", (start?.input ?? _inputNow()) + (el?.dataset.grow === "down" ? 1 : -1) * delta / _zoomOf(_chatBox()));
  else _movePane(+kind.slice(5) - 1, delta, start?.panes);
  _syncSplitters();
}
function _saveSoon(now, kind) {
  clearTimeout(_saveTimer);
  const send = kind === "chat-input" ? () => _chatInput?.invokeMethodAsync("InputHeightChanged", _width["chat-input"]) : () => _panes?.invokeMethodAsync("PanelWidthsChanged", _width.menu, _width.right);
  if (now) send(); else _saveTimer = setTimeout(send, 400);
}
function _resetSplit(kind) {
  if (kind === "menu") _setWidth("menu", null);
  else if (kind === "right") _setWidth("right", null);
  else if (kind === "chat-input") _setWidth("chat-input", null);
  else _setPanes(null);
  _syncSplitters();
  if (_saved(kind)) _saveSoon(true, kind);
  else if (kind.startsWith("pane-")) _sendPanes(true);
}
/** The values a separator announces: where it is, and how far it can go (px of the panel on its left, or the panel's own width for the right one). */
function _splitValues(kind) {
  if (kind === "menu") return [_menuNow(), _LIMITS.menu[0], _LIMITS.menu[1]];
  if (kind === "right") return [_rightNow(), _LIMITS.right[0], _LIMITS.right[1]];
  if (kind === "chat-input") return [_inputNow(), _LIMITS["chat-input"][0], Math.min(_LIMITS["chat-input"][1], innerHeight * 0.6)];
  const i = +kind.slice(5) - 1, ws = _paneWidths();
  return [ws[i] ?? 0, _PANE_MIN, (ws[i] ?? 0) + (ws[i + 1] ?? 0) - _PANE_MIN];
}
function _syncSplitters() {
  for (const el of document.querySelectorAll("[data-split]")) {
    const [now, min, max] = _splitValues(el.dataset.split);
    el.setAttribute("aria-valuenow", Math.round(now)); el.setAttribute("aria-valuemin", Math.round(min)); el.setAttribute("aria-valuemax", Math.round(Math.max(min, max)));
  }
}
document.addEventListener("pointerover", (e) => { if (e.target.closest?.("[data-split]")) _syncSplitters(); }, true);
document.addEventListener("focusin", (e) => { if (e.target.closest?.("[data-split]")) _syncSplitters(); }, true);

let _splitDrag = null;
document.addEventListener("pointerdown", (e) => {
  const el = e.button === 0 && e.target.closest?.("[data-split]");
  if (!el) return;
  e.preventDefault();
  el.focus();
  el.setPointerCapture?.(e.pointerId);
  _splitDrag = { el, kind: el.dataset.split, pointer: e.pointerId, x: e.clientX, y: e.clientY, start: { menu: _menuNow(), right: _rightNow(), panes: _paneWidths(), input: _inputNow() } };
  el.classList.add("dragging");
  document.body.classList.add(_rows(_splitDrag.kind) ? "is-splitting-rows" : "is-splitting");
});
document.addEventListener("pointermove", (e) => {
  const d = _splitDrag;
  if (d && e.pointerId === d.pointer) _moveSplit(d.kind, _rows(d.kind) ? e.clientY - d.y : e.clientX - d.x, d.start, d.el);
});
function _endSplit(e) {
  const d = _splitDrag;
  if (!d || e.pointerId !== d.pointer) return;
  _splitDrag = null;
  d.el.classList.remove("dragging");
  document.body.classList.remove("is-splitting", "is-splitting-rows");
  if (_saved(d.kind)) _saveSoon(true, d.kind);
  else if (d.kind.startsWith("pane-")) _sendPanes();
}
/** The panes' widths after a drag (px, left to right; none: back to equal), kept with the layout in the user settings (MainLayout.PaneWidthsChanged, #wi255 1.2). */
function _sendPanes(reset) { _panes?.invokeMethodAsync("PaneWidthsChanged", reset ? null : _paneWidths()); }
document.addEventListener("pointerup", _endSplit);
document.addEventListener("pointercancel", _endSplit);
document.addEventListener("dblclick", (e) => { const el = e.target.closest?.("[data-split]"); if (el) _resetSplit(el.dataset.split); });
// On a focused separator the arrow keys move it (WAI-ARIA window splitter); taken before the board's own arrow handling below.
addEventListener("keydown", (e) => {
  const el = e.target.closest?.("[data-split]");
  if (!el || e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;
  if (e.key === "Enter") { e.preventDefault(); e.stopImmediatePropagation(); _resetSplit(el.dataset.split); }
  else if (_rows(el.dataset.split) ? (e.key === "ArrowUp" || e.key === "ArrowDown") : (e.key === "ArrowLeft" || e.key === "ArrowRight")) {
    e.preventDefault(); e.stopImmediatePropagation();
    _moveSplit(el.dataset.split, e.key === "ArrowLeft" || e.key === "ArrowUp" ? -_STEP : _STEP, undefined, el);
    if (_saved(el.dataset.split)) _saveSoon(false, el.dataset.split);
  }
}, true);

/** Alt+] (sign 1) grows the panel that holds the focus by 32px, Alt+[ (sign -1) shrinks it: the menu, the right panel, or a pane (its right neighbour pays; the last pane's left one).
 *  In a single pane (or plain main) the page growing means the menu giving way: the menu shrinks, and grows when the page shrinks. */
function _resizeFocused(sign) {
  const at = document.activeElement, panes = _paneEls();
  let kind = "main";
  if (at?.closest?.("nav.side")) kind = "menu";
  else if (at?.closest?.("aside.right-panel")) kind = "right";
  else if (panes.length > 1) {
    const i = panes.indexOf(at?.closest?.("section.pane") ?? document.querySelector("main.panes > section.pane.active"));
    if (i >= 0) kind = i;
  }
  if (kind === "menu") { if (!_menuOpen()) return; _setWidth("menu", _menuNow() + sign * _STEP); }
  else if (kind === "right") _setWidth("right", _rightNow() + sign * _STEP);
  else if (kind === "main") {
    if (_menuOpen()) _setWidth("menu", _menuNow() - sign * _STEP);
    else if (_rightOpen()) _setWidth("right", _rightNow() - sign * _STEP);
    else return;
  } else if (kind + 1 < panes.length) _movePane(kind, sign * _STEP);
  else _movePane(kind - 1, -sign * _STEP);
  if (typeof kind === "number") { clearTimeout(_paneTimer); _paneTimer = setTimeout(() => _sendPanes(), 400); }
  _syncSplitters();
  _saveSoon();
}

document.addEventListener("keydown", (e) => {
  // A menu's arrow keys are MenuList's (#wi255 1.17, rtm.focusFirst below).
  const pop = document.querySelector(".menu-pop");
  if (e.key !== "Escape") return;
  if (pop) { document.querySelector(".menu-backdrop")?.click(); return; }                     // close the open menu
  if (e.target.closest?.(".menu-list")) return;                                               // the palette, the chat's tray: their MenuList takes Esc
  const cancel = document.querySelector(".dialog .dialog-cancel");
  if (cancel) { cancel.click(); return; }                                                      // cancel the open dialog
  if (e.target.closest?.("[data-own-esc]")) return;                                            // the field cancels itself (subtask editor)
  if (e.target.closest?.("input, textarea, [contenteditable]")) { e.target.blur(); return; }  // Esc first leaves the field
  // the tracked pane's own way back (#wi259 n1007, MainLayout.BackPane); the browser history only when the pane has nowhere to go (a chat, a separate window)
  const back = () => { if (location.pathname !== "/") history.back(); };
  if (_panes) _panes.invokeMethodAsync("BackPane").then(ok => { if (!ok) back(); }, back);
  else back();
});

/** True while the cursor is in something you type into: a menu key (and any plain letter) must reach it untouched. */
function _typing(el) {
  if (!el?.closest) return false;
  if (el.closest("textarea, select, [contenteditable]:not([contenteditable=false])")) return true;
  return el.matches("input") && !["checkbox", "radio", "button", "submit", "reset", "range", "color", "file"].includes(el.type);
}

// ── Menu letter labels (#wi284): every entry of the side menu ends with its key, [ay] (MenuKey draws it, from MenuKeys over the menu's entry texts, so it is the same on every run).
//    Typing the letters of a key, while the cursor is not in a field and no popup list or dialog is open (those have their own keys, MenuList), presses the entry. The typed letters
//    add up as in MenuList: they grow while they still start a key, start over from the last letter when none does, and a key that a longer key continues waits one second.
//    An entry inside a pane that is not the active one (yellow dot) makes that pane active first. ──
let _menuTyped = "", _menuTimer = 0;
function _menuReset() {
  clearTimeout(_menuTimer); _menuTyped = "";
  for (const k of document.querySelectorAll("[data-menu-key]")) k.classList.remove("key-miss");
}
/** The labelled entries on screen: [{ key, el (the span), target (what a press clicks) }]. */
function _menuKeys() {
  const out = [];
  for (const el of document.querySelectorAll("[data-menu-key]")) {
    if (!el.getClientRects().length) continue;   // the folded rail hides its labels: they are not there to type
    const target = el.closest("button, a[href], [role=button]") ?? el.closest(".field, .nav-cat-head, .kv, .ov-search-row")?.querySelector("button, input, select");
    if (target && !target.disabled) out.push({ key: el.dataset.menuKey.toLowerCase(), el, target });
  }
  return out;
}
async function _menuPick(entry) {
  _menuReset();
  const pane = entry.el.closest("section.pane");
  if (pane && !pane.classList.contains("active") && _panes) await _panes.invokeMethodAsync("ActivatePane", +pane.dataset.pane);
  if (_typing(entry.target)) entry.target.focus();   // a text box (the chat search) takes the cursor; anything else is pressed (a dropdown, a picker, a button, a segment)
  else entry.target.click();
}
document.addEventListener("keydown", (e) => {
  if (e.defaultPrevented || e.ctrlKey || e.altKey || e.metaKey || !/^[a-z]$/i.test(e.key)) return;
  if (document.documentElement.dataset.menuLabels === "off" || _typing(e.target) || e.target.closest?.(".menu-list, [data-capture-key]")) return;
  if (document.querySelector(".menu-backdrop, .dialog-backdrop")) return;   // a popup list or a dialog is open: its own keys
  const entries = _menuKeys();
  if (!entries.length) return;
  const c = e.key.toLowerCase(), grown = _menuTyped + c, starts = (t) => entries.some(n => n.key.startsWith(t));
  const typed = starts(grown) ? grown : starts(c) ? c : "";
  clearTimeout(_menuTimer);
  _menuTyped = typed;
  if (!typed) { _menuReset(); return; }
  e.preventDefault();
  const hit = entries.find(n => n.key === typed);
  if (hit && !entries.some(n => n.key.length > typed.length && n.key.startsWith(typed))) { _menuPick(hit); return; }
  for (const n of entries) n.el.classList.toggle("key-miss", !n.key.startsWith(typed));
  _menuTimer = setTimeout(() => { const waiting = _menuKeys().find(n => n.key === _menuTyped); if (waiting) _menuPick(waiting); else _menuReset(); }, 1000);
}, true);

// Edge fades on scroll areas (.scx): on only while content continues past the right / bottom edge.
// Checked on scroll, resize, and whenever Blazor changes the DOM (one check per frame at most).
let _fadeQueued = false;
function _updateFades() {
  _fadeQueued = false;
  for (const box of document.querySelectorAll(".scx")) {
    const s = box.firstElementChild;
    box.classList.toggle("more-right", !!s && s.scrollLeft + s.clientWidth < s.scrollWidth - 1);
    box.classList.toggle("more-bottom", !!s && s.scrollTop + s.clientHeight < s.scrollHeight - 1);
  }
  _updatePath();
}
function _queueFades() { if (!_fadeQueued) { _fadeQueued = true; requestAnimationFrame(_updateFades); } }
document.addEventListener("scroll", _queueFades, { capture: true, passive: true });   // passive: never holds up the scrolling

// List header path: the sticky header has a strip (.hdr-path) that names the group the rows under the header belong to: project (when
// several are open) › column › row value, in the look of their group headers. The group rows carry their labels (BoardPage.GroupRowRender:
// data-path-proj / -col / -swim, and -fill for a status column's colour). Runs once per frame at most, on scroll and on every DOM change,
// entirely in the page: no Blazor round trip per scroll. Group rows are in order, so the last one that starts above the header's bottom
// edge decides, and a column row resets the row value below it, a project row both. Nothing scrolled out: the strip is empty.
function _updatePath() {
  const bar = document.querySelector(".tbl-wrap .hdr-path");
  if (!bar) return;
  const wrap = bar.parentElement, edge = wrap.querySelector("thead th")?.getBoundingClientRect().bottom ?? 0;   // the th is what sticks, not the thead
  let proj = null, col = null, swim = null;
  for (const tr of wrap.querySelectorAll("tbody tr[data-group]")) {
    if (!tr.getClientRects().length) continue;   // an empty column's placeholder row is hidden
    const pad = parseFloat(getComputedStyle(tr.cells[0]).borderTopWidth) || 0;   // the space above a group header is its own border
    if (tr.getBoundingClientRect().top + pad >= edge - 1) break;
    const d = tr.dataset;
    if (d.pathProj !== undefined) { proj = d; col = swim = null; }
    else if (d.pathCol !== undefined) { col = d; swim = null; }
    else if (d.pathSwim !== undefined) swim = d;
  }
  const parts = [];
  if (proj) parts.push(["gname proj-name", proj.pathProj]);
  if (col) parts.push(["gname", col.pathCol, col.pathFill]);
  if (swim) parts.push(["gname swim-name", swim.pathSwim]);
  const sig = JSON.stringify(parts);
  if (bar.dataset.sig === sig) return;
  bar.dataset.sig = sig;
  bar.replaceChildren(...parts.flatMap(([cls, text, fill], i) => {
    const b = document.createElement("b"), sep = document.createElement("span");
    b.className = cls; b.textContent = text;
    if (fill) b.style.setProperty("--fill", fill);
    sep.className = "sep"; sep.textContent = "›";
    return i ? [sep, b] : [b];
  }));
}
addEventListener("resize", _queueFades);
new MutationObserver(_queueFades).observe(document.documentElement, { childList: true, subtree: true });

// ── Board drag (pointer events + FLIP) ──
// Native HTML5 drag-and-drop gives only a ghost image and throttled dragover events, so the board drags with pointer
// events the way react-beautiful-dnd and dnd-kit do: the real card (or column) follows the pointer, the cards it passes
// slide aside with transforms only (no layout work per move), and after the drop every card animates from where it was
// to where Blazor re-rendered it (FLIP: first, last, invert, play). Blazor's @ondragstart / @ondrop handlers still decide
// the outcome; they get synthetic events, the drop sent to what sits right after the gap: a card or column means
// "in front of this one", the lane / column / row itself (all marked data-drop) means "at the end".
const EASE = "cubic-bezier(.2,0,0,1)", MS = 200, GRAB = 6;
let _press = null;    // pointer is down on a card, column header, row header or list row; becomes a drag after GRAB px (a list row: only a selected one)
let _drag = null;     // the drag in progress: see _startDrag
let _settling = null; // a dropped drag kept frozen until Blazor re-renders
let _flip = null;     // last frame's rects of every card and column, by data-id / data-key, while a re-render is expected
let _flipUntil = 0;
let _swallowClick = false;

function _rect(el) { return el.getBoundingClientRect(); }
/** Where layout put an element: its rect with the current (possibly mid-animation) transform taken back out. */
function _base(el) {
  const r = _rect(el), m = new DOMMatrixReadOnly(getComputedStyle(el).transform), z = _zoomOf(el);   // the transform is in the element's own px (#wi264)
  return { top: r.top - m.f * z, bottom: r.bottom - m.f * z, left: r.left - m.e * z, right: r.right - m.e * z };
}
function _key(el) {
  const proj = el.closest("[data-proj]")?.dataset.proj ?? "";   // cards and columns repeat their keys across projects
  return el.matches(".swim-h") ? "w" + proj + ":" + el.dataset.swim : el.dataset.row !== undefined ? "r" + el.dataset.row : el.dataset.id !== undefined ? "i" + proj + ":" + el.dataset.id : "k" + proj + ":" + el.dataset.key;
}
const _FLIPPED = ".lane > .card[data-id], section.col[data-key], .swim-h[data-swim], tr[data-row]";   // board cards, columns and row headers, list rows
function _snapshot() {
  const m = new Map();
  for (const el of document.querySelectorAll(_FLIPPED)) m.set(_key(el), _rect(el));
  return m;
}
/** Keeps a fresh snapshot for a while, so the next board re-render can animate from the last frame. */
function _armFlip() {
  const first = performance.now() >= _flipUntil;
  _flipUntil = performance.now() + 1000;
  if (first) (function tick() { _flip = _snapshot(); if (performance.now() < _flipUntil) requestAnimationFrame(tick); else _flip = null; })();
}
function _synthetic(type) { return new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: new DataTransfer() }); }

// Which list rows are selected is said by BoardPage's RowMarks, in one <style data-rowmarks> block outside the grid (data-selected: the keys of the
// selected rows, data-selected-groups: of the selected project rows). The grid's rows carry no mark: a selection must not draw them again.
function _marked(name) { try { return JSON.parse(document.querySelector("style[data-rowmarks]")?.dataset[name] ?? "[]"); } catch { return []; } }
function _rowSelected(tr) { return !!tr && tr.matches("tr[data-id]") && _marked("selected").includes(tr.dataset.row); }
function _groupSelected(tr) { return !!tr && tr.matches("tr[data-group]") && _marked("selectedGroups").includes(tr.dataset.group); }
function _selectedRows() { const keys = new Set(_marked("selected")); return keys.size ? [...document.querySelectorAll("tr[data-id][data-row]")].filter(tr => keys.has(tr.dataset.row)) : []; }
function _anyRowSelected() { return _marked("selected").length > 0 || _marked("selectedGroups").length > 0; }

// A list row has no handle: Shift-click marks it selected (RowMarks, BoardPage), and a press on a selected row (anywhere on it but on a
// control: input, select, button, link, chevron, open dropdown) drags it once the pointer has moved GRAB px, with every other selected row, as
// cards drag. A press on a row that is not selected never drags: it selects cells (List cells, below). Released without moving, either is a click.
function _rowAt(target) {
  const tr = target.closest?.("tr[data-id]");
  return tr && !target.closest("input, select, textarea, a, .chev, .pop, .menu-wrap, .rz-dropdown-panel, button:not(.row-title):not(.pick)") ? tr : null;   // a pill (.dd, or the list's .pick button) is no control here: a press that moves on it drags
}
/** The header row of a list group or subgroup (a project heading and an empty column's placeholder are not draggable), unless the press is on a control. */
function _groupAt(target) {
  const tr = target.closest?.("tr[data-group]");
  return tr && tr.dataset.group !== "" && !tr.dataset.group.startsWith("proj:") && !target.closest("input, select, textarea, a, .chev, .pop, .menu-wrap, .rz-dropdown-panel, button") ? tr : null;
}
function _endPress() { _press = null; }
document.addEventListener("pointerdown", (e) => {
  if (e.button !== 0) return;
  const tr = !(e.shiftKey || e.ctrlKey || e.metaKey) && _rowAt(e.target);   // a modifier click is the row's select click
  if (_rowSelected(tr)) { _press = { handle: tr, el: tr, kind: "row", x: e.clientX, y: e.clientY, pointer: e.pointerId }; return; }   // only a selected row is pressed as a row
  const gr = !(e.shiftKey || e.ctrlKey || e.metaKey) && _groupAt(e.target);
  if (_groupSelected(gr)) { _press = { handle: gr, el: gr, kind: "group", x: e.clientX, y: e.clientY, pointer: e.pointerId }; return; }   // only a selected group header is pressed as a group
  if (e.target.closest("input, button, a, select, textarea, .pop")) return;
  const card = e.target.closest(".lane > .card:not(.subcard)"), head = !card && e.target.closest(".col-h[data-drag-col]");   // Blazor renders a true bool as a bare attribute
  const swim = !card && !head && e.target.closest(".swim-h");   // a swimlane header drags whole (its cells follow in the re-render)
  if (!card && !head && !swim) return;
  _press = { handle: card || head || swim, el: card || (head ? head.closest("section.col") : swim), kind: card ? "card" : head ? "col" : "swim", x: e.clientX, y: e.clientY, pointer: e.pointerId };
});

document.addEventListener("pointermove", (e) => {
  if (_press && !_drag && e.pointerId === _press.pointer) {
    const moved = Math.hypot(e.clientX - _press.x, e.clientY - _press.y);
    if (moved >= GRAB) _startDrag(e);
  }
  const d = _drag;
  if (!d || e.pointerId !== d.pointer) return;
  _autoscroll(d, e);
  // a list row slides up and down only: it is held anywhere along its width, so following the pointer sideways would carry it off the table
  const z = _zoomOf(d.el);   // #wi264: the pointer moves in window px, the translate and the scroll are in the pane's own
  const dx = d.kind === "row" || d.kind === "group" ? 0 : (e.clientX - d.x) / z + d.scroller.scrollLeft - d.sx, dy = d.kind === "col" ? 0 : (e.clientY - d.y) / z + d.scroller.scrollTop - d.sy;
  d.el.style.transform = `translate(${dx}px, ${dy}px)` + (d.kind === "card" ? " scale(1.02)" : "");
  if (d.kind === "swim") { _swimSpot(d, e); return; }
  if (d.kind === "group") { _groupSpot(d, e); return; }
  d.spot = _findSpot(d, e) ?? d.spot;   // over nothing: keep the last gap
  _layoutGap(d);
});

function _startDrag(e) {
  const p = _press; _press = null;
  if (p.kind === "swim") { _startSwimDrag(p, e); return; }
  if (p.kind === "group") { _startGroupDrag(p); return; }
  const box = p.el.parentElement, scroller = p.el.closest(".board-wrap, .tbl-wrap");
  const picked = p.kind === "card" ? (p.el.matches(".lane > .card.selected") ? [...document.querySelectorAll(".lane > .card.selected")] : []) : _rowSelected(p.el) ? _selectedRows() : [];   // cards carry the class, list rows are in RowMarks
  const r = _rect(p.el), axis = p.kind === "col" ? "X" : "Y";
  const d = _drag = {
    ...p, box, scroller, sx: scroller.scrollLeft, sy: scroller.scrollTop, axis, spot: null, shifted: new Map(),
    els: picked.length > 1 ? picked : [p.el],   // a selected card carries the whole selection (BoardPage.StartCardDrag agrees)
    size: (axis === "Y" ? r.height : r.width) / _zoomOf(p.el) + (parseFloat(getComputedStyle(box)[axis === "Y" ? "rowGap" : "columnGap"]) || 0),   // in the pane's own px, as the translates it feeds
  };
  d.i0 = _items(d, box).findIndex(c => p.el.compareDocumentPosition(c) & Node.DOCUMENT_POSITION_FOLLOWING);   // its place among the others
  if (d.i0 < 0) d.i0 = _items(d, box).length;
  p.el.setPointerCapture?.(p.pointer);
  p.handle.dispatchEvent(_synthetic("dragstart"));   // BoardPage records what is moving
  Object.assign(p.el.style, { transition: "none", zIndex: "5", pointerEvents: "none", boxShadow: p.kind === "card" ? "6px 6px 0 var(--shadow)" : "" });
  if (p.kind === "row") { p.el.style.position = "relative"; p.el.classList.add("lifted"); for (const td of p.el.cells) td.style.background = "var(--card)"; }   // z-index needs position; cells are see-through
  for (const el of d.els) if (el !== p.el) el.style.opacity = ".35";
  document.body.classList.add("is-dragging");
}

/** A swimlane header drag: the header follows the pointer, a bar marks the gap it would land in (no sliding: a row is a header and a strip of cells). */
function _startSwimDrag(p, e) {
  const scroller = p.el.closest(".board-wrap"), picked = [...p.el.closest(".cat").querySelectorAll(".swim-h.selected")];
  const d = _drag = { ...p, scroller, sx: scroller.scrollLeft, sy: scroller.scrollTop, shifted: new Map(), spot: null, els: picked.length > 1 && picked.includes(p.el) ? picked : [p.el] };
  p.el.setPointerCapture?.(e.pointerId);
  p.handle.dispatchEvent(_synthetic("dragstart"));   // BoardPage records what is moving
  Object.assign(p.el.style, { transition: "none", zIndex: "5", pointerEvents: "none", position: "relative", background: "var(--card)", boxShadow: "6px 6px 0 var(--shadow)" });
  for (const el of d.els) if (el !== p.el) el.style.opacity = ".35";
  document.body.classList.add("is-dragging");
}

const _groupLevel = tr => tr.dataset.group.startsWith("proj:") ? 0 : tr.dataset.group.startsWith("swim:") ? 2 : 1;   // project heading, group, subgroup
/** The headers at the level of <paramref name="el"/>, inside the same parent (the project for groups, the group for subgroups), with the last row of each one's block. */
function _groupBlocks(el) {
  const rows = [...el.parentElement.children], level = _groupLevel(el);
  const heads = rows.filter(r => r.matches("tr[data-group]") && r.dataset.group !== "");   // an empty column's placeholder has none
  let a = heads.indexOf(el), b = a;
  while (a > 0 && _groupLevel(heads[a - 1]) >= level) a--;   // a shallower header is the parent: the siblings end there
  while (b < heads.length - 1 && _groupLevel(heads[b + 1]) >= level) b++;
  return heads.slice(a, b + 1).filter(h => _groupLevel(h) === level).map(head => {
    let j = rows.indexOf(head) + 1;
    while (j < rows.length && !(heads.includes(rows[j]) && _groupLevel(rows[j]) <= level)) j++;
    return { head, last: rows[j - 1], bottom: _rect(rows[j - 1]).bottom };
  });
}

/** A group header drag: the header follows the pointer (every selected sibling goes with it), a bar marks the gap between headers it would land in. */
function _startGroupDrag(p) {
  const scroller = p.el.closest(".tbl-wrap"), picked = _groupBlocks(p.el).map(b => b.head).filter(_groupSelected);
  const d = _drag = { ...p, box: p.el.parentElement, scroller, sx: scroller.scrollLeft, sy: scroller.scrollTop, shifted: new Map(), spot: null, els: picked.length > 1 && picked.includes(p.el) ? picked : [p.el] };
  p.el.setPointerCapture?.(p.pointer);
  p.handle.dispatchEvent(_synthetic("dragstart"));   // BoardPage records what is moving
  Object.assign(p.el.style, { transition: "none", zIndex: "5", pointerEvents: "none", position: "relative" });
  p.el.classList.add("lifted");
  for (const td of p.el.cells) td.style.background = "var(--card)";
  for (const el of d.els) if (el !== p.el) el.style.opacity = ".35";
  document.body.classList.add("is-dragging");
}

/** The header the dragged ones would land in front of (null = after the last group), found by where the pointer is among the other blocks. */
function _groupSpot(d, e) {
  const blocks = _groupBlocks(d.el).filter(b => !d.els.includes(b.head));
  const before = blocks.find(b => e.clientY < (_rect(b.head).top + b.bottom) / 2)?.head ?? null;
  for (const el of document.querySelectorAll(".group-drop, .group-drop-end")) el.classList.remove("group-drop", "group-drop-end");
  if (before) before.classList.add("group-drop"); else blocks.at(-1)?.last.classList.add("group-drop-end");
  d.spot = { before, blocks };
}

/** The row header the dragged one would land in front of (null = after the last row), found by where the pointer is among the other rows. */
function _swimSpot(d, e) {
  const cat = d.el.closest(".cat"), heads = [...cat.querySelectorAll(":scope > .swim-h")].filter(h => !d.els.includes(h));
  const mid = h => (_rect(h).top + _rect(h.nextElementSibling).bottom) / 2;
  const before = heads.find(h => e.clientY < mid(h)) ?? null;
  for (const el of cat.querySelectorAll(".swim-drop, .swim-drop-end")) el.classList.remove("swim-drop", "swim-drop-end");
  if (before) before.classList.add("swim-drop"); else heads.at(-1)?.nextElementSibling.classList.add("swim-drop-end");
  d.spot = { cat, before, heads };
}

/** The other cards in a lane, the other columns in a row, or every other row of the list (group, item, detail and placeholder rows), in layout order. */
function _items(d, box) { return [...box.children].filter(c => c !== d.el && c.matches(d.kind === "card" ? ".card:not(.subcard)" : d.kind === "col" ? "section.col" : "tr")); }

/** The box under the pointer and the item the drag would land in front of (null = at the end). */
function _findSpot(d, e) {
  const under = document.elementFromPoint(e.clientX, e.clientY);
  let box;
  if (d.kind === "card") {
    const lanes = [...(under?.closest("section.col")?.querySelectorAll(".lane[data-drop]") ?? [])];
    box = lanes.find(l => e.clientY < _base(l).bottom) ?? lanes.at(-1);   // over the header: the first lane
  } else if (d.kind === "row") box = under?.closest("tbody");           // the list's one body: its groups are rows in it
  else if (under?.closest(".cat-cols") === d.box) box = d.box;          // columns stay in their own row
  if (!box) return null;
  const items = _items(d, box), p = d.axis === "Y" ? e.clientY : e.clientX;
  let before = items.find(el => { const b = _base(el); return p < (d.axis === "Y" ? b.top + b.bottom : b.left + b.right) / 2; }) ?? null;
  let target = before;
  if (d.kind === "row") {
    while (before && !before.matches("tr[data-id], tr[data-group], tr[data-empty]")) before = items[items.indexOf(before) + 1] ?? null;   // never between a row and its subtasks
    // the drop goes to the row it lands in front of; at the end of a group (before the next group's row, or the table's end) to that group's row
    target = before?.matches("tr[data-id], tr[data-empty]") ? before
      : items.slice(0, before ? items.indexOf(before) : items.length).reverse().find(el => el.matches("tr[data-group]")) ?? before;
    // the pointer over a group's own header row means that group, not the one above it: the row lands at the group's end (BoardPage.GroupRowRender)
    const head = under?.closest("tr[data-group]"), g = head?.dataset.group, i = head ? items.indexOf(head) : -1;
    if (i >= 0 && g !== "" && !g.startsWith("proj:")) {
      before = items.slice(i + 1).find(el => el.matches("tr[data-group]") && el.dataset.group !== "" && (g.startsWith("swim:") || !el.dataset.group.startsWith("swim:"))) ?? null;
      target = head;
    }
  }
  return { box, items, before, target };
}

/** Slides items aside: the hole the dragged item left closes behind it, and a gap its size opens at the spot. */
function _layoutGap(d) {
  const s = d.spot, want = new Map();
  const at = s ? (s.before ? s.items.indexOf(s.before) : s.items.length) : -1;
  if (s) s.items.forEach((el, i) => want.set(el, (i >= at ? d.size : 0) - (s.box === d.box && i >= d.i0 ? d.size : 0)));
  if (!s || s.box !== d.box) _items(d, d.box).forEach((el, i) => { if (i >= d.i0) want.set(el, -d.size); });
  for (const el of d.shifted.keys()) if (!want.has(el)) want.set(el, 0);
  for (const [el, v] of want) {
    if ((d.shifted.get(el) ?? 0) === v) continue;
    el.style.transition = `transform ${MS}ms ${EASE}`;
    el.style.transform = v ? `translate${d.axis}(${v}px)` : "";
    v ? d.shifted.set(el, v) : d.shifted.delete(el);
  }
}

function _autoscroll(d, e) {
  const r = _rect(d.scroller), m = 40, step = 12;
  if (e.clientX < r.left + m) d.scroller.scrollLeft -= step; else if (e.clientX > r.right - m) d.scroller.scrollLeft += step;
  if (d.kind !== "col") { if (e.clientY < r.top + m) d.scroller.scrollTop -= step; else if (e.clientY > r.bottom - m) d.scroller.scrollTop += step; }
}

/** Puts everything back as it was, sliding (a cancelled drag) or at once (the board is about to show the new order). */
function _restore(d, slide) {
  clearTimeout(d.giveUp);
  if (_settling === d) _settling = null;
  const els = [d.el, ...d.els, ...d.shifted.keys()];
  for (const el of els) {
    el.style.transition = slide ? `transform ${MS}ms ${EASE}, opacity ${MS}ms` : "none";
    Object.assign(el.style, { transform: "", opacity: "", zIndex: "", pointerEvents: "", boxShadow: "" });
  }
  if (d.kind === "row") { d.el.style.position = ""; d.el.classList.remove("lifted"); for (const td of d.el.cells) td.style.background = ""; }
  if (d.kind === "group") { d.el.style.position = ""; d.el.classList.remove("lifted"); for (const td of d.el.cells) td.style.background = ""; for (const el of document.querySelectorAll(".group-drop, .group-drop-end")) el.classList.remove("group-drop", "group-drop-end"); }
  if (d.kind === "swim") { Object.assign(d.el.style, { position: "", background: "" }); for (const el of document.querySelectorAll(".swim-drop, .swim-drop-end")) el.classList.remove("swim-drop", "swim-drop-end"); }
  setTimeout(() => els.forEach(el => el.style.transition = ""), MS + 50);
  document.body.classList.remove("is-dragging");
}

document.addEventListener("pointerup", (e) => {
  _endPress();
  const d = _drag;
  if (!d || e.pointerId !== d.pointer) return;
  _drag = null;
  _swallowClick = true; setTimeout(() => _swallowClick = false);   // the click that follows a drag is not a click on the card
  if (d.kind === "swim") {
    const s = d.spot, all = [...d.el.closest(".cat").querySelectorAll(":scope > .swim-h")], i0 = all.indexOf(d.el), at = s ? (s.before ? all.indexOf(s.before) : all.length) : -1;
    if (!s || (d.els.length === 1 && (at === i0 || at === i0 + 1))) { _restore(d, true); return; }   // nowhere, or back where it started
    _armFlip();
    (s.before ?? d.el.nextElementSibling).dispatchEvent(_synthetic("drop"));   // a header: in front of it; a row's cells: after the last row
    _settling = d;
    d.giveUp = setTimeout(() => _restore(d, true), 800);
    return;
  }
  if (d.kind === "group") {
    const s = d.spot, all = _groupBlocks(d.el).map(b => b.head), rest = all.filter(h => !d.els.includes(h)), at = s?.before ? rest.indexOf(s.before) : rest.length;
    if (!s || [...rest.slice(0, at), ...all.filter(h => d.els.includes(h)), ...rest.slice(at)].every((h, i) => h === all[i])) { _restore(d, true); return; }   // nowhere, or back where it started
    _armFlip();
    (s.before ?? d.box).dispatchEvent(_synthetic("drop"));   // a header: in front of it; the table itself: after the last (BoardPage.DropGroupAtEnd)
    _settling = d;
    d.giveUp = setTimeout(() => _restore(d, true), 800);
    return;
  }
  const s = d.spot, at = s ? (s.before ? s.items.indexOf(s.before) : s.items.length) : -1;
  if (!s || (s.box === d.box && at === d.i0)) { _restore(d, true); return; }   // nowhere, or back where it started
  _armFlip();
  (s.target ?? s.before ?? s.box).dispatchEvent(_synthetic("drop"));
  _settling = d;   // hold the gap until Blazor re-renders, then FLIP takes over from exactly here
  d.giveUp = setTimeout(() => _restore(d, true), 800);   // the drop changed nothing (refused, or archive declined)
});
document.addEventListener("pointercancel", () => { if (_drag) { _restore(_drag, true); _drag = null; } _endPress(); });
// Touch: once a row is lifted the finger drags it and the list must not scroll under it; a long press must not open the context menu.
document.addEventListener("touchmove", (e) => { if (_drag) e.preventDefault(); }, { passive: false });
document.addEventListener("contextmenu", (e) => { if (_drag) e.preventDefault(); });
document.addEventListener("click", (e) => { if (_swallowClick) { e.stopPropagation(); e.preventDefault(); } }, true);


/**
 * #wi255 #n982: the focused pane owns the keys. The board / list view's wrapper that a key moving work items goes to, or null when the focus is elsewhere: only the view itself
 * (its wrapper or anything in it, such as a row's checkbox or the grid, but not a text field), its pane (a click on the pane's background focuses it: tabindex -1), or nothing
 * focused (the body, after a hint-mode pick) with that pane tracked. A menu, a list, a separator, a popup, a text field or any other control (a filter button, a settings page in
 * another pane) keeps the key: it reaches its own handler and nothing else acts on it.
 */
function _keyPane(t) {
  const none = !t || t === document.body || t === document.documentElement;
  if (!none && (_typing(t) || t.closest?.(".pop, .menu-list, [role=menu], [role=listbox], [role=tablist], [data-roving], [data-split], [data-rm-split]"))) return null;
  const pane = none ? document.querySelector("main.panes > section.pane.active") ?? document.querySelector("main") : t.closest?.("main.panes > section.pane, main");
  const wrap = pane?.querySelector(".board-wrap, .tbl-wrap, .rm");   // the calendar's wrapper takes the keys too (#wi256 2.1)
  return wrap && (none || t === pane || wrap.contains(t)) ? wrap : null;
}

let _aside = false;   // #wi290: the last arrow or Enter came from a field, a menu or another control, not from the view: the view's own key handler must leave it alone
rtm.keyAside = () => _aside;

// Capture phase: the list's grid handles arrow keys itself when it has the focus, so the app takes them first.
// #wi290: one keyboard model for the board, the list and the calendar: arrows move the selection, Shift+arrows extend it, Alt+Shift+arrows move the selected items, Enter opens
// the item's menu. The modifiers go along with the re-sent key; BoardPage.KeyDown decides what each does.
addEventListener("keydown", (e) => {
  if (!e.isTrusted) return;   // the key re-sent below
  if (e.key === "Escape" && _drag) { _restore(_drag, true); _drag = null; return; }
  const arrow = e.key.startsWith("Arrow");
  if (!arrow && e.key !== "Enter") return;
  _aside = !_keyPane(e.target);   // typing in a field or a picker's filter, a menu, a control of another page: not the view's key (BoardPage reads this through rtm.keyAside)
  if (e.ctrlKey || e.metaKey || (e.altKey && !e.shiftKey)) return;   // Ctrl+Alt+arrows swap panes, Alt+arrow is the browser's Back
  // BoardPage.KeyDown, on the view's wrapper, moves the selection or the selected cards / checked rows. The key is re-sent there when the view's pane has the focus (_keyPane),
  // and neither the page nor the grid may act on it as well.
  const wrap = _keyPane(e.target);
  const move = e.altKey && e.shiftKey;
  if (wrap?.matches(".rm") && arrow && e.key !== "ArrowUp" && e.key !== "ArrowDown" && !move) return;   // the calendar moves an item up and down; left and right scroll its timeline (Alt+Shift+Left / Right shift its dates)
  if (e.key === "Enter") {
    // Enter opens the selected item's menu from the view itself (or a selected item's row, bar or card), not from a button or link of it
    const t = e.target, none = !t || t === document.body || t === document.documentElement;
    if (!wrap || e.altKey || !(none || t === wrap || t === wrap.closest("section.pane, main") || t.matches?.(".card, tr[data-id], .rm-row, .rm-bar"))) return;
  }
  if (!wrap || !(wrap.closest("section.pane, main").querySelector(".lane > .card.selected, .proj-h.selected, .swim-h.selected, .rm-row.selected, .rm-bar.selected") || _anyRowSelected())) return;
  e.preventDefault(); e.stopPropagation();
  if (arrow) { _armFlip(); _follow = { key: e.key, until: performance.now() + 1200 }; }   // the moved selection is scrolled into view once the board has re-rendered (below)
  wrap.dispatchEvent(new KeyboardEvent("keydown", { key: e.key, shiftKey: e.shiftKey, altKey: e.altKey, bubbles: true }));
}, true);

/** #wi290: where to hang the menu of the selected item: inside its first selected card, row or bar (window px), or null. */
rtm.selectedAt = () => {
  const el = [...document.querySelectorAll(".lane > .card.selected"), ..._selectedRows(), ...document.querySelectorAll(".rm-row.selected, .rm-bar.selected")][0];
  if (!el) return null;
  const r = _base(el);
  return [Math.round(r.left + Math.min(r.width / 2, 160)), Math.round(r.top + r.height / 2)];
};

/**
 * The element the open view scrolls in: the page itself, or the list, board or calendar pane inside it (not the list beside an open item; a code box
 * that scrolls sideways is not the view). Deepest first: when saving, the one the user moved; when restoring, the one that can reach the saved spot.
 * Null while the view is still too short for it.
 */
function _scroller(top, left) {
  const area = document.querySelector("main");
  if (!area) return null;
  const all = [area, ...area.querySelectorAll(".tbl-wrap, .board-wrap, .rm-scroll, .split-item")].filter(e => !e.closest(".split-list")
    && (e.scrollHeight > e.clientHeight + 1 || e.scrollWidth > e.clientWidth + 1));
  const hit = all.reverse().find(e => top === undefined ? e.scrollTop > 0 || e.scrollLeft > 0
    : e.scrollHeight - e.clientHeight >= top - 1 && e.scrollWidth - e.clientWidth >= left - 1);
  return hit ?? (top === undefined ? area : null);
}

let _follow = null;   // { key, until }: an arrow move is waiting for its re-render, to bring what moved into view
/**
 * Scrolls the selected card or row that an arrow key moved into view: the first selected going up or left, the last going down or right.
 * Clear of the list's sticky header (the rows scroll under it) and of the selection bar over the bottom of the page. True when it scrolled.
 */
function _reveal(key) {
  const sel = [...document.querySelectorAll(".lane > .card.selected"), ..._selectedRows(), ...document.querySelectorAll(".rm-row.selected")];
  const el = key === "ArrowUp" || key === "ArrowLeft" ? sel[0] : sel[sel.length - 1];
  const box = el?.closest(".board-wrap, .tbl-wrap, .rm-scroll");
  if (!box) return;
  const r = _base(el), b = box.getBoundingClientRect();   // where layout put it, not where its FLIP transform still shows it
  // what sticks to the top: the list's header cells (the thead itself scrolls away), the board's shared header row, or the column's own header
  const stuck = el.matches("tr") ? box.querySelector("thead th") : el.matches(".rm-row") ? box.querySelector(".rm-corner") : box.querySelector(".head-row") ?? el.closest("section.col")?.querySelector(":scope > .menu-wrap");
  const head = stuck && getComputedStyle(stuck).position === "sticky" ? stuck.getBoundingClientRect() : null;
  const bar = document.querySelector(".actionbar")?.getBoundingClientRect();
  const top = Math.max(b.top, head?.bottom ?? 0) + 8, bottom = Math.min(b.bottom, bar?.top ?? b.bottom) - 8;
  const was = [box.scrollTop, box.scrollLeft], z = _zoomOf(box);   // rects in window px, the scroll in the pane's own (#wi264)
  if (r.top < top) box.scrollTop -= (top - r.top) / z; else if (r.bottom > bottom) box.scrollTop += (r.bottom - bottom) / z;
  if (el.matches(".card")) { if (r.left < b.left) box.scrollLeft -= (b.left - r.left) / z; else if (r.right > b.right) box.scrollLeft += (r.right - b.right) / z; }   // a list row spans the whole table: only cards scroll sideways
  return box.scrollTop !== was[0] || box.scrollLeft !== was[1];
}

// After a drop or an arrow move, Blazor re-renders the board: animate every card and column from its last frame.
// Style attributes are ignored: those are this script's own writes (reacting to them would loop forever).
new MutationObserver((records) => {
  const board = records.some(r => !(r.type === "attributes" && r.attributeName === "style") &&
    (r.target.nodeType === 1 ? r.target : r.target.parentElement)?.closest?.(".board, .tbl-wrap, .rm-scroll"));
  if (!board) return;
  let scrolled = false;
  if (_follow) { if (performance.now() < _follow.until) scrolled = _reveal(_follow.key); else _follow = null; }   // before the FLIP below, which then animates the scroll too
  if (!_flip) return;
  const was = _flip;
  if (_settling) _restore(_settling, false);
  const moves = [];
  for (const el of document.querySelectorAll(_FLIPPED)) {
    if (scrolled && el.matches("section.col")) continue;   // a scroll moves a column on screen; its cards slide on their own, and the column's slide would carry them twice
    const o = was.get(_key(el)); if (!o) continue;
    const n = _rect(el), z = _zoomOf(el), dx = (o.left - n.left) / z, dy = (o.top - n.top) / z;   // the translate is in the element's own px (#wi264)
    if (Math.abs(dx) > .5 || Math.abs(dy) > .5) moves.push([el, dx, dy]);
  }
  for (const [el, dx, dy] of moves) { el.style.transition = "none"; el.style.transform = `translate(${dx}px, ${dy}px)`; }
  void document.body.offsetHeight;   // commit the inverted positions, then play
  for (const [el] of moves) { el.style.transition = `transform ${MS}ms ${EASE}`; el.style.transform = ""; }
  setTimeout(() => moves.forEach(([el]) => el.style.transition = ""), MS + 50);
}).observe(document.documentElement, { childList: true, subtree: true, characterData: true, attributes: true });

// ── List cells: select a rectangle of cells, as in a spreadsheet, and copy it ──
// Drag across cells to select the rectangle between the first and the last; Ctrl+C copies it as
// tab-separated text, one line per row. Rows are the work items (tr[data-id]); group and subtask rows are skipped.
// A selection starts from a press on any cell of a row that is not selected; a selected row's press is the row drag's (see the board drag
// above), so the two never compete for the same pointer. A selection can start on a dropdown or the title: only a press that moves to
// another cell selects, and that press's click is swallowed, so a still click still works the cell's control.
const _cells = { anchor: null, focus: null, dragging: false, moved: false };   // { row, col, table }

function _cellAt(target) {
  const td = target?.closest?.("td"), tr = td?.closest("tr[data-id]");
  if (!tr || target.closest("input, a, select, textarea, .chev, .pop")) return null;
  const table = tr.closest("table");
  return { row: [...table.querySelectorAll("tr[data-id]")].indexOf(tr), col: td.cellIndex, table };
}

function _paintCells() {
  for (const td of document.querySelectorAll("td.cs")) td.classList.remove("cs");
  const a = _cells.anchor, f = _cells.focus;
  if (!a || !f) return;
  const rows = [...a.table.querySelectorAll("tr[data-id]")];
  for (let r = Math.min(a.row, f.row); r <= Math.max(a.row, f.row); r++)
    for (let c = Math.min(a.col, f.col); c <= Math.max(a.col, f.col); c++) rows[r]?.cells[c]?.classList.add("cs");
}

function _clearCells() { _cells.anchor = _cells.focus = null; _cells.dragging = false; _paintCells(); }

// List header: the whole header is Radzen's reorder handle (.rz-column-drag, stretched under the title by app.css), and that
// handle swallows clicks. A press that does not move is a sort, so it is handed to the header's own sort handler (its div).
let _hdDown = null, _hdDrag = false;
document.addEventListener("pointerdown", (e) => {
  _hdDown = e.target.closest?.(".tbl-wrap thead .rz-column-drag") ? { x: e.clientX, y: e.clientY } : null;
  const resizer = e.target.closest?.(".tbl-wrap .rz-column-resizer");   // a resize: a guide line down the table and the resize pointer until release
  if (resizer) { resizer.closest("th").dataset.resizing = ""; document.body.classList.add("is-resizing"); }
}, true);
document.addEventListener("pointerup", () => { document.body.classList.remove("is-resizing"); for (const th of document.querySelectorAll("th[data-resizing]")) delete th.dataset.resizing; }, true);
document.addEventListener("click", (e) => {
  const drag = e.target.closest?.(".tbl-wrap thead .rz-column-drag");
  if (drag && _hdDown && Math.hypot(e.clientX - _hdDown.x, e.clientY - _hdDown.y) <= 4) drag.parentElement.click();
}, true);

document.addEventListener("pointerdown", (e) => {
  if (e.button !== 0) return;
  const cell = _cellAt(e.target);
  if (!cell) { if (!e.target.closest?.(".tbl-wrap")) _clearCells(); return; }
  _cells.moved = false;
  if (e.shiftKey || e.ctrlKey || e.metaKey) return;   // the board's select click (BoardPage), as on a card
  if (_rowSelected(e.target.closest("tr")) || _groupSelected(e.target.closest("tr"))) { _clearCells(); return; }   // a selected row: that press is its drag's, and it ends a selection
  _cells.anchor = _cells.focus = cell;
  _cells.dragging = true;
  // nothing is painted until the press moves to another cell: a plain click selects the row (BoardPage), not a cell
});
document.addEventListener("pointermove", (e) => {
  if (_hdDown && !(e.buttons & 1)) _hdDown = null;   // a press that ended is no longer a drag candidate: hovering after a click on the header must not look like dragging
  if (_hdDown && !_hdDrag && Math.hypot(e.clientX - _hdDown.x, e.clientY - _hdDown.y) > 4) { _hdDrag = true; document.body.classList.add("is-dragging"); }
  if (!_cells.dragging) return;
  const cell = _cellAt(document.elementFromPoint(e.clientX, e.clientY));
  if (cell && cell.table === _cells.anchor.table && (cell.row !== _cells.focus.row || cell.col !== _cells.focus.col)) { _cells.focus = cell; _cells.moved = true; _paintCells(); }
});
document.addEventListener("pointerup", () => { _cells.dragging = false; setTimeout(() => { _hdDown = null; });   /* after the click that follows the release has used it */ if (_hdDrag) { _hdDrag = false; document.body.classList.remove("is-dragging"); } });
document.addEventListener("click", (e) => { if (_cells.moved) { _cells.moved = false; e.stopPropagation(); e.preventDefault(); } }, true);   // the press that selected is not a click
document.addEventListener("keydown", (e) => { if (e.key === "Escape" && _cells.anchor) _clearCells(); });

/** The selected cells as tab-separated text, one line per row. */
function _cellsText() {
  const a = _cells.anchor, f = _cells.focus, rows = [...a.table.querySelectorAll("tr[data-id]")], lines = [];
  for (let r = Math.min(a.row, f.row); r <= Math.max(a.row, f.row); r++) {
    const vals = [];
    for (let c = Math.min(a.col, f.col); c <= Math.max(a.col, f.col); c++)
      vals.push((rows[r]?.cells[c]?.innerText ?? "").trim().replace(/\s*\n\s*/g, ", "));   // stacked features become "a, b"
    lines.push(vals.join("\t"));
  }
  return lines.join("\n");
}
// Ctrl+C is taken in the capture phase, before the grid's own key handling; the copy event covers an Edit > Copy menu.
addEventListener("keydown", (e) => {
  if (!e.isTrusted || !(e.ctrlKey || e.metaKey) || e.key.toLowerCase() !== "c" || !_cells.anchor || _typing(e.target)) return;
  e.preventDefault(); e.stopPropagation();
  navigator.clipboard?.writeText(_cellsText());
}, true);
document.addEventListener("copy", (e) => {
  if (!_cells.anchor || !_cells.focus || _typing(e.target)) return;
  e.clipboardData.setData("text/plain", _cellsText());
  e.preventDefault();
});

// Note page: pasting a clipboard image attaches it to the note.
// The clipboard's images as { file, name } with a pasted-<yyyyMMdd-HHmmss>.<ext> name; prevents the default paste when there is one.
function _pastedImages(e) {
  const found = [];
  for (const item of e.clipboardData?.items ?? []) {
    const file = item.type.startsWith("image/") ? item.getAsFile() : null;
    if (!file) continue;
    e.preventDefault();
    const d = new Date(), p = (n) => String(n).padStart(2, "0");
    const ext = item.type.slice(6).replace("jpeg", "jpg").replace(/\+.*/, "") || "png";
    found.push({ file, name: `pasted-${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}-${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}.${ext}` });
  }
  return found;
}
rtm.pasteImages = function (dotnet) {
  rtm.stopPasteImages();
  const h = (e) => {
    if (e.target?.closest?.("[data-paste-img]")) return;   // the work item description has its own paste handling
    for (const { file, name } of _pastedImages(e)) {
      const reader = new FileReader();
      reader.onload = () => dotnet.invokeMethodAsync("PastedImage", name, String(reader.result).split(",")[1] ?? "");
      reader.readAsDataURL(file);
    }
  };
  rtm._paste = h;
  document.addEventListener("paste", h);
};
rtm.stopPasteImages = function () { if (rtm._paste) document.removeEventListener("paste", rtm._paste); rtm._paste = null; };

// Work item page: an image pasted into the description box (textarea[data-paste-img]) is saved by the app and a link goes in at the caret.
// The box's text and caret are sent along (Blazor's binding only catches up on blur); a selection the paste replaces is cut out first.
rtm.pasteDescription = function (dotnet) {
  rtm.stopPasteDescription();
  rtm.stopPasteImages();   // a note page's listener may still be around: it must not also attach this image to a note
  const h = (e) => {
    const ta = e.target;
    if (!(ta instanceof HTMLTextAreaElement) || !ta.hasAttribute("data-paste-img")) return;
    const img = _pastedImages(e)[0];
    if (!img) return;
    const s = ta.selectionStart, text = ta.value.slice(0, s) + ta.value.slice(ta.selectionEnd);
    const reader = new FileReader();
    reader.onload = () => dotnet.invokeMethodAsync("PastedDescriptionImage", img.name, String(reader.result).split(",")[1] ?? "", text, s);
    reader.readAsDataURL(img.file);
  };
  rtm._pasteDesc = h;
  document.addEventListener("paste", h);
};
rtm.stopPasteDescription = function () { if (rtm._pasteDesc) document.removeEventListener("paste", rtm._pasteDesc); rtm._pasteDesc = null; };
// The chat's input (#wi247 C7): its height splitter reports to ChatInput, a pasted image becomes an attachment (and nothing else on the page takes it),
// and Esc in an empty box gives the focus back to the active pane.
rtm.chatInputSplit = function (dotnet, height) { _chatInput = dotnet; _setWidth("chat-input", height ?? null); };
rtm.chatInputGone = function () { _chatInput = null; };
rtm.chatPaste = function (ta, dotnet) {
  if (!ta || ta._chatPaste) return;
  ta._chatPaste = (e) => {
    const found = _pastedImages(e);
    if (!found.length) return;   // text pastes as text
    e.stopPropagation();          // a note page's own paste listener must not also attach it
    for (const { file, name } of found) {
      const reader = new FileReader();
      reader.onload = () => dotnet.invokeMethodAsync("PastedFile", name, String(reader.result).split(",")[1] ?? "");
      reader.readAsDataURL(file);
    }
  };
  ta.addEventListener("paste", ta._chatPaste);
};
rtm.focusActivePane = function () {
  const pane = document.querySelector("main.panes > section.pane.active") ?? document.querySelector("main");
  if (!pane) return;
  if (!pane.hasAttribute("tabindex")) pane.setAttribute("tabindex", "-1");
  pane.focus();
};
rtm.setCaret = function (el, pos) { if (!el) return; el.focus(); el.setSelectionRange(pos, pos); };

// Description editor: the section (.wk-first.filling) is scrolled to the top of its scroll area and made as tall as that area (--fill-h, kept in step with the window),
// so the text box reaches the bottom of the window whatever its height. The CSS only lays out what is inside (a flex column).
rtm.fillEditor = function (el) {
  if (!el) return;
  rtm._fill?.disconnect();
  let box = el.parentElement;
  while (box && !/auto|scroll/.test(getComputedStyle(box).overflowY)) box = box.parentElement;
  const height = () => box ? box.clientHeight : window.innerHeight;
  const size = () => {
    if (!el.isConnected || !el.classList.contains("filling")) { rtm._fill?.disconnect(); return; }   // editing ended
    el.style.setProperty("--fill-h", height() + "px");
    el.scrollIntoView({ block: "start" });   // the window changed size: top and bottom stay at the window's edges
  };
  size();
  if (box) { rtm._fill = new ResizeObserver(size); rtm._fill.observe(box); }
};
// Worklog: a Shift-click on a date or an entry opens its menu; the browser would also extend the text selection to it, so that mousedown is not let through.
document.addEventListener("mousedown", (e) => { if (e.shiftKey && e.target.closest?.(".wk-e, .wk-date") && !e.target.closest(".wk-edit")) e.preventDefault(); });
// Worklog: whether the focus is (still) inside the element, asked after a focusout (Tab from the note's title to its text keeps the editor, a click elsewhere leaves it).
// #wi255 1.17: the one keyboard mechanism of popup lists (MenuList / MenuItem). The list keeps which item is current (tabindex 0) and handles the keys; these put the window's
// focus on it and stop the browser's own action of the keys the list takes (Tab leaving, the arrows scrolling, Enter clicking an item the list picks itself).
const _focusBacks = [];   // { el, back }: where the focus was before a list took it
function _listKeys(e) {
  const list = e.currentTarget, h = list.getAttribute("aria-orientation") === "horizontal";
  if (e.key === "ArrowDown" && e.target.matches?.(".menu-filter")) {   // a picker's filter box: Down goes into its list
    list.querySelector("[data-roving][tabindex='0']")?.focus();
    e.preventDefault();
    return;
  }
  const item = e.target.closest?.("[data-roving]");
  if (!item || item.closest(".menu-list") !== list) return;
  if (e.key === "Tab" || e.key === (h ? "ArrowLeft" : "ArrowUp") || e.key === (h ? "ArrowRight" : "ArrowDown") || (e.key === "Enter" && item.hasAttribute("data-enter"))) e.preventDefault();
}
rtm.focusFirst = function (el, opening, gently) {
  if (!el) return;
  const now = document.activeElement;
  if (gently && now?.closest?.("input, textarea, [contenteditable='true'], [contenteditable='']") && !el.contains(now)) return;   // not taken from a text field
  if (!el.contains(now) && !_focusBacks.some(b => b.el === el)) _focusBacks.push({ el, back: now });
  if (!el._listKeys) { el._listKeys = true; el.addEventListener("keydown", _listKeys); }
  const go = (tries) => {
    const to = (opening && el.querySelector(".menu-filter")) || el.querySelector("[data-roving][tabindex='0']")
      || el.querySelector("input:not([disabled]), select:not([disabled]), textarea:not([disabled]), button:not([disabled]), [href], [tabindex]:not([tabindex='-1'])");
    to?.focus();
    if (to && document.activeElement !== to && tries > 0) requestAnimationFrame(() => go(tries - 1));   // not shown yet (a menu is placed first)
  };
  go(10);
};
// The focus goes back where it was: for el (still drawn) when the focus is in it, or for every list that is gone when the focus was lost with it.
rtm.focusBack = function (el) {
  for (let i = _focusBacks.length - 1; i >= 0; i--) {
    const b = _focusBacks[i];
    if (el ? b.el !== el : b.el.isConnected) continue;
    _focusBacks.splice(i, 1);
    const now = document.activeElement;
    if (b.back?.isConnected && (!now || now === document.body || b.el.contains(now))) b.back.focus();
  }
};
rtm.focusStays = function (el) { return !!el && el.contains(document.activeElement); };

// Note editor in the feed: the text box is as tall as its text, from about three lines up to one screen of the feed's scroll area (the page scrolls, not the box).
// Beyond that it stops growing, scrolls inside, and .NET is told (NoteEditorCapped) so the editor offers its expand button. In the expanded editor (.filling,
// rtm.fillEditor) CSS sizes the box and the height is left alone. Called again for the same box it measures again.
rtm.autoGrow = function (ta, dotnet) {
  if (!ta) return;
  if (ta._grow) { ta._grow(); return; }
  let box = ta.parentElement;
  while (box && !/auto|scroll/.test(getComputedStyle(box).overflowY)) box = box.parentElement;
  const wrap = ta.closest(".wk-edit");
  let capped = false, watch = null;
  const grow = () => {
    if (!ta.isConnected) { watch?.disconnect(); window.removeEventListener("resize", grow); return; }
    if (wrap?.classList.contains("filling")) { ta.style.height = ""; ta.style.overflowY = ""; return; }
    const top = box ? box.scrollTop : 0, cap = Math.max(160, (box ? box.clientHeight : window.innerHeight) - 90);
    ta.style.height = "auto";   // measured from its own content, not from its previous height
    const want = ta.scrollHeight, now = want > cap;
    ta.style.height = Math.min(want, cap) + "px";
    ta.style.overflowY = now ? "auto" : "hidden";
    if (box) box.scrollTop = top;
    if (now !== capped) { capped = now; dotnet?.invokeMethodAsync("NoteEditorCapped", now); }
  };
  ta._grow = grow;
  if (box) { watch = new ResizeObserver(grow); watch.observe(box); }
  window.addEventListener("resize", grow);
  ta.addEventListener("input", grow);
  grow();
};

// Worklog: the side menu's Days list scrolls the feed to a day (or to "Linked earlier"), once the page has drawn it.
/** #wi280 G: the feed strip was clicked off a dot: the side menu's Worklog block takes the focus (its first pill). */
rtm.focusWorklogFilter = function () { document.querySelector("nav.side .nav-worklog .nav-pills button")?.focus(); };
rtm.scrollToDay = function (selector) { requestAnimationFrame(() => document.querySelector(selector)?.scrollIntoView({ block: "start", behavior: "smooth" })); };

// Outline (#wi243): the side menu lists the headings of the markdown the active pane shows. The text sits in an element marked data-outline (its headings carry ids).
// jumpToHeading scrolls the pane's heading into view; watchOutline marks, in the menu, the heading nearest the top of the pane while it scrolls (class is-cur on the row).
rtm.outlineRoot = (pane) => (pane ? document.querySelector(`section.pane[data-pane="${pane}"]`) : null) ?? document;
rtm.outlineHeadings = (pane) => [...rtm.outlineRoot(pane).querySelectorAll("[data-outline] :is(h1,h2,h3,h4)[id]")];
rtm.markOutline = (id) => document.querySelectorAll("nav.side .nav-outline .nav-out").forEach((r) => r.classList.toggle("is-cur", r.dataset.id === id));
rtm.jumpToHeading = function (pane, id) {
  const h = rtm.outlineHeadings(pane).find((x) => x.id === id);
  if (!h) return;
  h.scrollIntoView({ block: "start", behavior: "smooth" });
  rtm.markOutline(id);
};
rtm.unwatchOutline = function () {
  rtm.outlineWatch?.stop();
  rtm.outlineWatch = null;
  rtm.markOutline(null);
};
rtm.watchOutline = function (pane) {
  rtm.unwatchOutline();
  let io = null, mo = null, raf = 0, tries = 0, stopped = false;
  // the heading at or above a line near the top of the pane is the current one; before the first heading, the first
  const update = () => {
    const hs = rtm.outlineHeadings(pane);
    if (!hs.length) return;
    const root = rtm.outlineRoot(pane);
    const top = root === document ? 0 : root.getBoundingClientRect().top;
    const line = top + Math.max(60, (root === document ? innerHeight : root.clientHeight * _zoomOf(root)) * 0.2);   // window px (#wi264)
    let cur = hs[0];
    for (const h of hs) { if (h.getBoundingClientRect().top <= line) cur = h; else break; }
    rtm.markOutline(cur.id);
  };
  // IntersectionObserver fires when a heading crosses the top fifth of the window; each event recomputes the current heading
  const observe = () => {
    io?.disconnect();
    const hs = rtm.outlineHeadings(pane);
    if (!hs.length) { if (!stopped && tries++ < 30) raf = requestAnimationFrame(observe); return; }   // the page has not drawn its text yet
    io = new IntersectionObserver(update, { rootMargin: "0px 0px -80% 0px", threshold: [0, 1] });
    hs.forEach((h) => io.observe(h));
    update();
  };
  // the text is drawn again (an edit): watch the new heading elements
  const container = rtm.outlineRoot(pane);
  mo = new MutationObserver(() => { cancelAnimationFrame(raf); raf = requestAnimationFrame(observe); });
  mo.observe(container === document ? document.body : container, { childList: true, subtree: true });
  observe();
  rtm.outlineWatch = { stop() { stopped = true; cancelAnimationFrame(raf); io?.disconnect(); mo?.disconnect(); } };
};

// Calendar (#wi259): the timeline scrolls sideways without end and a bar's edges or middle drag its dates. Roadmap.razor hands its scroller over once (rmWatch);
// near an edge the script asks for more columns (Extend), and once a scroll settles says which days are in view (Seen, days from the window's start).
// The timeline sits right of the sticky items column, so scrollLeft is the timeline's own offset; data-pd on the grid is its pixels a day.
rtm.rmWatch = function (el, dotnet, px) {
  if (!el) return;
  el._rm = dotnet;
  el.scrollLeft = px;
  if (el._rmOn) return;
  el._rmOn = true;
  let settle = 0, asking = false;
  el.addEventListener("scroll", () => {
    const room = el.clientWidth / 2, left = el.scrollLeft < room, right = el.scrollWidth - el.scrollLeft - el.clientWidth < room;
    if (!asking && (left || right)) {
      asking = true;
      Promise.resolve(el._rm.invokeMethodAsync("Extend", left ? -1 : 1)).catch(() => { }).finally(() => { asking = false; });
    }
    clearTimeout(settle);
    settle = setTimeout(() => {
      const pd = parseFloat(el.querySelector(".rm-grid")?.dataset.pd) || 1, lw = el.querySelector(".rm-left")?.offsetWidth ?? 0;
      el._rm.invokeMethodAsync("Seen", Math.floor(el.scrollLeft / pd), Math.floor((el.scrollLeft + el.clientWidth - lw - 1) / pd))?.catch?.(() => { });
    }, 150);
  }, { passive: true });
  // #n1022: Ctrl+wheel is the calendar's resolution, not the browser's zoom (only Ctrl +/- zooms): up is finer, down coarser. It says where the view is (its scroll, its width
  // right of the items column); .NET keeps the today line where it is on screen, or the view's centre when today is out of view (#n1048)
  let acc = 0;
  el.addEventListener("wheel", (e) => {
    if (!e.ctrlKey) return;
    e.preventDefault();
    acc += e.deltaY;
    if (Math.abs(acc) < 50) return;
    const dir = acc < 0 ? 1 : -1;
    acc = 0;
    const lw = el.querySelector(".rm-left")?.offsetWidth ?? 0;
    el._rm.invokeMethodAsync("WheelScale", dir, el.scrollLeft, el.clientWidth - lw)?.catch?.(() => { });
  }, { passive: false });
};
// #n1022: the owner zooms the UI with Ctrl +/- (and Ctrl+0) only; Ctrl+wheel anywhere is not the browser's zoom
addEventListener("wheel", (e) => { if (e.ctrlKey) e.preventDefault(); }, { passive: false });
rtm.rmScrollTo = function (el, px) { if (el) el.scrollLeft = px; };
rtm.rmShift = function (el, px) { if (el) el.scrollLeft += px; };

let _rmDrag = null;      // { bar, scroller, edge: start | end | move, x, pd, x0, d0, days, moved, pointer }
let _rmEatClick = false; // the click after a drag (or a cancelled one) is no click on the bar
/** Places the dragged bar <n> days on (the edge never past the other end) and answers the days it took. */
function _rmPlace(d, n) {
  let x = d.x0, w = d.d0;
  if (d.edge === "start") { n = Math.min(n, d.d0 - 1); x += n; w -= n; }
  else if (d.edge === "end") { n = Math.max(n, 1 - d.d0); w += n; }
  else x += n;
  d.bar.style.setProperty("--x", x);
  d.bar.style.setProperty("--d", w);
  return n;
}
document.addEventListener("pointerdown", (e) => {
  if (e.button !== 0 || e.shiftKey || e.ctrlKey || e.metaKey || e.altKey) return;   // a modified click is the bar's select click (#wi253)
  const bar = e.target.closest?.(".rm-bar[data-id], .rm-ms[data-id]"), scroller = bar?.closest(".rm-scroll");   // #wi274: a milestone's diamond moves as a bar's middle does
  if (!bar || !scroller?._rm) return;
  _rmDrag = { bar, scroller, edge: (bar.classList.contains("rm-bar") && e.target.closest(".rm-grip")?.dataset.edge) || "move", x: e.clientX, pd: (parseFloat(bar.closest(".rm-grid").dataset.pd) || 1) * _zoomOf(bar),   // #wi264: a day in window px
    x0: +bar.dataset.x, d0: +bar.dataset.d, days: 0, moved: false, pointer: e.pointerId };
});
document.addEventListener("pointermove", (e) => {
  const d = _rmDrag;
  if (!d || e.pointerId !== d.pointer) return;
  const dx = e.clientX - d.x;
  if (!d.moved && Math.abs(dx) < 4) return;   // a click wobbles a little
  d.moved = true;
  d.days = _rmPlace(d, Math.round(dx / d.pd));
});
document.addEventListener("pointerup", (e) => {
  const d = _rmDrag;
  if (!d || e.pointerId !== d.pointer) return;
  _rmDrag = null;
  if (!d.moved) return;   // a click: the bar's own
  _rmEatClick = true;
  setTimeout(() => { _rmEatClick = false; }, 300);
  if (!d.days) { _rmPlace(d, 0); return; }
  const back = () => { if (+d.bar.dataset.x === d.x0 && +d.bar.dataset.d === d.d0) _rmPlace(d, 0); };   // not drawn anew (the write was refused): back where it was
  Promise.resolve(d.scroller._rm.invokeMethodAsync("BarDragged", +d.bar.dataset.id, d.bar.dataset.root, d.edge, d.days)).then(back, back);
});
addEventListener("keydown", (e) => {
  if (e.key !== "Escape" || !_rmDrag) return;
  const d = _rmDrag;
  _rmDrag = null;
  _rmPlace(d, 0);
  _rmEatClick = true;
  setTimeout(() => { _rmEatClick = false; }, 300);
  e.preventDefault();
  e.stopImmediatePropagation();
}, true);
// #wi256 1.1: the splitter on the items column's right edge (.rm-split in .rm-left): a drag widens the column live (--lw on .rm-grid) between 200px and 900px (and 120px less than the view),
// and hands the width to .NET (ItemsResized) on release, which keeps it with the view options. A double click gives the default back; Left / Right move it 32px.
let _rmSplit = null;   // { el, grid, scroller, x, w0, w, lo, hi, moved, pointer }
function _rmWidth(d, w) {
  d.w = Math.round(Math.min(d.hi, Math.max(d.lo, w)));
  d.grid.style.setProperty("--lw", d.w + "px");
  d.el.setAttribute("aria-valuenow", d.w);
}
function _rmSplitOf(el, x, pointer) {
  const scroller = el.closest(".rm-scroll"), grid = scroller?.querySelector(".rm-grid");
  if (!scroller?._rm || !grid) return null;
  return { el, grid, scroller, x, w0: scroller.querySelector(".rm-left")?.offsetWidth ?? 340, lo: 200, hi: Math.max(200, Math.min(900, scroller.clientWidth - 120)), moved: false, pointer };
}
document.addEventListener("pointerdown", (e) => {
  const el = e.button === 0 && e.target.closest?.(".rm-split");
  const d = el && _rmSplitOf(el, e.clientX, e.pointerId);
  if (!d) return;
  e.preventDefault();
  el.focus();
  el.setPointerCapture?.(e.pointerId);
  _rmSplit = d;
  el.classList.add("dragging");
  document.body.classList.add("is-splitting");
});
document.addEventListener("pointermove", (e) => {
  const d = _rmSplit;
  if (!d || e.pointerId !== d.pointer) return;
  d.moved = true;
  _rmWidth(d, d.w0 + e.clientX - d.x);
});
function _rmEndSplit(e) {
  const d = _rmSplit;
  if (!d || e.pointerId !== d.pointer) return;
  _rmSplit = null;
  d.el.classList.remove("dragging");
  document.body.classList.remove("is-splitting");
  if (!d.moved) return;
  _rmEatClick = true;
  setTimeout(() => { _rmEatClick = false; }, 300);
  Promise.resolve(d.scroller._rm.invokeMethodAsync("ItemsResized", d.w)).catch(() => { });
}
document.addEventListener("pointerup", _rmEndSplit);
document.addEventListener("pointercancel", _rmEndSplit);
document.addEventListener("dblclick", (e) => {
  const el = e.target.closest?.(".rm-split"), d = el && _rmSplitOf(el, 0, 0);
  if (!d) return;
  d.grid.style.removeProperty("--lw");
  el.setAttribute("aria-valuenow", 340);
  Promise.resolve(d.scroller._rm.invokeMethodAsync("ItemsResized", null)).catch(() => { });
});
addEventListener("keydown", (e) => {
  const el = e.target.closest?.(".rm-split");
  if (!el || e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || (e.key !== "ArrowLeft" && e.key !== "ArrowRight")) return;
  const d = _rmSplitOf(el, 0, 0);
  if (!d) return;
  e.preventDefault(); e.stopImmediatePropagation();
  _rmWidth(d, d.w0 + (e.key === "ArrowLeft" ? -32 : 32));
  Promise.resolve(d.scroller._rm.invokeMethodAsync("ItemsResized", d.w)).catch(() => { });
}, true);
addEventListener("click", (e) => {
  if (!_rmEatClick) return;
  _rmEatClick = false;
  e.preventDefault();
  e.stopImmediatePropagation();
}, true);

// Work item page (#wi252): the side menu's Details section folds while the top of the feed is out of view. One call to the page when that changes.
rtm.watchFeedTop = function (el, dotnet) {
  if (!el) return;
  el._feedTop?.disconnect();
  let away = false;
  const io = new IntersectionObserver((entries) => {
    if (!el.isConnected) { io.disconnect(); return; }   // the page went (or drew another item): its observer stops
    const now = !entries[entries.length - 1].isIntersecting;
    if (now === away) return;
    away = now;
    dotnet.invokeMethodAsync("FeedTopChanged", now).catch(() => io.disconnect());
  });
  io.observe(el);
  el._feedTop = io;
};

// Page errors (#wi178): a script error or an unhandled promise rejection is handed to the app (PageErrors.Report), which logs it at Warning, at most 20 a minute.
// Until Blazor can take a call the errors wait in a short queue; a failed hand-over is dropped, never reported again (it would only be a new error to report).
(function () {
  const pending = [];
  let retry = 0, sending = false;
  const hand = (e) => {
    try { return window.DotNet.invokeMethodAsync("TaskManager", "Report", e.message, e.source, e.line, e.column, e.stack).then(() => true, () => false); }
    catch (_) { return Promise.resolve(false); }
  };
  const flush = async () => {
    if (sending) return;
    sending = true;
    while (pending.length) {
      if (!(await hand(pending[0]))) { if (++retry > 20) { pending.length = 0; retry = 0; } else setTimeout(flush, 1000); break; }
      retry = 0; pending.shift();
    }
    sending = false;
  };
  const report = (message, source, line, column, stack) => {
    if (pending.length < 20) pending.push({ message: String(message ?? ""), source: String(source ?? ""), line: line | 0, column: column | 0, stack: String(stack ?? "") });
    flush();
  };
  window.addEventListener("error", (ev) => report(ev.message, ev.filename, ev.lineno, ev.colno, ev.error && ev.error.stack));
  window.addEventListener("unhandledrejection", (ev) => {
    const r = ev.reason;
    report("Unhandled promise rejection: " + (r && r.message ? r.message : r), "", 0, 0, r && r.stack);
  });
  // The framework's error bar (index.html): Dismiss hides it, Reload reloads the page.
  document.addEventListener("click", (ev) => { if (ev.target.closest && ev.target.closest("#blazor-error-ui .dismiss")) document.getElementById("blazor-error-ui").style.display = "none"; });
})();

// #wi255 1.18: hints, not tooltips. A control's data-hint shows in the hints footer (#wi266: MainLayout footer.hint-bar, absent while "Show hints" is off) while the pointer is over it or it holds the keyboard focus,
// the hovered one first; leaving clears it. One delegated listener on the document, no call to .NET per hover.
(() => {
  let hovered = null, focused = null;
  const at = (t) => t?.closest?.("[data-hint]") ?? null;
  const show = () => {
    const slot = document.querySelector("footer.hint-bar");
    if (!slot) return;
    const el = hovered?.isConnected ? hovered : focused?.isConnected ? focused : null;
    slot.textContent = el?.getAttribute("data-hint") ?? "";
  };
  const adopt = (t) => {   // a title in markup that is not ours (Radzen's filter buttons) becomes a hint before the browser shows it as a tooltip
    const el = t?.closest?.("[title]");
    if (el) { el.setAttribute("data-hint", el.getAttribute("title")); el.removeAttribute("title"); }
  };
  document.addEventListener("mouseover", (e) => { adopt(e.target); hovered = at(e.target); show(); });
  document.addEventListener("mouseout", (e) => { hovered = at(e.relatedTarget); show(); });
  document.addEventListener("focusin", (e) => { adopt(e.target); focused = at(e.target); show(); });
  document.addEventListener("focusout", (e) => { focused = at(e.relatedTarget); show(); });
})();
