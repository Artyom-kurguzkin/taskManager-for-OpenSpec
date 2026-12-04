// The chat panel's column, prompt strip and overlay (#wi247 C6, plan 2.7). Blazor draws them (PromptStrip, ChatOverlay); this file only measures and scrolls:
//  - the strip's dots sit where their prompts are in the column (by the column's scroll height), again whenever the column changes or is resized;
//  - the strip's thumb (the column's scrollbar, #wi255 n1018) sits where the column is scrolled to, again on every scroll;
//  - while a turn runs (the column shows its status line) the column follows the newest bubble, unless the owner has scrolled up;
//  - a dot's click (or the overlay's Jump) scrolls the column to that prompt;
//  - in the overlay (the prompts browser), Esc closes it.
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
