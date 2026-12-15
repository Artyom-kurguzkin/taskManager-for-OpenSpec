// #wi255 #n982: runs wwwroot/js/app.js over a small fake DOM and presses one key on one element, to see who gets it.
// node keys-harness.js <app.js> <scenario>: prints { menu: [keys the menu list got], board: [keys re-sent to the board's wrapper] } as JSON.
// The DOM: two panes, the board (pane 1, a selected card) and the chat settings page (pane 2, a MenuList and a checkbox); a 1-pane layout is a plain <main>.
"use strict";
const fs = require("fs");
const [appPath, scenario] = process.argv.slice(2);

function splitTop(sel) {   // on commas outside () and []
  const out = []; let depth = 0, cur = "";
  for (const c of sel) { if (c === "(" || c === "[") depth++; if (c === ")" || c === "]") depth--; if (c === "," && !depth) { out.push(cur); cur = ""; } else cur += c; }
  out.push(cur); return out.map(s => s.trim()).filter(Boolean);
}
function tokens(sel) {     // compounds and the > combinator, split on spaces outside () and []
  const out = []; let depth = 0, cur = "";
  for (const c of sel.replace(/\s*>\s*/g, " > ")) { if (c === "(" || c === "[") depth++; if (c === ")" || c === "]") depth--; if (c === " " && !depth) { if (cur) out.push(cur); cur = ""; } else cur += c; }
  if (cur) out.push(cur); return out;
}
function matchCompound(el, s) {
  let rest = s;
  const tag = /^([a-zA-Z*][\w-]*)/.exec(rest);
  if (tag) { if (tag[1] !== "*" && tag[1].toLowerCase() !== el.localName) return false; rest = rest.slice(tag[1].length); }
  while (rest) {
    let m;
    if ((m = /^\.([\w-]+)/.exec(rest))) { if (!el.classList.contains(m[1])) return false; }
    else if ((m = /^#([\w-]+)/.exec(rest))) { if (el.getAttribute("id") !== m[1]) return false; }
    else if ((m = /^\[([\w-]+)(?:=(?:'([^']*)'|"([^"]*)"|([^\]]*)))?\]/.exec(rest))) {
      if (!el.hasAttribute(m[1])) return false;
      const v = m[2] ?? m[3] ?? m[4];
      if (v !== undefined && el.getAttribute(m[1]) !== v) return false;
    }
    else if ((m = /^:not\(((?:[^()]|\([^()]*\))*)\)/.exec(rest))) { if (el.matches(m[1])) return false; }
    else if ((m = /^:scope/.exec(rest))) { }
    else return false;   // an unknown pseudo-class: no match
    rest = rest.slice(m[0].length);
  }
  return true;
}
function matchComplex(el, sel) {
  const t = tokens(sel);
  const at = (e, i) => {   // e matches t[i], and what is left of it matches e's ancestors
    if (!e || !matchCompound(e, t[i])) return false;
    if (i === 0) return true;
    if (t[i - 1] === ">") return at(e.parentElement, i - 2);
    for (let a = e.parentElement; a; a = a.parentElement) if (at(a, i - 1)) return true;
    return false;
  };
  return at(el, t.length - 1);
}

class El {
  constructor(tag, attrs = {}, kids = []) {
    this.localName = tag; this.tagName = tag.toUpperCase(); this.attrs = new Map(Object.entries(attrs)); this.parentElement = null; this.children = [];
    this.listeners = []; this.got = []; this.rect = null; this.style = { props: {}, setProperty(k, v) { this.props[k] = String(v); }, removeProperty(k) { delete this.props[k]; }, getPropertyValue(k) { return this.props[k] ?? ""; } };
    const name = (k) => "data-" + k.replace(/[A-Z]/g, c => "-" + c.toLowerCase());
    this.dataset = new Proxy({}, { get: (_, k) => this.attrs.get(name(String(k))), set: (_, k, v) => (this.attrs.set(name(String(k)), String(v)), true) });
    kids.forEach(k => this.append(k));
  }
  append(k) { k.parentElement = this; this.children.push(k); return k; }
  appendChild(k) { return this.append(k); }
  get classList() { const s = new Set((this.attrs.get("class") ?? "").split(/\s+/).filter(Boolean)); return { contains: c => s.has(c), add() { }, remove() { }, toggle() { } }; }
  get type() { return this.attrs.get("type") ?? "text"; }
  get isConnected() { return true; }
  getAttribute(n) { return this.attrs.has(n) ? this.attrs.get(n) : null; }
  hasAttribute(n) { return this.attrs.has(n); }
  setAttribute(n, v) { this.attrs.set(n, String(v)); }
  removeAttribute(n) { this.attrs.delete(n); }
  matches(sel) { return splitTop(sel).some(s => matchComplex(this, s)); }
  closest(sel) { for (let e = this; e; e = e.parentElement) if (e.matches(sel)) return e; return null; }
  *walk() { for (const c of this.children) { yield c; yield* c.walk(); } }
  querySelectorAll(sel) { return [...this.walk()].filter(e => e.matches(sel)); }
  querySelector(sel) { return this.querySelectorAll(sel)[0] ?? null; }
  contains(o) { for (let e = o; e; e = e.parentElement) if (e === this) return true; return false; }
  addEventListener(type, f, o) { this.listeners.push({ type, f, capture: o === true || !!o?.capture }); }
  removeEventListener() { }
  dispatchEvent(ev) { this.got.push(ev.key ? ev.key + (ev.altKey ? "+alt" : "") + (ev.shiftKey ? "+shift" : "") : ev.type + (ev.ctrlKey ? "+ctrl" : "") + (ev.shiftKey ? "+shift" : "")); return true; }   // a key by its name (and its Alt / Shift), a click by its modifiers
  getBoundingClientRect() { return this.rect ?? { top: 0, left: 0, right: 0, bottom: 0, width: 0, height: 0 }; }
  focus() { document.activeElement = this; }
  blur() { }
}
const h = (tag, attrs, ...kids) => new El(tag, attrs ?? {}, kids);

const winListeners = [], docListeners = [];
const html = h("html"), body = html.append(h("body"));
globalThis.window = globalThis;
globalThis.addEventListener = (type, f, o) => winListeners.push({ type, f, capture: o === true || !!o?.capture });
globalThis.removeEventListener = () => { };
globalThis.document = {
  documentElement: html, body, activeElement: body,
  addEventListener: (type, f, o) => docListeners.push({ type, f, capture: o === true || !!o?.capture }), removeEventListener() { },
  querySelector: s => html.matches(s) ? html : html.querySelector(s), querySelectorAll: s => html.querySelectorAll(s),
  getElementById: id => html.querySelector("#" + id),
  elementFromPoint: (x, y) => [...html.walk()].find(e => e.rect && x >= e.rect.left && x < e.rect.right && y >= e.rect.top && y < e.rect.bottom) ?? null, createElement: t => h(t), hasFocus: () => true,
};
for (const n of ["MutationObserver", "ResizeObserver", "IntersectionObserver"]) globalThis[n] = class { observe() { } disconnect() { } unobserve() { } };
globalThis.MouseEvent = class { constructor(type, init) { Object.assign(this, init); this.type = type; } };
globalThis.scrollX = globalThis.scrollY = 0;
globalThis.KeyboardEvent = class { constructor(type, init) { Object.assign(this, init); this.type = type; } };
globalThis.matchMedia = () => ({ matches: false, addEventListener() { }, addListener() { } });
globalThis.localStorage = { getItem: () => null, setItem() { }, removeItem() { } };
globalThis.requestAnimationFrame = () => 0;
globalThis.getComputedStyle = () => ({ position: "static", overflowY: "visible", getPropertyValue: () => "" });
globalThis.location = { pathname: "/" };
globalThis.history = { back() { } };
globalThis.rtmTheme = { apply() { } };
globalThis.innerHeight = 800; globalThis.innerWidth = 1200;

new Function(fs.readFileSync(appPath, "utf8"))();

// #wi284: the side menu's letter labels. A nav.side with three entries (New work item n, Settings se, sort by so, the last inside a .field: its label is a span, the button is the field's), and a
// second pane (not active) with one more (zz). Presses the letters of the scenario; prints { calls: [the calls to .NET], clicks: { n, se, so, zz: the clicks each got } }.
if (scenario.startsWith("menukey-")) {
  const calls = [];
  rtm.watchPanes({ invokeMethodAsync: (m, ...a) => { calls.push([m, ...a]); return Promise.resolve(); } });
  const label = (key) => { const l = h("span", { class: "menu-key", "data-menu-key": key }); l.getClientRects = () => [1]; return l; };
  const entry = (key) => { const b = h("button", { type: "button" }, label(key)); b.click = () => b.got.push("click"); return b; };
  const n = entry("n"), se = entry("se"), zz = entry("zz");
  const so = h("button", { type: "button" }); so.click = () => so.got.push("click");
  const field = h("div", { class: "field" }, h("label", {}, label("so")), so);
  const box = h("input", { type: "text" });
  const pane1 = h("section", { class: "pane active", "data-pane": "1" }, box), pane2 = h("section", { class: "pane", "data-pane": "2" }, zz);
  // #wi284 1.11: a Details row (.kv: the label holds the key, the row's first button is the dropdown), and the chat filter's search box
  const kvButton = h("button", { type: "button" }); kvButton.click = () => kvButton.got.push("click");
  const kvRow = h("div", { class: "kv" }, h("label", {}, label("fe")), h("span", { class: "chip" }), kvButton);
  const searchBox = h("input", { type: "search" }); searchBox.click = () => searchBox.got.push("click");
  const searchRow = h("div", { class: "ov-search-row" }, searchBox, label("sx"));
  body.append(h("nav", { class: "side" }, n, se, field, kvRow, searchRow)); body.append(h("main", { class: "panes" }, pane1, pane2));
  const press = (key, target) => { const e = { type: "keydown", key, code: "Key" + key.toUpperCase(), target: target ?? body, isTrusted: true, ctrlKey: false, altKey: false, shiftKey: false, metaKey: false, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, stopPropagation() { }, stopImmediatePropagation() { } }; for (const l of [...winListeners, ...docListeners]) if (l.type === "keydown" && l.capture) l.f(e); };
  if (scenario === "menukey-pick") { press("n"); press("s"); press("e"); press("s"); press("o"); }       // n; se; so (the field's button)
  if (scenario === "menukey-field") { press("n", box); press("s", box); press("e", box); }               // the cursor is in a text box: typed letters are the box's
  if (scenario === "menukey-off") { rtm.setMenuLabels(false); press("n"); rtm.setMenuLabels(true); press("n"); }
  if (scenario === "menukey-popup") { body.append(h("div", { class: "menu-backdrop" })); press("n"); }    // a popup list is open: its own keys
  if (scenario === "menukey-pane") { press("z"); press("z"); }
  if (scenario === "menukey-row") { press("f"); press("e"); press("s"); press("x"); }   // fe: the row's button; sx: the search box takes the cursor, no click
  setTimeout(() => { process.stdout.write(JSON.stringify({ calls, clicks: { n: n.got, se: se.got, so: so.got, zz: zz.got, fe: kvButton.got, sx: searchBox.got }, focused: document.activeElement === searchBox })); process.exit(0); }, 100);
  return;
}

// #wi259: the calendar (rtm.rmWatch): a bar dragged by a grip or its middle, Esc, plain and modified clicks, and a sideways scroll. 26px a day; the bar starts on day 10, five days long.
// Prints { calls: [the calls to .NET], clicks: [the clicks the bar got], during: { x, d } after the last move, after: { x, d } at the end }.
if (scenario.startsWith("rm-")) {
  const calls = [];
  const dotnet = { invokeMethodAsync: (m, ...a) => { calls.push([m, ...a]); return Promise.resolve(); } };
  const grip = (edge) => h("span", { class: "rm-grip", "data-edge": edge });
  const title = h("span", { class: "rm-bt" });
  const bar = h("button", { type: "button", class: "rm-bar", "data-id": "7", "data-root": "R", "data-x": "10", "data-d": "5" }, grip("start"), title, grip("end"));
  bar.style.props["--x"] = "10"; bar.style.props["--d"] = "5";
  const clicks = [];
  bar.addEventListener("click", (e) => clicks.push("click" + (e.ctrlKey ? "+ctrl" : "") + (e.shiftKey ? "+shift" : "")));   // Blazor's @onclick on the bar
  // #wi274: a milestone's diamond (no grips) on day 12; rm-drag-ms drags it
  const msTitle = h("span", { class: "rm-bt" });
  const ms = h("button", { type: "button", class: "rm-ms", "data-id": "8", "data-root": "R", "data-x": "12", "data-d": "1" }, msTitle);
  ms.style.props["--x"] = "12";
  ms.addEventListener("click", () => clicks.push("ms-click"));
  // #n1179: a second milestone due the same day (x=12), in its own row: pressing it drags it, not the first
  const msTitle2 = h("span", { class: "rm-bt" });
  const ms2 = h("button", { type: "button", class: "rm-ms", "data-id": "9", "data-root": "R", "data-x": "12", "data-d": "1" }, msTitle2);
  ms2.style.props["--x"] = "12";
  ms2.addEventListener("click", () => clicks.push("ms2-click"));
  const left = h("div", { class: "rm-left" }); left.offsetWidth = 300;
  const split = h("div", { class: "rm-split", "data-rm-split": "", tabindex: "0" }); left.append(split);   // #wi256: the items column's splitter, on its right edge
  const grid = h("div", { class: "rm-grid", "data-pd": "26" }, left, h("div", { class: "rm-right" }, h("div", { class: "rm-trow" }, bar), h("div", { class: "rm-trow" }, ms), h("div", { class: "rm-trow" }, ms2)));
  const scroller = h("div", { class: "rm-scroll" }, grid);
  Object.assign(scroller, { scrollLeft: 0, scrollWidth: 5000, clientWidth: 1000 });
  body.append(h("main", {}, h("div", { class: "rm" }, scroller)));
  rtm.rmWatch(scroller, dotnet, 0);
  // an event through window and document capture, the element path both ways, then document and window bubble
  const fire = (type, target, init = {}) => {
    const path = []; for (let e = target; e; e = e.parentElement) path.unshift(e);
    let stopped = false, now = false;
    const ev = { type, target, isTrusted: true, button: 0, pointerId: 1, clientX: 0, clientY: 0, ctrlKey: false, shiftKey: false, altKey: false, metaKey: false, defaultPrevented: false, ...init,
      preventDefault() { this.defaultPrevented = true; }, stopPropagation() { stopped = true; }, stopImmediatePropagation() { stopped = now = true; } };
    const run = (ls, capture) => { for (const l of ls) { if (now) return; if (l.type === type && l.capture === capture) l.f(ev); } };
    const steps = [() => run(winListeners, true), () => run(docListeners, true), ...path.map(e => () => run(e.listeners, true)),
      ...path.slice().reverse().map(e => () => run(e.listeners, false)), () => run(docListeners, false), () => run(winListeners, false)];
    for (const s of steps) { if (stopped) break; s(); }
    return ev;
  };
  const subject = scenario === "rm-drag-ms" ? ms : scenario === "rm-drag-ms-same-day" ? ms2 : bar;
  const at = () => ({ x: subject.style.props["--x"], d: subject.style.props["--d"] });
  let during = null;
  const drag = (target, moves, esc) => {
    fire("pointerdown", target, { clientX: 100 });
    for (const x of moves) fire("pointermove", target, { clientX: x });
    during = at();
    if (esc) fire("keydown", body, { key: "Escape" });
    fire("pointerup", target, { clientX: moves[moves.length - 1] });
    fire("click", target, { clientX: moves[moves.length - 1] });
  };
  if (scenario === "rm-drag-end") drag(bar.children[2], [130, 152]);
  if (scenario === "rm-drag-move") drag(title, [150, 204]);
  if (scenario === "rm-drag-ms-same-day") { drag(msTitle2, [130, 152]); calls.push(["first-ms-at", ms.style.props["--x"]]); }
  if (scenario === "rm-drag-ms") drag(msTitle, [130, 152]);   // #wi274: the diamond moved 52px, two days on
  if (scenario === "rm-drag-esc") drag(bar.children[0], [80, 48], true);
  if (scenario === "rm-click") for (const m of [{}, { ctrlKey: true }, { shiftKey: true }]) {
    fire("pointerdown", title, { clientX: 100, ...m }); fire("pointermove", title, { clientX: 101, ...m }); fire("pointerup", title, { clientX: 101, ...m }); fire("click", title, { clientX: 101, ...m });
  }
  if (scenario === "rm-scroll") { scroller.scrollLeft = 4300; fire("scroll", scroller); }
  if (scenario === "rm-wheel") {   // #n1022: Ctrl+wheel with the timeline scrolled 1000px (its view is 700px wide: 1000px less the 300px items column); then a plain wheel, the browser's
    scroller.scrollLeft = 1000;
    for (const init of [{ ctrlKey: true, deltaY: 100 }, { ctrlKey: true, deltaY: -100 }, { deltaY: 100 }]) calls.push(["prevented", fire("wheel", title, { clientX: 500, ...init }).defaultPrevented]);
  }
  if (scenario.startsWith("rm-split")) {   // #wi256 1.1: the column is 300px, the view 1000px wide; the splitter pressed at x=300
    const to = { "rm-split-drag": 460, "rm-split-max": 1500, "rm-split-min": -100 }[scenario];
    if (to !== undefined) {
      fire("pointerdown", split, { clientX: 300 }); fire("pointermove", split, { clientX: to });
      during = grid.style.props["--lw"];
      fire("pointerup", split, { clientX: to });
    }
    if (scenario === "rm-split-reset") fire("dblclick", split);
    if (scenario === "rm-split-key") fire("keydown", split, { key: "ArrowRight" });
  }
  setTimeout(() => { process.stdout.write(JSON.stringify({ calls, clicks, during, after: at() })); process.exit(0); }, 400);
  return;
}

// #wi257 1.3: the shortcuts map. rtm.setShortcuts rebinds Close pane to Ctrl+Shift+Q: that chord calls ClosePane, Ctrl+W (the default, now unbound) calls nothing, and Ctrl+N
// (unchanged) still presses the side menu's New work item button. Prints { calls: [the calls to .NET], clicks: [the clicks the button got] }.
if (scenario === "shortcut-rebound") {
  const calls = [];
  rtm.watchPanes({ invokeMethodAsync: (m, ...a) => { calls.push([m, ...a]); return Promise.resolve(); } });
  const add = h("button", { type: "button", "data-ctrl-n": "item" }); add.click = () => add.got.push("click");
  body.append(h("nav", { class: "side" }, add));
  rtm.setShortcuts({ "close-pane": "Ctrl+Shift+Q", "new-entry": "Ctrl+N" });
  const press = (code, mods) => { const e = { type: "keydown", key: code.replace(/^Key/, ""), code, target: body, isTrusted: true, ctrlKey: false, altKey: false, shiftKey: false, metaKey: false, ...mods, preventDefault() { }, stopPropagation() { }, stopImmediatePropagation() { } }; for (const l of [...winListeners, ...docListeners]) if (l.type === "keydown" && l.capture) l.f(e); };
  press("KeyQ", { ctrlKey: true, shiftKey: true }); press("KeyW", { ctrlKey: true }); press("KeyN", { ctrlKey: true });
  process.stdout.write(JSON.stringify({ calls, clicks: add.got }));
  process.exit(0);
}

// The page. data-own markers only name the elements for the scenarios below.
const menuButton = h("button", { type: "button", role: "menuitem", "data-roving": "", tabindex: "0" });
const menuList = h("div", { class: "menu-list", role: "menu" }, menuButton);
const [name, keyArg = "ArrowDown", mods = ""] = scenario.split("|");   // #wi290: "scenario|Key|alt+shift" presses another key
menuList.addEventListener("keydown", (e) => menuList.got.push(e.key));   // MenuList's own @onkeydown (Blazor's handler on the list)
const check = h("input", { type: "checkbox" });
const card = h("div", { class: "card selected" }), field = h("input", { type: "text", class: "pick-filter" }), pill = h("button", { type: "button", class: "pill" });
const wrap = h("div", { class: "board-wrap", tabindex: "0" }, h("section", { class: "col" }, h("div", { class: "lane" }, card, field, pill)));
const filterButton = h("button", { type: "button", class: "flt" });
const boardPane = h("section", { class: "pane", "data-pane": "1" }, filterButton, h("div", { class: "scx" }, wrap));
const settingsPane = h("section", { class: "pane", "data-pane": "2" }, h("div", { class: "sheet chat-settings-page" }, menuList, check));
const rmRow = h("button", { type: "button", class: "rm-lrow rm-row selected", "data-id": "7" });   // #wi256 2.1: a selected row of the calendar
const rm = h("div", { class: "rm" }, h("div", { class: "rm-scroll" }, h("div", { class: "rm-grid" }, h("div", { class: "rm-left" }, rmRow))));
const [layout, target, active] = {
  "menu": ["panes", menuButton, settingsPane],
  "settings-checkbox": ["panes", check, settingsPane],
  "board": ["panes", wrap, boardPane],
  "board-pane": ["panes", boardPane, boardPane],
  "board-filter": ["panes", filterButton, boardPane],
  "body-board-active": ["panes", body, boardPane],
  "body-settings-active": ["panes", body, settingsPane],
  "single-board": ["single", wrap, null],
  "calendar-down": ["calendar", rmRow, null],
  "calendar-right": ["calendar", rmRow, null],
  "board-card": ["panes", card, boardPane],
  "board-field": ["panes", field, boardPane],
  "board-pill": ["panes", pill, boardPane],
  "calendar-row": ["calendar", rmRow, null],
}[name];
if (layout === "calendar") body.append(h("main", {}, rm));
else if (layout === "panes") body.append(h("main", { class: "panes" }, boardPane, settingsPane));
else body.append(h("main", {}, h("div", { class: "scx" }, wrap)));
active?.attrs.set("class", "pane active");
document.activeElement = target;

// Capture: window, document, then the element path; bubble back up. Stopped propagation ends it after the current listener set.
const path = []; for (let e = target; e; e = e.parentElement) path.unshift(e);
let stopped = false, now = false;
const ev = {
  type: "keydown", key: name === "calendar-right" ? "ArrowRight" : keyArg, code: name === "calendar-right" ? "ArrowRight" : keyArg, target, isTrusted: true, ctrlKey: false, altKey: mods.includes("alt"), shiftKey: mods.includes("shift"), metaKey: false, defaultPrevented: false,
  preventDefault() { this.defaultPrevented = true; }, stopPropagation() { stopped = true; }, stopImmediatePropagation() { stopped = now = true; },
};
const run = (ls, capture) => { for (const l of ls) { if (now) return; if (l.type === "keydown" && l.capture === capture) l.f(ev); } };
const steps = [() => run(winListeners, true), () => run(docListeners, true), ...path.map(e => () => run(e.listeners, true)),
  ...path.slice().reverse().map(e => () => run(e.listeners, false)), () => run(docListeners, false), () => run(winListeners, false)];
for (const s of steps) { if (stopped) break; s(); }
process.stdout.write(JSON.stringify({ menu: menuList.got, board: (layout === "calendar" ? rm : wrap).got, aside: globalThis.rtm.keyAside(), prevented: ev.defaultPrevented }));
