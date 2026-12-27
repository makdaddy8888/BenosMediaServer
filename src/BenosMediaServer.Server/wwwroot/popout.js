(() => {
  const $ = (id) => document.getElementById(id);
  const home = playerEl.parentElement;
  const homeNext = playerEl.nextSibling;

  const popButton = document.createElement("button");
  popButton.type = "button";
  popButton.id = "popout-video";
  popButton.textContent = "Pop out";
  popButton.title = "Open this video in a separate movable window";
  $("fullscreen-with-info").before(popButton);

  const bar = document.createElement("div");
  bar.id = "popout-bar";
  bar.hidden = true;
  bar.setAttribute("role", "region");
  bar.setAttribute("aria-label", "Popped-out video");

  let popup = null;
  let transfer = null;
  let ui = null;
  let monitor = null;
  let opening = false;
  const sizeKey = "benos.popout.size.v1";
  let savedSize = null;
  try {
    const saved = JSON.parse(localStorage.getItem(sizeKey) || "null");
    if (saved && Number.isFinite(saved.width) && Number.isFinite(saved.height) &&
        saved.width >= 200 && saved.height >= 150) savedSize = saved;
  } catch { /* Use the default window size. */ }

  function screenArea(win) {
    const s = win.screen || window.screen;
    return {
      left: Number.isFinite(s.availLeft) ? s.availLeft : 0,
      top: Number.isFinite(s.availTop) ? s.availTop : 0,
      width: s.availWidth,
      height: s.availHeight
    };
  }

  function keepOnScreen(win) {
    if (!win || win.closed) return;
    const area = screenArea(win);
    const x = Math.max(area.left, Math.min(win.screenX, area.left + area.width - win.outerWidth));
    const y = Math.max(area.top, Math.min(win.screenY, area.top + area.height - win.outerHeight));
    if (Math.abs(x - win.screenX) > 1 || Math.abs(y - win.screenY) > 1) {
      win.moveTo(Math.round(x), Math.round(y));
    }
  }

  function setVideoSize(win, width, height) {
    if (!win || win.closed) return;
    const stage = win.document.getElementById("popout-stage");
    if (!stage) return;
    const extraWidth = Math.max(0, win.outerWidth - stage.clientWidth);
    const extraHeight = Math.max(0, win.outerHeight - stage.clientHeight);
    win.resizeTo(Math.round(width + extraWidth), Math.round(height + extraHeight));
    setTimeout(() => {
      try {
        if (win.closed || win.document.fullscreenElement) return;
        const current = win.document.getElementById("popout-stage");
        if (current) {
          const dx = Math.round(width - current.clientWidth);
          const dy = Math.round(height - current.clientHeight);
          if (Math.abs(dx) > 1 || Math.abs(dy) > 1) {
            win.resizeTo(win.outerWidth + dx, win.outerHeight + dy);
          }
        }
        keepOnScreen(win);
      } catch { /* The browser controls window placement. */ }
    }, 150);
  }

  function make(doc, tag, text, action) {
    const node = doc.createElement(tag);
    if (text) node.textContent = text;
    if (action) {
      node.type = "button";
      node.onclick = action;
    }
    return node;
  }

  const barTitle = make(document, "span");
  barTitle.className = "popout-bar-title";
  const showButton = make(document, "button", "Show window", () => popup?.focus());
  const returnButton = make(document, "button", "Return to dashboard", () => restore(true));
  const stopButton = make(document, "button", "Stop", () => restore(false));
  bar.append(barTitle, showButton, returnButton, stopButton);
  document.body.append(bar);

  function title() {
    return $("detail-title").textContent || currentDetail?.fileName || "Video";
  }

  function sync() {
    if (!popup) return;
    if (popup.closed) {
      restore(true);
      return;
    }
    if (ui && playerEl.parentElement !== ui.stage) {
      moveVideo(ui.stage);
    }
    try { ui?.saveSize(); } catch { /* The window may be closing. */ }
    const text = title();
    barTitle.textContent = `Playing in separate window: ${text}`;
    if (popup.closed) return;
    popup.document.title = `${text} - Benos Media Server`;
    ui.title.textContent = text;
    const status = playbackStatusEl.hidden ? "" : playbackStatusEl.textContent;
    ui.status.textContent = status;
    ui.status.hidden = !status;
    const random = !$("random-controls").hidden;
    ui.random.hidden = !random;
    ui.randomPosition.textContent = $("random-position").textContent;
  }

  function clearTransfer() {
    if (!transfer) return;
    const previous = transfer;
    transfer = null;
    clearTimeout(previous.timer);
    playerEl.removeEventListener("loadedmetadata", previous.loaded);
    playerEl.removeEventListener("emptied", previous.emptied);
    playerEl.removeEventListener("loadstart", previous.emptied);
  }

  function moveVideo(target) {
    let time = Number.isFinite(playerEl.currentTime) ? playerEl.currentTime : 0;
    let playing = !playerEl.paused && !playerEl.ended;
    const source = playerEl.getAttribute("src");
    const session = playbackSession;
    const tracked = window.videoProgress?.position();
    if (transfer && transfer.session === session && transfer.waiting) {
      time = transfer.time;
      playing = playing || transfer.playing;
    } else if ((playerEl.readyState === 0 || !playerEl.isConnected) && Number.isFinite(tracked) && tracked > 0) {
      time = tracked;
    } else if (time === 0 && Number.isFinite(tracked) && tracked > 0 &&
               (window.videoProgress?.isPending() || !playerEl.ownerDocument?.defaultView ||
                playerEl.ownerDocument.defaultView.closed)) {
      time = tracked;
    }
    clearTransfer();

    const state = { time, playing, session, waiting: true, timer: null };
    const valid = () => transfer === state && session === playbackSession &&
      playerEl.hasAttribute("src") && playerEl.getAttribute("src") === source;

    const finishLater = () => {
      clearTimeout(state.timer);
      state.timer = setTimeout(() => {
        if (transfer === state && !state.waiting) clearTransfer();
      }, 2000);
    };

    const restorePosition = () => {
      if (!valid()) {
        if (transfer === state) clearTransfer();
        return;
      }
      if (playerEl.readyState === 0) return;
      const pending = window.videoProgress?.position();
      if (state.time === 0 && window.videoProgress?.isPending() && Number.isFinite(pending) && pending > 0) {
        state.time = pending;
      }
      if (state.time > 0 && Math.abs(playerEl.currentTime - state.time) > 0.75) {
        try { playerEl.currentTime = state.time; } catch { /* Keep the current position. */ }
      }
      state.waiting = false;
      if (state.playing && playerEl.paused) {
        playerEl.play().catch(() => {
          showPlaybackStatus("Press play to continue the video.");
        });
      }
      finishLater();
    };

    state.loaded = restorePosition;
    state.emptied = () => {
      if (!valid()) return;
      // The browser can reload the video after moving it between windows.
      if (!state.waiting) {
        const current = window.videoProgress?.position();
        if (Number.isFinite(current) && current > 0) state.time = current;
      }
      state.waiting = true;
      clearTimeout(state.timer);
    };

    if (source) {
      transfer = state;
      playerEl.addEventListener("loadedmetadata", state.loaded);
      playerEl.addEventListener("emptied", state.emptied);
      playerEl.addEventListener("loadstart", state.emptied);
    }

    if (target === home) home.insertBefore(playerEl, homeNext?.parentNode === home ? homeNext : home.firstChild);
    else target.appendChild(playerEl);

    if (!source) return;
    if (playerEl.readyState > 0) restorePosition();
  }

  function buildWindow(win, alwaysOnTop) {
    const doc = win.document;
    doc.documentElement.lang = "en";
    doc.head.replaceChildren();
    doc.body.replaceChildren();
    const meta = doc.createElement("meta");
    meta.name = "viewport";
    meta.content = "width=device-width, initial-scale=1";
    doc.head.append(meta);
    const style = doc.createElement("style");
    style.textContent = `
      *{box-sizing:border-box}
      html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#111418;color:#f3efe6;font-family:Arial,sans-serif}
      body{display:flex;flex-direction:column}
      header{display:flex;align-items:center;gap:8px;padding:8px 10px;background:#1b2128;flex-wrap:wrap}
      h1{font-size:14px;margin:0;flex:1 1 160px;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
      button{border:0;border-radius:6px;padding:7px 10px;background:#2d3640;color:#f3efe6;cursor:pointer;font:inherit;font-size:13px}
      button:focus-visible{outline:2px solid #e0a106}
      #popout-stage{position:relative;flex:1;min-height:0;background:#000}
      video{display:block;width:100%;height:100%;object-fit:contain;background:#000}
      #popout-status{margin:0;padding:8px 10px;background:#1b2128;font-size:13px}
      #popout-random{display:flex;align-items:center;gap:8px;padding:8px 10px;background:#1b2128;font-size:13px}
      #popout-random span{flex:1}
      [hidden]{display:none!important}
      @media(max-width:480px){header{padding:6px}h1{flex-basis:100%}}
    `;
    doc.head.append(style);

    const header = make(doc, "header");
    const heading = make(doc, "h1");
    header.append(heading);
    const back = make(doc, "button", "Return to dashboard", () => restore(true));
    back.id = "popout-return";
    header.append(back);

    if (!alwaysOnTop && window.documentPictureInPicture) {
      const pin = make(doc, "button", "Always on top", async () => {
        try {
          const pip = await window.documentPictureInPicture.requestWindow({
            width: Math.max(1, win.innerWidth),
            height: Math.max(1, win.innerHeight)
          });
          const previous = popup;
          popup = pip;
          buildWindow(pip, true);
          moveVideo(ui.stage);
          previous?.close();
          sync();
        } catch {
          showPlaybackStatus("Unable to keep the video window on top.");
        }
      });
      pin.id = "popout-pin";
      header.append(pin);
    }

    const stage = make(doc, "div");
    stage.id = "popout-stage";
    const fullscreen = make(doc, "button", "Fullscreen", async () => {
      try {
        if (doc.fullscreenElement) await doc.exitFullscreen();
        else if (stage.requestFullscreen) await stage.requestFullscreen();
        else if (playerEl.requestFullscreen) await playerEl.requestFullscreen();
      } catch {
        showPlaybackStatus("Unable to open fullscreen.");
      }
    });
    header.append(fullscreen);

    const status = make(doc, "p");
    status.id = "popout-status";
    status.hidden = true;
    status.setAttribute("role", "status");

    const random = make(doc, "div");
    random.id = "popout-random";
    const previous = make(doc, "button", "Previous", () => {
      $("random-prev").click();
    });
    const next = make(doc, "button", "Next", () => {
      $("random-next").click();
    });
    const randomPosition = make(doc, "span");
    random.append(previous, randomPosition, next);
    random.hidden = true;

    if (!alwaysOnTop) {
      const fill = make(doc, "button", "Fill screen", () => {
        try {
          const area = screenArea(win);
          win.moveTo(area.left, area.top);
          win.resizeTo(area.width, area.height);
        } catch {
          showPlaybackStatus("Unable to resize the video window.");
        }
      });
      fill.id = "popout-fill";
      fill.title = "Expand this window to fill the current screen";
      header.append(fill);
    } else {
      const regular = make(doc, "button", "Regular window", () => {
        let next = null;
        try {
          next = window.open("", "benos-video-player",
            `popup=yes,width=${Math.round(win.innerWidth)},height=${Math.round(win.innerHeight)},resizable=yes`);
          if (!next) {
            showPlaybackStatus("The browser blocked the pop-out window. Allow pop-ups for this dashboard and try again.");
            return;
          }
          popup = next;
          buildWindow(next, false);
          moveVideo(ui.stage);
          win.close();
          sync();
          next.focus();
        } catch (error) {
          if (next && popup === next) restore(true);
          else next?.close();
          showPlaybackStatus(`Unable to open a regular video window. ${error.message}`);
        }
      });
      regular.id = "popout-regular";
      regular.title = "Use a regular window that you can resize up to the full screen";
      header.append(regular);
    }

    const saveSize = () => {
      if (alwaysOnTop || popup !== win || win.closed) return;
      if (doc.fullscreenElement || win.screenX <= -10000 || win.screenY <= -10000) return;
      if (win.outerWidth < 200 || win.outerHeight < 150) return;
      savedSize = { width: win.outerWidth, height: win.outerHeight };
      try { localStorage.setItem(sizeKey, JSON.stringify(savedSize)); } catch { /* Remember for this session. */ }
    };
    win.addEventListener("resize", saveSize);
    heading.textContent = title();
    doc.title = `${title()} - Benos Media Server`;
    doc.body.append(header, stage, status, random);
    ui = { title: heading, stage, status, random, randomPosition, saveSize };
    window.videoSubtitles?.attach(win, header, stage);

    doc.addEventListener("keydown", (event) => {
      if (event.target === playerEl || event.ctrlKey || event.altKey || event.metaKey) return;
      if (event.target?.closest?.("#subtitle-panel")) return;
      if (event.code === "Space" && event.target.tagName !== "BUTTON") {
        event.preventDefault();
        if (playerEl.paused) playerEl.play().catch(() => {});
        else playerEl.pause();
      } else if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
        if (!Number.isFinite(playerEl.duration)) return;
        event.preventDefault();
        const delta = event.key === "ArrowLeft" ? -10 : 10;
        playerEl.currentTime = Math.max(0, Math.min(playerEl.duration, playerEl.currentTime + delta));
      }
    });

    const closed = () => {
      if (popup === win) restore(true);
    };
    win.addEventListener("pagehide", closed);
  }

  async function popOut(options) {
    const requested = options?.customVideoSize === true &&
      Number.isFinite(options.width) && Number.isFinite(options.height)
      ? options : null;
    if (popup && popup.closed) restore(true);
    if (popup) {
      popup.focus();
      return;
    }
    if (opening || !currentDetail || !detailEl.open) return;
    if (window.watchEditor?.isOpen()) {
      showPlaybackStatus("Save or close the details editor before popping out the video.");
      return;
    }
    if (!playerEl.hasAttribute("src") && !playbackController) {
      showPlaybackStatus("This video is not ready to pop out.");
      return;
    }

    opening = true;
    let win = null;
    try {
      const preferred = requested || savedSize;
      const width = preferred ? Math.round(preferred.width) : Math.min(960, Math.max(480, window.screen.availWidth - 80));
      const height = preferred ? Math.round(preferred.height) : Math.min(600, Math.max(320, window.screen.availHeight - 100));
      win = window.open("", "benos-video-player", `popup=yes,width=${width},height=${height},resizable=yes`);
      if (!win) {
        showPlaybackStatus("The browser blocked the pop-out window. Allow pop-ups for this dashboard and try again.");
        return;
      }
      if (document.fullscreenElement) await document.exitFullscreen().catch(() => {});

      popup = win;
      buildWindow(win, false);
      moveVideo(ui.stage);
      bar.hidden = false;
      detailEl.close();
      try {
        if (requested) {
          setVideoSize(win, requested.width, requested.height);
        } else if (savedSize) {
          win.resizeTo(savedSize.width, savedSize.height);
          const opened = win;
          setTimeout(() => {
            try { keepOnScreen(opened); } catch { /* The browser controls window placement. */ }
          }, 100);
        }
      } catch { /* The window can still be resized by dragging its edges. */ }
      sync();
      win.focus();
      document.dispatchEvent(new CustomEvent("popout-changed"));
      monitor = setInterval(() => {
        if (popup && popup.closed) restore(true);
        else sync();
      }, 500);
    } catch (error) {
      if (popup) restore(true);
      else win?.close();
      showPlaybackStatus(`Unable to pop out the video. ${error.message}`);
    } finally {
      opening = false;
    }
  }

  function restore(showDetails) {
    if (!popup) return;
    const win = popup;
    try { ui?.saveSize(); } catch { /* The window may already be closed. */ }
    popup = null;
    clearInterval(monitor);
    monitor = null;
    try {
      if (!win.closed && win.document.fullscreenElement) {
        win.document.exitFullscreen().catch(() => {});
      }
    } catch { /* The window may already be closed. */ }

    window.videoSubtitles?.detach();
    moveVideo(home);
    bar.hidden = true;
    ui = null;
    try { if (!win.closed) win.close(); } catch { /* Already closed. */ }
    document.dispatchEvent(new CustomEvent("popout-changed"));

    if (showDetails && currentDetail) {
      renderDetail(currentDetail);
      if (!detailEl.open) detailEl.showModal();
    } else {
      window.videoProgress?.finish();
      clearTransfer();
      playbackController?.abort();
      playbackController = null;
      playerEl.pause();
      playerEl.removeAttribute("src");
      playerEl.load();
      showPlaybackStatus("");
      document.dispatchEvent(new CustomEvent("popout-stopped"));
    }
  }

  window.videoPopout = {
    isOpen: () => Boolean(popup),
    openAtSize: (width, height) => popOut({ width, height, customVideoSize: true }),
    isTransferring: () => Boolean(transfer && transfer.session === playbackSession && transfer.waiting),
    beforeOpen(item, random) {
      if (!popup) return false;
      if (random) return true;
      if (currentDetail?.id === item.id) {
        restore(true);
        return "restored";
      }
      restore(false);
      return false;
    }
  };

  popButton.onclick = popOut;
  document.addEventListener("playback-opened", clearTransfer);
  document.addEventListener("playback-fallback", clearTransfer);
  document.addEventListener("detail-rendered", sync);
  new MutationObserver(sync).observe(playbackStatusEl, {
    attributes: true, childList: true, characterData: true, subtree: true
  });
  window.addEventListener("pagehide", () => {
    if (popup) {
      const win = popup;
      popup = null;
      clearInterval(monitor);
      try { win.close(); } catch { /* Already closed. */ }
    }
  });
})();
