(() => {
  const video = playerEl;
  let current = null;
  let queue = Promise.resolve();
  let lastStamp = 0;

  const notice = document.createElement("div");
  notice.id = "resume-notice";
  notice.className = "actions";
  notice.hidden = true;
  const message = document.createElement("span");
  message.setAttribute("role", "status");
  const restart = document.createElement("button");
  restart.type = "button";
  restart.id = "resume-restart";
  restart.textContent = "Start over";
  notice.append(message, restart);
  document.getElementById("player-wrap").after(notice);

  function format(seconds) {
    const total = Math.max(0, Math.floor(seconds));
    const h = Math.floor(total / 3600);
    const m = Math.floor((total % 3600) / 60);
    const s = String(total % 60).padStart(2, "0");
    return h ? `${h}:${String(m).padStart(2, "0")}:${s}` : `${m}:${s}`;
  }

  function localKey(id) {
    return `benos.progress.${id}`;
  }

  function readLocal(id) {
    try { return JSON.parse(localStorage.getItem(localKey(id)) || "null"); }
    catch { return null; }
  }

  function writeLocal(id, value) {
    try {
      if (value) localStorage.setItem(localKey(id), JSON.stringify(value));
      else localStorage.removeItem(localKey(id));
    } catch { /* The server still stores the playback position. */ }
  }

  const historyKey = "benos.lastPlayed.v1";

  function readHistory() {
    try {
      const history = JSON.parse(localStorage.getItem(historyKey) || "{}");
      return history && typeof history === "object" && !Array.isArray(history) ? history : {};
    } catch { return {}; }
  }

  function remember(id, position, duration, updatedUtc = new Date().toISOString()) {
    try {
      const history = readHistory();
      const previous = history[id];
      if (position > 0 && previous && previous.position === position &&
          previous.duration === duration && previous.updatedUtc === updatedUtc) return;
      if (position <= 0 && !previous) return;
      if (position > 0) history[id] = { position, duration, updatedUtc };
      else delete history[id];
      const entries = Object.entries(history)
        .sort((a, b) => String(b[1].updatedUtc).localeCompare(String(a[1].updatedUtc)))
        .slice(0, 100);
      localStorage.setItem(historyKey, JSON.stringify(Object.fromEntries(entries)));
    } catch { /* The server still stores the playback position. */ }
  }

  function changed() {
    document.dispatchEvent(new CustomEvent("playback-progress-changed"));
  }

  function send(id, position, duration) {
    lastStamp = Math.max(Date.now(), lastStamp + 1);
    const stamp = lastStamp;
    writeLocal(id, { position, duration, stamp });
    remember(id, position, duration);
    const request = () => fetch(`/api/library/items/${encodeURIComponent(id)}/progress`, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
      body: JSON.stringify({ position, duration }),
      keepalive: true
    }).then((response) => {
      if (!response.ok) throw new Error("Unable to save playback position.");
      const local = readLocal(id);
      if (local && local.stamp === stamp) writeLocal(id, null);
      changed();
    });
    queue = queue.catch(() => {}).then(request);
    queue.catch(() => {});
    return queue;
  }

  function finished(position, duration) {
    if (!Number.isFinite(duration) || duration <= 0) return false;
    const remaining = duration <= 30 ? 1 : Math.min(15, duration * 0.02);
    return position >= duration - remaining;
  }

  function capture() {
    const s = current;
    if (!s || !s.ready || s.reloading) return;
    if (!video.hasAttribute("src") || video.readyState === 0 || video.error) return;
    if (window.videoPopout?.isTransferring()) return;
    if (!Number.isFinite(video.currentTime)) return;
    s.position = video.currentTime;
    if (Number.isFinite(video.duration) && video.duration > 0) s.duration = video.duration;
  }

  function save(force = false) {
    const s = current;
    if (!s || !s.ready || !s.changed) return;
    capture();
    const position = s.ended || finished(s.position, s.duration) || s.position < 3 ? 0 : s.position;
    if (!force && Math.abs(position - s.saved) < 0.5) return;
    if (force && Math.abs(position - s.saved) < 0.1) return;
    s.saved = position;
    s.lastSave = Date.now();
    send(s.id, position, s.duration || 0).catch(() => {});
  }

  function apply() {
    const s = current;
    if (!s || s.pending === null) return;
    if (!video.hasAttribute("src") || video.readyState < 1) return;
    const target = s.earlySeek !== null ? s.earlySeek : s.pending;
    if (s.earlySeek === null && target >= 3 &&
        (!Number.isFinite(video.duration) || !finished(target, video.duration))) {
      try {
        video.currentTime = target;
        s.position = target;
        s.saved = target;
        message.textContent = `Resumed from ${format(target)}.`;
        notice.hidden = false;
      } catch {
        // Retry when the browser has loaded more of the video.
        return;
      }
    } else {
      s.position = video.currentTime;
      if (s.earlySeek !== null) {
        s.saved = target >= 0 ? s.pending : 0;
        s.changed = true;
      }
    }
    s.pending = null;
    s.ready = true;
    if (s.started || !video.paused) s.changed = true;
    if (Number.isFinite(video.duration) && video.duration > 0) s.duration = video.duration;
    s.resolveReady?.();
  }

  async function load(s) {
    let position = 0;
    let duration = s.duration;
    let fromServer = false;
    try {
      await queue.catch(() => {});
      const response = await fetch(`/api/library/items/${encodeURIComponent(s.id)}/progress`, { cache: "no-store" });
      if (!response.ok) throw new Error("Unable to load playback position.");
      const data = await response.json();
      position = Number(data.position) || 0;
      duration = Number(data.duration) || duration;
      fromServer = true;
      const local = readLocal(s.id);
      if (local && Number.isFinite(local.position)) {
        position = local.position;
        duration = Number(local.duration) || duration;
        send(s.id, local.position, duration).catch(() => {});
      }
    } catch {
      const local = readLocal(s.id);
      const history = readHistory()[s.id];
      if (local && Number.isFinite(local.position)) {
        position = local.position;
        duration = Number(local.duration) || duration;
      } else if (history && Number.isFinite(history.position)) {
        position = history.position;
        duration = Number(history.duration) || duration;
      }
    }
    if (current !== s) return;
    if (fromServer) {
      const history = readHistory()[s.id];
      if (position > 0 && !history) remember(s.id, position, duration);
      else if (position === 0 && history) remember(s.id, 0, duration);
    }
    s.pending = position;
    s.saved = position;
    apply();
  }

  function finish() {
    if (!current) return;
    save(true);
    const previous = current;
    current = null;
    previous.resolveReady?.();
    notice.hidden = true;
    queue.catch(() => {}).then(changed);
  }

  document.addEventListener("playback-opened", (event) => {
    finish();
    const item = event.detail;
    const s = {
      id: item.id,
      position: 0,
      duration: Number(item.durationSeconds) || 0,
      ready: false,
      pending: null,
      changed: false,
      saved: 0,
      lastSave: Date.now(),
      reloading: false,
      ended: false,
      started: false,
      earlySeek: null,
      resolveReady: null
    };
    s.readyPromise = new Promise((resolve) => { s.resolveReady = resolve; });
    current = s;
    notice.hidden = true;
    load(s);
  });

  video.addEventListener("loadedmetadata", () => {
    const s = current;
    if (!s) return;
    if (s.reloading) {
      s.reloading = false;
      if (s.ready && s.position > 0) {
        try { video.currentTime = s.position; } catch { /* Keep current position. */ }
      }
    }
    apply();
  });

  for (const type of ["loadeddata", "canplay", "durationchange"]) {
    video.addEventListener(type, apply);
  }

  video.addEventListener("timeupdate", () => {
    if (!current) return;
    if (!current.ready) {
      apply();
      return;
    }
    capture();
    if (!video.paused && !video.seeking && !current.reloading &&
        !window.videoPopout?.isTransferring() && video.readyState > 0) {
      current.changed = true;
    }
    if (Date.now() - current.lastSave >= 5000) save();
  });

  for (const type of ["play", "playing"]) {
    video.addEventListener(type, () => {
      if (!current) return;
      current.started = true;
      if (current.ready) current.changed = true;
    });
  }

  video.addEventListener("seeking", () => {
    if (!current || current.reloading) return;
    if (window.videoPopout?.isTransferring()) return;
    if (!current.ready) {
      if (video.hasAttribute("src") && video.readyState > 0 && Number.isFinite(video.currentTime)) {
        current.earlySeek = video.currentTime;
      }
      return;
    }
    current.ended = false;
    current.changed = true;
    capture();
  });

  video.addEventListener("seeked", () => {
    capture();
    save();
  });

  video.addEventListener("pause", () => {
    capture();
    save();
  });

  video.addEventListener("ended", () => {
    if (!current || !current.ready) return;
    current.changed = true;
    current.ended = true;
    current.position = 0;
    notice.hidden = true;
    save(true);
  });

  restart.onclick = () => {
    if (!current) return;
    current.pending = null;
    current.ready = true;
    current.position = 0;
    current.ended = false;
    current.changed = true;
    if (video.readyState >= 1) video.currentTime = 0;
    notice.hidden = true;
    save(true);
  };

  setInterval(() => save(), 5000);
  window.addEventListener("pagehide", () => {
    save(true);
    // Send any unsaved local values immediately while the page is closing.
    for (let i = 0; i < localStorageLength(); i++) {
      let key;
      try { key = localStorage.key(i); } catch { break; }
      if (!key || !key.startsWith("benos.progress.")) continue;
      const id = key.slice("benos.progress.".length);
      const local = readLocal(id);
      if (!local) continue;
      fetch(`/api/library/items/${encodeURIComponent(id)}/progress`, {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
        body: JSON.stringify({ position: local.position, duration: local.duration || 0 }),
        keepalive: true
      }).catch(() => {});
    }
  });

  function localStorageLength() {
    try { return localStorage.length; } catch { return 0; }
  }

  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "hidden") save(true);
  });

  document.addEventListener("playback-fallback", () => {
    if (!current || !current.ready) return;
    current.reloading = true;
  });

  window.videoProgress = {
    finish,
    save: () => save(true),
    async settled() {
      await queue.catch(() => {});
    },
    history: readHistory,
    remember,
    pending: readLocal,
    format,
    activeId: () => current?.id || null,
    async ready() {
      const s = current;
      if (s && !s.ready) await s.readyPromise;
    },
    clear(id) {
      if (current?.id === id) return Promise.reject(new Error("Close this video before removing it from Last played."));
      return send(id, 0, 0);
    },
    suspend() {
      save(true);
      if (current) current.reloading = true;
    },
    isPending() {
      return Boolean(current && !current.ready);
    },
    position() {
      if (!current) return null;
      if (!current.ready) return current.pending;
      if (current.reloading) return current.position;
      return current.position;
    },
    transferred(time) {
      if (current && current.ready && Number.isFinite(time)) current.position = time;
    }
  };
})();
