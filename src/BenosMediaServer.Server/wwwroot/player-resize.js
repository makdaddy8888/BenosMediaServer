(() => {
  const $ = (id) => document.getElementById(id);
  const wrap = $("player-wrap");
  const poster = $("detail-poster");
  const storageKey = "benos.player.size.v1";
  let custom = null;
  let drag = null;
  let anchor = null;
  let allowOverflow = false;

  const valid = (width, height) =>
    Number.isFinite(width) && Number.isFinite(height) &&
    width >= 160 && height >= 120 && width <= 10000 && height <= 10000;

  try {
    const saved = JSON.parse(localStorage.getItem(storageKey) || "null");
    if (saved && valid(saved.width, saved.height)) custom = saved;
  } catch { /* Use the default player size. */ }

  function element(tag, id, text) {
    const node = document.createElement(tag);
    if (id) node.id = id;
    if (text) node.textContent = text;
    if (tag === "button") node.type = "button";
    return node;
  }

  const box = element("div", "player-resize-box");
  const feedback = element("div", "player-resize-feedback");
  feedback.hidden = true;
  const directions = {
    n: "top", ne: "top right", e: "right", se: "bottom right",
    s: "bottom", sw: "bottom left", w: "left", nw: "top left"
  };
  const cursors = {
    n: "ns-resize", s: "ns-resize", e: "ew-resize", w: "ew-resize",
    ne: "nesw-resize", sw: "nesw-resize", nw: "nwse-resize", se: "nwse-resize"
  };
  const handles = Object.entries(directions).map(([direction, name]) => {
    const node = element("button", null);
    node.className = "player-resize-handle";
    node.dataset.direction = direction;
    node.title = "Drag to resize the video. Drag beyond the browser to open a separate window.";
    node.setAttribute("aria-label", `Resize video from ${name}`);
    if (direction === "se") node.id = "player-resize-handle";
    box.append(node);
    return node;
  });
  box.append(feedback);
  wrap.append(box);

  function save() {
    try {
      if (custom) localStorage.setItem(storageKey, JSON.stringify(custom));
      else localStorage.removeItem(storageKey);
    } catch { /* Keep the size for this session. */ }
  }

  function frameSize() {
    const cs = getComputedStyle(detailEl);
    const left = parseFloat(cs.paddingLeft) || 0;
    const right = parseFloat(cs.paddingRight) || 0;
    const top = parseFloat(cs.paddingTop) || 0;
    const bottom = parseFloat(cs.paddingBottom) || 0;
    const borderX = (parseFloat(cs.borderLeftWidth) || 0) + (parseFloat(cs.borderRightWidth) || 0);
    const borderY = (parseFloat(cs.borderTopWidth) || 0) + (parseFloat(cs.borderBottomWidth) || 0);
    const scrollbar = detailEl.open
      ? Math.max(0, detailEl.offsetWidth - detailEl.clientWidth - borderX) : 0;
    return { x: left + right + borderX + scrollbar, y: top + bottom + borderY };
  }

  function fitsBrowser(width, height) {
    const frame = frameSize();
    return width + frame.x <= document.documentElement.clientWidth - 8 &&
      height + frame.y <= window.innerHeight - 8;
  }

  function currentSize() {
    const rect = playerEl.getBoundingClientRect();
    if (custom && (!detailEl.open || !rect.width)) return { ...custom };
    return { width: Math.round(rect.width), height: Math.round(rect.height) };
  }

  function render() {
    const popped = Boolean(window.videoPopout?.isOpen());
    const live = wrap.classList.contains("live-editing");
    box.hidden = popped || live;

    if (!detailEl.open) anchor = null;
    if (!custom) {
      wrap.classList.remove("player-custom");
      detailEl.classList.remove("player-custom-size", "player-wide");
      anchor = null;
      return;
    }

    if (detailEl.open && !anchor && !live) {
      if (detailEl.classList.contains("player-custom-size")) {
        // Center a newly opened dialog before applying its saved video size.
        detailEl.classList.remove("player-custom-size", "player-wide");
      }
      const rect = detailEl.getBoundingClientRect();
      anchor = { left: rect.left, top: rect.top };
    }

    const frame = frameSize();
    const viewportWidth = document.documentElement.clientWidth;
    const viewportHeight = window.innerHeight;
    let displayWidth = custom.width;
    let displayHeight = custom.height;
    if (!drag && !allowOverflow) {
      const scale = Math.min(1,
        Math.max(1, viewportWidth - 8 - frame.x) / displayWidth,
        Math.max(1, viewportHeight - 8 - frame.y) / displayHeight);
      displayWidth = Math.floor(displayWidth * scale);
      displayHeight = Math.floor(displayHeight * scale);
    }

    wrap.classList.add("player-custom");
    wrap.style.setProperty("--player-width", `${displayWidth}px`);
    wrap.style.setProperty("--player-height", `${displayHeight}px`);

    const single = window.innerWidth <= 800;
    const posterWidth = poster.hidden ? 0 : 238;
    const twoColumn = displayWidth + frame.x + (single ? 0 : posterWidth);
    const wide = !single && twoColumn > viewportWidth - 8;
    const needed = displayWidth + frame.x + (single || wide ? 0 : posterWidth);
    const defaultWidth = Math.min(1100, window.innerWidth * .94);
    const dialogWidth = Math.min(viewportWidth - 8, Math.max(defaultWidth, needed));

    detailEl.classList.add("player-custom-size");
    detailEl.classList.toggle("player-wide", wide);
    detailEl.style.setProperty("--player-detail-width", `${Math.ceil(dialogWidth)}px`);

    if (detailEl.open && !live) {
      const start = anchor || { left: 4, top: 4 };
      const left = Math.max(4, Math.min(start.left, viewportWidth - dialogWidth - 4));
      const height = detailEl.getBoundingClientRect().height;
      const top = Math.max(4, Math.min(start.top, viewportHeight - height - 4));
      detailEl.style.setProperty("--player-detail-left", `${Math.round(left)}px`);
      detailEl.style.setProperty("--player-detail-top", `${Math.round(top)}px`);
    }
  }

  async function openSeparate(size, previous) {
    custom = previous;
    render();
    save();
    if (window.videoPopout) {
      await window.videoPopout.openAtSize(Math.round(size.width), Math.round(size.height));
    }
    if (!window.videoPopout?.isOpen()) {
      // Keep the requested size available inside the scrollable dialog if a popup is blocked.
      custom = { width: Math.round(size.width), height: Math.round(size.height) };
      allowOverflow = true;
      render();
    }
  }

  function commit(size, previous, separate = false) {
    const next = { width: Math.round(size.width), height: Math.round(size.height) };
    if (separate || !fitsBrowser(next.width, next.height)) {
      openSeparate(next, previous);
      return;
    }
    custom = next;
    allowOverflow = false;
    save();
    render();
  }

  box.addEventListener("pointerdown", (event) => {
    const handle = event.target.closest(".player-resize-handle");
    if (!handle || event.button !== 0 || !event.isPrimary || drag) return;
    event.preventDefault();
    event.stopPropagation();
    handle.focus({ preventScroll: true });
    const size = currentSize();
    drag = {
      id: event.pointerId,
      handle,
      direction: handle.dataset.direction,
      x: event.clientX,
      y: event.clientY,
      size,
      previous: custom ? { ...custom } : null,
      next: size,
      moved: false,
      outside: false
    };
    handle.setPointerCapture(event.pointerId);
    document.body.style.setProperty("--player-resize-cursor", cursors[drag.direction]);
    document.body.classList.add("player-resizing");
    box.classList.add("active");
    showBox();
  });

  function updateDrag(event) {
    if (!drag || event.pointerId !== drag.id) return;
    const dx = event.clientX - drag.x;
    const dy = event.clientY - drag.y;
    if (!drag.moved && Math.abs(dx) < 2 && Math.abs(dy) < 2) return;
    drag.moved = true;
    const direction = drag.direction;
    const widthChange = direction.includes("e") ? dx : direction.includes("w") ? -dx : 0;
    const heightChange = direction.includes("s") ? dy : direction.includes("n") ? -dy : 0;
    drag.next = {
      width: Math.round(Math.min(10000, Math.max(160, drag.size.width + widthChange))),
      height: Math.round(Math.min(10000, Math.max(120, drag.size.height + heightChange)))
    };
    const enlarging = drag.next.width > drag.size.width || drag.next.height > drag.size.height;
    const beyondEdge =
      (direction.includes("e") && event.clientX >= document.documentElement.clientWidth - 2) ||
      (direction.includes("s") && event.clientY >= window.innerHeight - 2) ||
      (direction.includes("w") && event.clientX <= 1) ||
      (direction.includes("n") && event.clientY <= 1);
    drag.outside = enlarging && (beyondEdge || !fitsBrowser(drag.next.width, drag.next.height));
    custom = { ...drag.next };
    feedback.textContent = "Release to open separate window";
    feedback.hidden = !drag.outside;
    render();
  }

  box.addEventListener("pointermove", updateDrag);

  function endDrag(event, cancelled = false) {
    if (!drag || event.pointerId !== drag.id) return;
    if (!cancelled) updateDrag(event);
    const finished = drag;
    drag = null;
    document.body.classList.remove("player-resizing");
    document.body.style.removeProperty("--player-resize-cursor");
    box.classList.remove("active");
    feedback.hidden = true;
    showBox();
    try {
      if (finished.handle.hasPointerCapture(event.pointerId)) finished.handle.releasePointerCapture(event.pointerId);
    } catch { /* Pointer capture may already have ended. */ }
    if (!finished.moved) return;
    if (cancelled) {
      custom = finished.previous;
      render();
      return;
    }
    commit(finished.next, finished.previous, finished.outside);
  }

  box.addEventListener("pointerup", (event) => endDrag(event));
  box.addEventListener("pointercancel", (event) => endDrag(event, true));
  box.addEventListener("lostpointercapture", (event) => {
    if (drag && event.pointerId === drag.id) endDrag(event, true);
  });

  box.addEventListener("keydown", (event) => {
    if (!event.target.closest(".player-resize-handle")) return;
    const steps = {
      ArrowLeft: [-1, 0], ArrowRight: [1, 0],
      ArrowUp: [0, -1], ArrowDown: [0, 1]
    };
    const step = steps[event.key];
    if (!step) return;
    event.preventDefault();
    event.stopPropagation();
    showBox();
    const amount = event.shiftKey ? 100 : 20;
    const size = currentSize();
    commit({
      width: Math.min(10000, Math.max(160, size.width + step[0] * amount)),
      height: Math.min(10000, Math.max(120, size.height + step[1] * amount))
    }, custom ? { ...custom } : null);
  });

  let hideTimer = null;
  let boxAvailable = false;

  function hideBox() {
    clearTimeout(hideTimer);
    hideTimer = null;
    box.classList.remove("visible");
  }

  function showBox() {
    clearTimeout(hideTimer);
    hideTimer = null;
    if (!detailEl.open || box.hidden || document.fullscreenElement) {
      hideBox();
      return;
    }
    box.classList.add("visible");
    if (!drag) hideTimer = setTimeout(hideBox, 1000);
  }

  function nearPlayer(event) {
    const rect = wrap.getBoundingClientRect();
    const margin = 16;
    return event.clientX >= rect.left - margin &&
      event.clientX <= rect.right + margin &&
      event.clientY >= rect.top - margin &&
      event.clientY <= rect.bottom + margin;
  }

  let lastPointer = null;
  detailEl.addEventListener("pointermove", (event) => {
    if (lastPointer && lastPointer.x === event.clientX && lastPointer.y === event.clientY) return;
    lastPointer = { x: event.clientX, y: event.clientY };
    if (drag) return;
    if (nearPlayer(event)) showBox();
  });
  detailEl.addEventListener("pointerdown", (event) => {
    if (nearPlayer(event)) showBox();
  });
  box.addEventListener("focusin", () => showBox());
  document.addEventListener("fullscreenchange", () => {
    if (document.fullscreenElement) hideBox();
  });

  let lastState = "";
  function syncState() {
    const stateKey = `${detailEl.open}|${detailEl.classList.contains("live-editing")}|${wrap.classList.contains("live-editing")}|${Boolean(window.videoPopout?.isOpen())}|${poster.hidden}`;
    if (stateKey === lastState) return;
    lastState = stateKey;
    if (!detailEl.open) anchor = null;
    render();
    const available = detailEl.open && !box.hidden;
    if (available && !boxAvailable) showBox();
    else if (!available) hideBox();
    boxAvailable = available;
  }
  const observer = new MutationObserver(syncState);
  observer.observe(detailEl, { attributes: true, attributeFilter: ["open", "class"] });
  observer.observe(wrap, { attributes: true, attributeFilter: ["class"] });
  observer.observe(poster, { attributes: true, attributeFilter: ["hidden"] });

  document.addEventListener("popout-changed", () => {
    lastState = "";
    syncState();
  });
  document.addEventListener("detail-rendered", () => {
    requestAnimationFrame(() => {
      syncState();
      if (!drag) render();
    });
  });
  window.addEventListener("resize", () => {
    if (!drag) render();
  });
  render();
})();
