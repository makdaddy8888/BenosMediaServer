(() => {
  const $ = (id) => document.getElementById(id);
  const section = $("last-played");
  const list = $("last-played-list");
  const status = $("last-played-status");
  const content = $("last-played-content");
  const toggle = $("last-played-toggle");
  const collapseKey = "benos.lastPlayed.collapsed";
  let entries = [];
  let sequence = 0;
  let timer = 0;
  let rendered = "";
  let legacyDiscovery = null;
  let collapsed = false;

  try { collapsed = localStorage.getItem(collapseKey) === "1"; } catch { /* Keep the section open. */ }

  function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  function pendingEntries() {
    const result = {};
    try {
      for (let i = 0; i < localStorage.length; i++) {
        const key = localStorage.key(i);
        if (!key?.startsWith("benos.progress.")) continue;
        const id = key.slice("benos.progress.".length);
        const value = window.videoProgress.pending(id);
        if (value && Number.isFinite(value.position)) result[id] = value;
      }
    } catch { /* Use server data. */ }
    return result;
  }

  async function json(url) {
    const response = await fetch(url, { cache: "no-store" });
    if (!response.ok) {
      const error = new Error(`Unable to load last played videos (${response.status}).`);
      error.status = response.status;
      throw error;
    }
    return response.json();
  }

  // The previously running server only exposes playback positions for individual videos.
  // Import the saved entries that existed before this dashboard update.
  async function discoverLegacy() {
    if (legacyDiscovery) return legacyDiscovery;
    legacyDiscovery = (async () => {
      const key = "benos.lastPlayed.imported.v1";
      try {
        if (localStorage.getItem(key)) return;
        const response = await fetch("/last-played-initial.json", { cache: "no-store" });
        if (!response.ok) return;
        const initial = await response.json();
        const history = window.videoProgress.history();
        for (const entry of initial) {
          if (!history[entry.id] && !window.videoProgress.pending(entry.id)) {
            window.videoProgress.remember(entry.id, entry.position, entry.duration, entry.updatedUtc);
          }
        }
        localStorage.setItem(key, "1");
      } catch { /* Use the history recorded by this browser. */ }
    })();
    return legacyDiscovery;
  }

  async function loadEntries() {
    await window.videoProgress.settled();
    const response = await fetch("/api/library/progress", { cache: "no-store" });
    let result;
    const pending = pendingEntries();

    if (response.ok) {
      result = await response.json();
      const byId = new Map(result.map((entry) => [entry.item.id, entry]));
      for (const [id, value] of Object.entries(pending)) {
        if (value.position <= 0) {
          byId.delete(id);
        } else {
          let item = byId.get(id)?.item;
          if (!item) {
            try { item = await json(`/api/library/items/${encodeURIComponent(id)}`); }
            catch { continue; }
          }
          byId.set(id, {
            item,
            position: value.position,
            duration: value.duration || item.durationSeconds || 0,
            updatedUtc: new Date(value.stamp || Date.now()).toISOString()
          });
        }
      }
      result = [...byId.values()];
      const history = window.videoProgress.history();
      const present = new Set(result.map((entry) => entry.item.id));
      for (const id of Object.keys(history)) {
        if (!present.has(id)) window.videoProgress.remember(id, 0, 0);
      }
      for (const entry of result) {
        window.videoProgress.remember(entry.item.id, entry.position, entry.duration, entry.updatedUtc);
      }
    } else if (response.status === 404 || response.status === 405) {
      await discoverLegacy();
      const history = window.videoProgress.history();
      for (const [id, value] of Object.entries(pending)) {
        history[id] = {
          position: value.position,
          duration: value.duration,
          updatedUtc: new Date(value.stamp || Date.now()).toISOString()
        };
      }
      const ids = Object.keys(history);
      if (!ids.length) return [];
      const items = await json("/api/library/items");
      const byId = new Map(items.map((item) => [item.id, item]));
      result = [];
      await Promise.all(ids.map(async (id) => {
        const item = byId.get(id);
        if (!item || item.missing) return;
        let value = history[id];
        if (!pending[id]) {
          const saved = await json(`/api/library/items/${encodeURIComponent(id)}/progress`);
          value = { ...value, position: saved.position, duration: saved.duration || value.duration };
        }
        if (value.position > 0) {
          result.push({ item, position: value.position, duration: value.duration, updatedUtc: value.updatedUtc });
        } else {
          window.videoProgress.remember(id, 0, 0);
        }
      }));
    } else {
      throw new Error(`Unable to load last played videos (${response.status}).`);
    }
    return result.sort((a, b) => String(b.updatedUtc).localeCompare(String(a.updatedUtc)));
  }

  function matchesLibrary(item) {
    if (!state.libraryId) return true;
    if (state.libraryId === ALL_MOVIES) {
      return state.libraries.some((library) => library.id === item.libraryId && library.kind === "movies");
    }
    if (state.libraryId === SERIES_LIBRARY) return Boolean(item.isSeries);
    return item.libraryId === state.libraryId;
  }

  function lastPlayedText(value) {
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return "";
    const minutes = Math.floor((Date.now() - date.getTime()) / 60000);
    if (minutes < 1) return "Played just now";
    if (minutes < 60) return `Played ${minutes} min ago`;
    const hours = Math.floor(minutes / 60);
    if (hours < 24) return `Played ${hours} ${hours === 1 ? "hour" : "hours"} ago`;
    return `Played ${date.toLocaleDateString()}`;
  }

  function showStatus(text) {
    status.textContent = text;
    status.hidden = !text;
  }

  async function continueWatching(entry) {
    const item = entry.item;
    const opening = openDetail(item);
    const session = playbackSession;
    try {
      await opening;
      let timeout;
      await Promise.race([
        window.videoProgress.ready(),
        new Promise((resolve) => { timeout = setTimeout(resolve, 15000); })
      ]);
      clearTimeout(timeout);
      if (session !== playbackSession || currentDetail?.id !== item.id) return;
      if (!detailEl.open && !window.videoPopout?.isOpen()) return;
      if (!playerEl.hasAttribute("src")) return;
      if (window.videoProgress.isPending()) {
        showPlaybackStatus("The video is still loading. Press play when it is ready.");
        return;
      }
      await playerEl.play();
    } catch (error) {
      if (session === playbackSession && (detailEl.open || window.videoPopout?.isOpen())) {
        showPlaybackStatus(error.name === "NotAllowedError"
          ? "Press play on the video to continue watching."
          : "Unable to continue this video. Press play to try again.");
      }
    }
  }

  function createEntry(entry) {
    const { item } = entry;
    const title = item.isSeries || item.mediaKind === "episode"
      ? [item.seriesName || item.showTitle || item.title,
         item.season != null && item.episode != null
           ? `S${String(item.season).padStart(2, "0")}E${String(item.episode).padStart(2, "0")}`
           : ""].filter(Boolean).join(" ")
      : item.title || item.fileName;
    const card = element("article", "last-played-card");
    card.dataset.id = item.id;

    const image = element("img", "last-played-poster");
    image.alt = "";
    image.loading = "lazy";
    image.src = posterUrl(item);
    image.onerror = () => { image.style.visibility = "hidden"; };

    const body = element("div", "last-played-body");
    const heading = element("h3", "", title);
    heading.title = title;
    const duration = entry.duration > 0 ? entry.duration : Number(item.durationSeconds) || 0;
    const time = window.videoProgress.format(entry.position);
    const position = element("p", "meta", duration > 0
      ? `${time} of ${window.videoProgress.format(duration)}`
      : `Stopped at ${time}`);
    const when = element("p", "meta", lastPlayedText(entry.updatedUtc));
    if (entry.updatedUtc) when.title = new Date(entry.updatedUtc).toLocaleString();

    const progress = element("progress", "last-played-progress");
    progress.max = duration > 0 ? duration : 1;
    progress.value = duration > 0 ? Math.min(entry.position, duration) : 0;
    progress.setAttribute("aria-label", `Playback progress for ${title}`);

    const actions = element("div", "last-played-actions");
    const play = element("button", "last-played-continue", "Continue");
    play.type = "button";
    play.setAttribute("aria-label", `Continue ${title} from ${time}`);
    play.onclick = () => continueWatching(entry);

    const remove = element("button", "last-played-remove", "Remove");
    remove.type = "button";
    remove.title = "Remove from Last played and clear the saved position";
    remove.setAttribute("aria-label", `Remove ${title} from Last played`);
    remove.onclick = async () => {
      remove.disabled = true;
      try {
        await window.videoProgress.clear(item.id);
        await refresh();
      } catch (error) {
        showStatus(error.message || "Unable to remove this video from Last played.");
        remove.disabled = false;
      }
    };
    actions.append(play, remove);
    body.append(heading, position, progress, when, actions);
    card.append(image, body);
    return card;
  }

  function render(force = false) {
    const visible = state.view === "library" && !searchEl.value.trim();
    section.hidden = !visible;
    if (!visible) return;

    content.hidden = collapsed;
    toggle.textContent = collapsed ? "Show" : "Hide";
    toggle.setAttribute("aria-expanded", String(!collapsed));

    const filtered = entries.filter((entry) => entry.item && !entry.item.missing && matchesLibrary(entry.item));
    const signature = JSON.stringify([
      collapsed,
      filtered.map((entry) => [
        entry.item.id, entry.item.title, entry.item.seriesName, entry.item.showTitle,
        entry.item.season, entry.item.episode, entry.item.posterVersion,
        Math.floor(entry.position), entry.duration, lastPlayedText(entry.updatedUtc)
      ])
    ]);
    if (!force && signature === rendered) return;
    rendered = signature;

    const scroll = list.scrollLeft;
    const focused = list.contains(document.activeElement) ? document.activeElement : null;
    const focusedId = focused?.closest(".last-played-card")?.dataset.id;
    const focusedClass = focused?.className;
    list.replaceChildren(...filtered.map(createEntry));
    list.scrollLeft = scroll;
    if (focusedId) {
      const card = [...list.children].find((node) => node.dataset.id === focusedId);
      const target = card && [...card.querySelectorAll("button")].find((button) => button.className === focusedClass);
      target?.focus({ preventScroll: true });
    }
    if (!filtered.length) {
      showStatus("Videos you start watching will appear here so you can continue where you stopped.");
      status.dataset.empty = "true";
    } else if (status.dataset.empty === "true") {
      showStatus("");
      delete status.dataset.empty;
    }
  }

  async function refresh() {
    const request = ++sequence;
    try {
      const result = await loadEntries();
      if (request !== sequence) return;
      entries = result;
      if (status.dataset.error === "true") {
        showStatus("");
        delete status.dataset.error;
      }
      render();
    } catch {
      if (request !== sequence) return;
      render();
      delete status.dataset.empty;
      status.dataset.error = "true";
      showStatus("Unable to load last played videos. Try refreshing the page.");
    }
  }

  function schedule() {
    clearTimeout(timer);
    timer = setTimeout(refresh, 150);
  }

  toggle.onclick = () => {
    collapsed = !collapsed;
    try { localStorage.setItem(collapseKey, collapsed ? "1" : "0"); } catch { /* Remember for this page. */ }
    render(true);
  };

  document.addEventListener("browse-changed", () => render());
  document.addEventListener("playback-progress-changed", () => {
    if (!detailEl.open) schedule();
  });
  document.addEventListener("popout-stopped", schedule);
  document.addEventListener("popout-changed", schedule);
  document.addEventListener("library-refreshed", schedule);
  detailEl.addEventListener("close", schedule);
  window.addEventListener("storage", (event) => {
    if (!event.key || event.key.startsWith("benos.progress.") || event.key === "benos.lastPlayed.v1") schedule();
  });
  window.addEventListener("focus", schedule);
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "hidden") window.videoProgress.save();
    else schedule();
  });

  refresh();
})();
