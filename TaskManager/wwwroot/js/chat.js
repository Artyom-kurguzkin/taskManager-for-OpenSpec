// The chat panel's column, prompt strip and overlay (#wi247 C6, plan 2.7). Blazor draws them (PromptStrip, ChatOverlay); this file only measures and scrolls:
//  - the strip's dots sit where their prompts are in the column (by the column's scroll height), again whenever the column changes or is resized;
//  - the strip's thumb (the column's scrollbar, #wi255 n1018) sits where the column is scrolled to, again on every scroll;
//  - while a turn runs (the column shows its status line) the column follows the newest bubble, unless the owner has scrolled up;
//  - a dot's click (or the overlay's Jump) scrolls the column to that prompt;
//  - in the overlay (the prompts browser), Esc closes it;
//  - the same strip in a work item's feed (#wi280 G): it stands at the right edge of the pane that scrolls the feed, whose scrollbar is hidden; the dots sit where their entries are, the thumb follows the pane's scroll.
window.rtmChat = (() => {
  // the column of the chat holding el
  const columnOf = (el) => el?.closest?.(".chat-main")?.querySelector(".chat-turns");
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
    thumb(col);
  }

  /** The strip's thumb at the column's scroll position: the column's own scrollbar is hidden (n1018). Nothing to scroll: no thumb. */
  function thumb(col) {
    const el = col.closest(".chat-main")?.querySelector(".prompt-strip .strip-thumb");
    if (!el) return;
    const h = Math.max(1, col.scrollHeight);
    el.hidden = col.scrollHeight <= col.clientHeight + 1;
    el.style.top = `${((100 * col.scrollTop) / h).toFixed(1)}%`;
    el.style.height = `${((100 * col.clientHeight) / h).toFixed(1)}%`;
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
      thumb(col);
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

  /** Esc closes the overlay (an open menu in it closes first, as app.js does); the focus goes to the strip's first dot. */
  function overlay(el, dotnet) {
    if (el._rtm) { el._rtm.dotnet = dotnet; return; }
    const state = el._rtm = { dotnet };
    el.addEventListener("keydown", (e) => {
      if (e.key !== "Escape" || document.querySelector(".menu-pop")) return;
      e.preventDefault();
      const back = el.closest(".chat-main")?.querySelector(".prompt-strip .strip-dot");
      state.dotnet.invokeMethodAsync("CloseOverlay").then(() => back?.focus()).catch(() => { });
    });
  }

  // ── the feed's strip (#wi280 G): the pane that scrolls the feed is the column; its entries are the articles marked data-entry ──
  const feeds = new WeakMap();

  /** The feed strip at the pane's right edge, over its full visible height; each dot at its entry's place in the pane's content; the thumb at the pane's scroll position. */
  function feedPlace(strip, host) {
    // #wi264: the strip is fixed inside a pane that may be zoomed: its top, right and the entries' offsets are in the pane's own px, the rects in window px
    const z = strip.currentCSSZoom || 1;
    const r = host.getBoundingClientRect(), total = Math.max(1, host.scrollHeight), view = host.clientHeight;
    strip.style.top = `${r.top / z + host.clientTop}px`;
    strip.style.height = `${view}px`;
    strip.style.right = `${(document.documentElement.clientWidth - r.right) / z + host.clientLeft}px`;
    strip.querySelectorAll(".strip-dot[data-entry]").forEach((dot) => {
      const entry = host.querySelector(`article[data-entry="${CSS.escape(dot.dataset.entry)}"]`);
      if (!entry) return;
      const p = Math.min(100, (100 * ((entry.getBoundingClientRect().top - r.top) / z - host.clientTop + host.scrollTop)) / total);
      dot.style.top = `min(${p.toFixed(1)}%, calc(100% - 14px))`;
    });
    const thumb = strip.querySelector(".strip-thumb");
    if (thumb) {
      thumb.hidden = host.scrollHeight <= view + 1;
      thumb.style.top = `${((100 * host.scrollTop) / total).toFixed(1)}%`;
      thumb.style.height = `${((100 * view) / total).toFixed(1)}%`;
    }
  }

  /** Called after each render of the feed's strip: it is placed now, and again whenever the pane scrolls, resizes or its content changes. */
  function feedStrip(strip) {
    const host = strip.closest("section.pane, main");
    if (!host) return;
    let f = feeds.get(strip);
    if (!f) {
      f = { host, queued: false };
      feeds.set(strip, f);
      host.classList.add("feed-strip-host");
      const run = () => {
        f.queued = false;
        if (strip.isConnected) feedPlace(strip, host);
        else { f.mo.disconnect(); f.po?.disconnect(); f.ro.disconnect(); host.removeEventListener("scroll", f.update); window.removeEventListener("resize", f.update); host.classList.remove("feed-strip-host"); }
      };
      f.update = () => { if (!f.queued) { f.queued = true; requestAnimationFrame(run); } };
      host.addEventListener("scroll", f.update, { passive: true });
      window.addEventListener("resize", f.update);
      f.mo = new MutationObserver(f.update);
      f.mo.observe(host, { childList: true, subtree: true });
      f.ro = new ResizeObserver(f.update);
      f.ro.observe(host);
      // #wi289 1.1: the strip is fixed, so it must follow a pane that moves without changing size (swapped with a neighbour of the same width: no resize, no change inside the pane): the panes' row re-ordering or changing its columns
      if (host.parentElement) {
        f.po = new MutationObserver(f.update);
        f.po.observe(host.parentElement, { childList: true, attributes: true, attributeFilter: ["style", "class"] });
      }
    }
    feedPlace(strip, host);
  }

  /** A dot's click: the feed scrolls to its entry, which is marked for a moment (the flash a link to an entry makes). */
  function feedJump(strip, key) {
    const host = strip.closest("section.pane, main");
    const entry = host?.querySelector(`article[data-entry="${CSS.escape(key)}"]`);
    if (!entry) return;
    entry.scrollIntoView({ block: "center", behavior: "smooth" });
    entry.classList.remove("flash"); void entry.offsetWidth; entry.classList.add("flash");
    setTimeout(() => entry.classList.remove("flash"), 2500);
  }

  return {
    /** Called after each render of the strip: places its dots and starts following its column. */
    strip(el) {
      const col = columnOf(el);
      if (!col) return;
      watch(col);
      place(col);
    },
    /** Scrolls the column holding el to its i-th prompt (0-based, as the column draws them) and briefly marks it. */
    jump(el, i) {
      const col = columnOf(el);
      if (!col) return;
      // the column is found now (the prompts browser that asked goes away); the prompt on the next frame, after a filter the jump cleared is drawn away
      requestAnimationFrame(() => go(col, i));
    },
    feedStrip,
    feedJump,
    overlay,
  };

  /** The jump itself: the column scrolls to its i-th prompt, which is marked for a moment. */
  function go(col, i) {
    const t = turnsOf(col)[i];
    if (!t) return;
    col.scrollTo({ top: Math.max(0, t.offsetTop - 4), behavior: "smooth" });
    const prompt = t.querySelector(".chat-prompt");
    if (prompt) {
      prompt.classList.remove("jumped"); void prompt.offsetWidth; prompt.classList.add("jumped");
      setTimeout(() => prompt.classList.remove("jumped"), 1500);
    }
  }
})();
