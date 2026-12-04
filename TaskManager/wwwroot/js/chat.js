// The chat panel's column, prompt strip and overlay (#wi247 C6, plan 2.7). Blazor draws them (PromptStrip, ChatOverlay); this file only measures and scrolls:
//  - the strip's dots sit where their prompts are in the column (by the column's scroll height), again whenever the column changes or is resized;
//  - while a turn runs (the column shows its status line) the column follows the newest bubble, unless the owner has scrolled up;
//  - a dot's click (or the overlay's Jump) scrolls the column to that prompt;
//  - in the overlay, Esc closes it and the divider is dragged (or moved with the arrow keys) to size the prompts list; its height is kept per computer (ChatOverlay.SplitChanged).
window.rtmChat = (() => {
  // the column of the chat holding el; from the side menu's prompts filter (#wi255 1.2), the tracked chat pane's
  const columnOf = (el) => el?.closest?.(".chat-main")?.querySelector(".chat-turns")
    ?? (el?.closest?.("nav.side") ? document.querySelector("main.panes > section.pane.active .chat-turns") ?? document.querySelector("main > .chat-pane .chat-turns") : null);
  const turnsOf = (col) => [...col.querySelectorAll(":scope > .chat-turn")];
  const watched = new WeakSet();

  /** Each dot at its prompt's place in the column. */
  function place(col) {
    const strip = col.closest(".chat-main")?.querySelector(".prompt-strip");
    if (!strip) return;
    const turns = turnsOf(col), h = Math.max(1, col.scrollHeight);
    strip.querySelectorAll(".strip-dot").forEach((dot, i) => {
      const t = turns[i];
      if (!t) return;
      const p = Math.min(100, (100 * t.offsetTop) / h);
      dot.style.top = `min(${p.toFixed(1)}%, calc(100% - 14px))`;
    });
  }

  /** The column follows its newest bubble while a turn runs, unless the owner scrolled up (then it stays where they are until they scroll back down). */
  function watch(col) {
    if (watched.has(col)) return;
    watched.add(col);
    col._pinned = true;
    // scrolling up lets go of the end, reaching the end takes it again; a scroll down short of the end (the column's own, as bubbles keep coming) changes nothing
    let last = col.scrollTop;
    col.addEventListener("scroll", () => {
      const top = col.scrollTop;
      if (top + col.clientHeight >= col.scrollHeight - 30) col._pinned = true;
      else if (top < last) col._pinned = false;
      last = top;
    }, { passive: true });
    let queued = false;
    const changed = () => {
      if (queued) return;
      queued = true;
      requestAnimationFrame(() => {
        queued = false;
        if (!col.isConnected) return;
        // a turn runs while its status line shows; the renders that end it (often with its last bubble) are followed for a second more.
        // Any other change (a filter, a stored chat, a resize) only notes whether the column is now at its end.
        const now = performance.now();
        if (col.querySelector(":scope > .chat-status")) col._followUntil = now + 1000;
        if (now < (col._followUntil ?? 0)) { if (col._pinned) col.scrollTop = col.scrollHeight; }
        else col._pinned = col.scrollTop + col.clientHeight >= col.scrollHeight - 30;
        place(col);
      });
    };
    new MutationObserver(changed).observe(col, { childList: true, subtree: true, characterData: true });
    new ResizeObserver(changed).observe(col);
  }

  /** Esc closes the overlay (an open menu in it closes first, as app.js does); the divider sizes its prompts list. */
  function overlay(el, dotnet) {
    if (el._rtm) { el._rtm.dotnet = dotnet; return; }
    const state = el._rtm = { dotnet };
    const sel = () => el.querySelector(".ov-sel"), split = () => el.querySelector("[data-chat-split]");
    const limits = () => [60, Math.max(60, el.clientHeight - 200)];
    const set = (px) => {
      const [min, max] = limits();
      const h = Math.round(Math.min(max, Math.max(min, px)));
      el.style.setProperty("--ov-sel-h", h + "px");
      sync();
      return h;
    };
    const sync = () => {
      const s = split(), [min, max] = limits();
      if (!s) return;
      s.setAttribute("aria-valuenow", Math.round(sel()?.getBoundingClientRect().height ?? 0));
      s.setAttribute("aria-valuemin", min); s.setAttribute("aria-valuemax", max);
    };
    const save = (px) => state.dotnet.invokeMethodAsync("SplitChanged", px).catch(() => { });
    const reset = () => { el.style.removeProperty("--ov-sel-h"); sync(); save(null); };
    let saveTimer = 0;
    sync();
    el.addEventListener("keydown", (e) => {
      if (e.key === "Escape" && !document.querySelector(".menu-pop")) {
        e.preventDefault();
        const back = el.closest(".chat-main")?.querySelector(".strip-open");
        state.dotnet.invokeMethodAsync("CloseOverlay").then(() => back?.focus()).catch(() => { });
        return;
      }
      if (!e.target.closest("[data-chat-split]") || e.altKey || e.ctrlKey || e.metaKey) return;
      if (e.key === "Enter") { e.preventDefault(); reset(); }
      else if (e.key === "ArrowUp" || e.key === "ArrowDown") {
        e.preventDefault();
        const h = set((sel()?.getBoundingClientRect().height ?? 0) + (e.key === "ArrowDown" ? 32 : -32));
        clearTimeout(saveTimer); saveTimer = setTimeout(() => save(h), 400);
      }
    });
    el.addEventListener("dblclick", (e) => { if (e.target.closest("[data-chat-split]")) reset(); });
    el.addEventListener("pointerdown", (e) => {
      const s = e.button === 0 && e.target.closest("[data-chat-split]");
      if (!s) return;
      e.preventDefault();
      s.focus();
      s.setPointerCapture?.(e.pointerId);
      const y = e.clientY, start = sel()?.getBoundingClientRect().height ?? 0;
      let h = start;
      s.classList.add("dragging");
      const move = (m) => { if (m.pointerId === e.pointerId) h = set(start + m.clientY - y); };
      const end = (u) => {
        if (u.pointerId !== e.pointerId) return;
        s.removeEventListener("pointermove", move); s.removeEventListener("pointerup", end); s.removeEventListener("pointercancel", end);
        s.classList.remove("dragging");
        if (h !== start) save(h);
      };
      s.addEventListener("pointermove", move); s.addEventListener("pointerup", end); s.addEventListener("pointercancel", end);
    });
  }

  // The last click anywhere: on a link (a link in a reply is followed, it does not open the reply's menu too), and its count (2 and 3: a double or triple click selects text).
  let linkClicked = false, clickCount = 1;
  document.addEventListener("click", (e) => { linkClicked = !!e.target.closest?.("a[href]"); clickCount = e.detail; }, true);

  return {
    /**
     * Whether the click just made on a reply or event bubble is not meant to open its menu: it hit a link, it ended a text selection inside the bubble, or it was the first
     * click of a double / triple click (asked after the time a second click takes; a selection made by the drag or the double click is there by then).
     */
    async ignoresClick(el) {
      await new Promise((resolve) => setTimeout(resolve, 300));
      const s = getSelection();
      return linkClicked || clickCount > 1 || !!(s && !s.isCollapsed && (el.contains(s.anchorNode) || el.contains(s.focusNode)));
    },
    /** Called after each render of the strip: places its dots and starts following its column. */
    strip(el) {
      const col = columnOf(el);
      if (!col) return;
      watch(col);
      place(col);
    },
    /** Scrolls the column holding el to its i-th prompt (0-based, as the column draws them) and briefly marks it. */
    jump(el, i) {
      const col = columnOf(el), t = col && turnsOf(col)[i];
      if (!t) return;
      col.scrollTo({ top: Math.max(0, t.offsetTop - 4), behavior: "smooth" });
      const prompt = t.querySelector(".chat-prompt");
      if (prompt) {
        prompt.classList.remove("jumped"); void prompt.offsetWidth; prompt.classList.add("jumped");
        setTimeout(() => prompt.classList.remove("jumped"), 1500);
      }
    },
    overlay,
  };
})();
