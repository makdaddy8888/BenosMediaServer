(() => {
  const $ = (id) => document.getElementById(id);
  const video = playerEl;
  const wrap = $("player-wrap");
  const actions = document.querySelector("#detail .fullscreen-actions");
  const storageKey = "benos.subtitles.v1";
  const fonts = {
    Arial: "Arial, sans-serif",
    Verdana: "Verdana, sans-serif",
    "Trebuchet MS": '"Trebuchet MS", sans-serif',
    Georgia: "Georgia, serif",
    "Times New Roman": '"Times New Roman", serif',
    "Courier New": '"Courier New", monospace',
    "Comic Sans MS": '"Comic Sans MS", cursive'
  };
  const defaults = { enabled: false, autoOnline: true, font: "Arial", size: 24, color: "#ffffff" };
  let prefs = { ...defaults };
  try { prefs = { ...defaults, ...JSON.parse(localStorage.getItem(storageKey) || "{}") }; }
  catch { /* Use default settings. */ }
  if (!Object.hasOwn(fonts, prefs.font)) prefs.font = defaults.font;
  prefs.size = Math.min(72, Math.max(14, Number(prefs.size) || 24));
  if (!/^#[0-9a-f]{6}$/i.test(prefs.color)) prefs.color = defaults.color;

  let item = null;
  let session = 0;
  let operation = 0;
  let controller = null;
  let operationController = null;
  let list = { tracks: [], onlineAllowed: false, notice: null };
  let selected = "";
  let cues = [];
  let offset = 0;
  let textTrack = null;
  let popup = null;
  let changing = false;

  function el(tag, text, id) {
    const node = document.createElement(tag);
    if (text) node.textContent = text;
    if (id) node.id = id;
    if (tag === "button") node.type = "button";
    return node;
  }
  function label(text, control) {
    const node = el("label");
    node.append(el("span", text), control);
    return node;
  }
  function save() {
    try { localStorage.setItem(storageKey, JSON.stringify(prefs)); } catch { /* Settings still apply for this session. */ }
  }

  const toggle = el("button", "Subtitles", "subtitle-toggle");
  toggle.setAttribute("aria-expanded", "false");
  toggle.setAttribute("aria-controls", "subtitle-panel");
  $("popout-video").before(toggle);

  const fullscreenToggle = el("button", "Subtitles", "subtitle-fullscreen-toggle");
  fullscreenToggle.hidden = true;

  const panel = el("section", "", "subtitle-panel");
  panel.hidden = true;
  panel.setAttribute("aria-label", "Subtitle settings");

  const heading = el("div", "", "subtitle-heading");
  const close = el("button", "Done", "subtitle-close");
  heading.append(el("h3", "English subtitles"), close);

  const trackSelect = el("select", "", "subtitle-track");
  const enable = el("button", "Show English subtitles", "subtitle-enable");
  enable.className = "primary";
  const trackRow = el("div");
  trackRow.className = "subtitle-row";
  trackRow.append(label("Subtitles", trackSelect), enable);

  const status = el("p", "", "subtitle-status");
  status.setAttribute("role", "status");

  const font = el("select", "", "subtitle-font");
  for (const name of Object.keys(fonts)) {
    const option = el("option", name);
    option.value = name;
    font.append(option);
  }
  const size = el("input", "", "subtitle-size");
  size.type = "range";
  size.min = "14";
  size.max = "72";
  size.step = "1";
  const sizeOutput = el("output", "", "subtitle-size-output");
  const sizeWrap = el("div");
  sizeWrap.className = "subtitle-size-wrap";
  sizeWrap.append(size, sizeOutput);
  const color = el("input", "", "subtitle-color");
  color.type = "color";
  const reset = el("button", "Reset appearance", "subtitle-reset");

  const appearance = el("div");
  appearance.className = "subtitle-appearance";
  appearance.append(label("Font", font), label("Font size", sizeWrap), label("Colour", color), reset);
  const preview = el("div", "Subtitle preview", "subtitle-preview");

  const online = el("div", "", "subtitle-online");
  const auto = el("input", "", "subtitle-auto");
  auto.type = "checkbox";
  const autoLabel = el("label");
  autoLabel.className = "subtitle-check";
  autoLabel.append(auto, el("span", "Automatically find English subtitles online when this video has none"));

  const searchTitle = el("input", "", "subtitle-search-title");
  searchTitle.type = "text";
  searchTitle.maxLength = 300;
  const searchYear = el("input", "", "subtitle-search-year");
  searchYear.type = "number";
  searchYear.min = "1800";
  searchYear.max = "2200";
  const search = el("button", "Search online", "subtitle-search");
  const searchRow = el("div");
  searchRow.className = "subtitle-row subtitle-search-row";
  const yearLabel = label("Year", searchYear);
  searchRow.append(label("Search title", searchTitle), yearLabel, search);
  const results = el("div", "", "subtitle-results");
  online.append(autoLabel, searchRow, results);

  const upload = el("input", "", "subtitle-upload");
  upload.type = "file";
  upload.accept = ".srt,.vtt,.ass,.ssa";

  const earlier = el("button", "−0.5 s", "subtitle-earlier");
  earlier.setAttribute("aria-label", "Show subtitles half a second earlier");
  const later = el("button", "+0.5 s", "subtitle-later");
  later.setAttribute("aria-label", "Show subtitles half a second later");
  const timingText = el("span", "0 s", "subtitle-timing");
  const timing = el("div");
  timing.className = "subtitle-timing";
  timing.append(el("span", "Timing"), earlier, timingText, later);
  const extras = el("div");
  extras.className = "subtitle-row subtitle-extras";
  extras.append(label("Load an English subtitle file", upload), timing);

  panel.append(heading, trackRow, status, appearance, preview, online, extras);
  actions.after(panel);

  const cueStyle = el("style", "", "subtitle-cue-style");
  document.head.append(cueStyle);

  function applyStyle() {
    font.value = prefs.font;
    size.value = String(prefs.size);
    sizeOutput.textContent = `${prefs.size} px`;
    color.value = prefs.color;
    auto.checked = Boolean(prefs.autoOnline);
    cueStyle.textContent =
      `#player::cue { font-family: ${fonts[prefs.font]}; font-size: ${prefs.size}px; color: ${prefs.color}; background-color: rgba(0,0,0,.72); }`;
    preview.style.fontFamily = fonts[prefs.font];
    preview.style.fontSize = `${prefs.size}px`;
    preview.style.color = prefs.color;
    syncPopupStyle();
  }

  function syncPopupStyle() {
    if (!popup || popup.win.closed) return;
    const doc = popup.win.document;
    let style = doc.getElementById("subtitle-popup-style");
    if (!style) {
      style = doc.createElement("style");
      style.id = "subtitle-popup-style";
      doc.head.append(style);
    }
    style.textContent = panelCss() + "\n" + cueStyle.textContent;
  }

  function panelCss() {
    const sheet = [...document.styleSheets].find((s) => s.href && new URL(s.href).pathname === "/subtitles.css");
    if (!sheet) return "";
    try { return [...sheet.cssRules].map((r) => r.cssText).join("\n"); }
    catch { return ""; }
  }

  function setStatus(message, error = false) {
    status.textContent = message || "";
    status.classList.toggle("subtitle-error", error);
  }

  function updateButtons() {
    const text = selected ? "Subtitles: English" : "Subtitles";
    toggle.textContent = text;
    fullscreenToggle.textContent = text;
    if (popup) popup.button.textContent = text;
    toggle.setAttribute("aria-expanded", String(!panel.hidden));
    enable.hidden = Boolean(selected);
  }

  function setOpen(open) {
    panel.hidden = !open;
    updateButtons();
  }

  function renderTracks() {
    trackSelect.replaceChildren();
    const off = el("option", "Off");
    off.value = "";
    trackSelect.append(off);
    for (const track of list.tracks) {
      const option = el("option", track.label);
      option.value = track.id;
      trackSelect.append(option);
    }
    trackSelect.value = selected;
    online.hidden = !list.onlineAllowed;
    updateButtons();
  }

  function base(id = item.id) {
    return `/api/library/items/${encodeURIComponent(id)}/subtitles`;
  }

  async function request(url, options = {}) {
    const response = await fetch(url, options);
    if (!response.ok) {
      let message = `Subtitle request failed (${response.status}).`;
      try {
        const body = await response.json();
        message = body.error || body.detail || body.title || message;
      } catch { /* Use the status message. */ }
      throw new Error(message);
    }
    return response;
  }

  function post(url, body, signal) {
    return request(url, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
      body: JSON.stringify(body || {}),
      signal
    }).then((r) => r.json());
  }

  function beginOperation() {
    operationController?.abort();
    operationController = new AbortController();
    operation++;
    const currentSession = session;
    const currentOperation = operation;
    return {
      signal: operationController.signal,
      valid: () => currentSession === session && currentOperation === operation && item !== null
    };
  }

  function parse(content) {
    const result = [];
    const seconds = (value) => value.replace(",", ".").split(":").reduce((total, part) => total * 60 + Number(part), 0);
    for (const block of content.replace(/\r/g, "").split(/\n\s*\n/)) {
      const lines = block.split("\n");
      const index = lines.findIndex((line) => line.includes("-->"));
      if (index < 0) continue;
      const match = lines[index].match(/([\d:.]+)\s*-->\s*([\d:.]+)/);
      if (!match) continue;
      const text = lines.slice(index + 1).join("\n").trim();
      if (text) result.push({ start: seconds(match[1]), end: seconds(match[2]), text });
    }
    return result;
  }

  function renderCues() {
    changing = true;
    try {
      if (!textTrack || ![...video.textTracks].includes(textTrack)) {
        textTrack = video.addTextTrack("subtitles", "English", "en");
      }
      textTrack.mode = "hidden";
      for (const cue of [...(textTrack.cues || [])]) textTrack.removeCue(cue);
      for (const cue of cues) {
        const end = cue.end + offset;
        if (end <= 0) continue;
        textTrack.addCue(new VTTCue(Math.max(0, cue.start + offset), end, cue.text));
      }
      for (const other of video.textTracks) {
        if (other !== textTrack && (other.kind === "subtitles" || other.kind === "captions"))
          other.mode = "disabled";
      }
      textTrack.mode = selected ? "showing" : "disabled";
    } finally {
      setTimeout(() => { changing = false; }, 0);
    }
  }

  function clearCues() {
    selected = "";
    cues = [];
    if (textTrack) {
      changing = true;
      textTrack.mode = "hidden";
      for (const cue of [...(textTrack.cues || [])]) textTrack.removeCue(cue);
      textTrack.mode = "disabled";
      setTimeout(() => { changing = false; }, 0);
    }
    renderTracks();
  }

  function showTiming() {
    timingText.textContent = `${offset > 0 ? "+" : ""}${offset.toFixed(1).replace(/\.0$/, "")} s`;
  }

  async function activate(trackId, op = beginOperation()) {
    if (!item) return false;
    if (!trackId) {
      clearCues();
      setStatus("Subtitles are off.");
      return true;
    }
    const id = item.id;
    setStatus("Loading English subtitles…");
    try {
      const response = await request(`${base(id)}/${encodeURIComponent(trackId)}`, { signal: op.signal });
      const content = await response.text();
      if (!op.valid()) return false;
      const parsed = parse(content);
      if (!parsed.length) throw new Error("This subtitle track is empty.");
      cues = parsed;
      selected = trackId;
      renderCues();
      renderTracks();
      setStatus(list.notice || "");
      return true;
    } catch (error) {
      if (op.valid() && error.name !== "AbortError") setStatus(error.message, true);
      return false;
    }
  }

  async function refreshList(signal) {
    const current = session;
    const data = await request(base(), { signal }).then((r) => r.json());
    if (current === session) {
      list = data;
      renderTracks();
    }
    return data;
  }

  async function enableSubtitles() {
    if (!item) return;
    prefs.enabled = true;
    save();
    const op = beginOperation();
    const id = item.id;
    try {
      setStatus("Checking for English subtitles…");
      await refreshList(op.signal);
      if (!op.valid()) return;
      const full = list.tracks.filter((t) => !t.forced);
      for (const track of full) {
        if (await activate(track.id, op)) return;
        if (!op.valid()) return;
      }
      if (list.onlineAllowed && prefs.autoOnline) {
        setStatus("Finding English subtitles online…");
        try {
          const previous = new Set(list.tracks.map((t) => t.id));
          const track = await post(`${base(id)}/auto`, {}, op.signal);
          if (!op.valid()) return;
          await refreshList(op.signal);
          if (!op.valid()) return;
          if (await activate(track.id, op)) {
            if (op.valid() && !previous.has(track.id)) setStatus("English subtitles downloaded and saved.");
          }
          return;
        } catch (error) {
          if (!op.valid()) return;
          const forced = list.tracks.find((t) => t.forced);
          if (forced && await activate(forced.id, op)) {
            if (op.valid()) setStatus(`${error.message} Showing the available forced subtitles.`);
          } else if (op.valid()) {
            setStatus(error.message, true);
          }
          return;
        }
      }
      const forced = list.tracks.find((t) => t.forced);
      if (forced && await activate(forced.id, op)) return;
      if (op.valid()) {
        setStatus(list.onlineAllowed
          ? "No English subtitles are stored for this video. Search online or load a subtitle file."
          : "No English subtitles are stored for this video. You can load a subtitle file. Home videos stay on this computer.");
      }
    } catch (error) {
      if (op.valid() && error.name !== "AbortError") setStatus(error.message, true);
    }
  }

  function turnOff() {
    beginOperation();
    prefs.enabled = false;
    save();
    clearCues();
    setStatus("Subtitles are off.");
  }

  let initialTitle = "";
  let initialYear = "";

  async function start(next) {
    controller?.abort();
    operationController?.abort();
    session++;
    operation++;
    item = next;
    controller = new AbortController();
    const current = session;
    list = { tracks: [], onlineAllowed: false, notice: null };
    offset = 0;
    showTiming();
    clearCues();
    results.replaceChildren();
    upload.value = "";
    const series = Boolean(next.isSeries || next.mediaKind === "episode");
    initialTitle = series ? (next.seriesName || next.showTitle || next.title || "") : (next.title || "");
    initialYear = !series && next.year ? String(next.year) : "";
    searchTitle.value = initialTitle;
    searchYear.value = initialYear;
    yearLabel.hidden = series;
    setStatus("Checking for English subtitles…");

    if (prefs.enabled) {
      await enableSubtitles();
      return;
    }
    try {
      await refreshList(controller.signal);
      if (current !== session) return;
      if (list.tracks.length) {
        setStatus(list.notice || "English subtitles are available for this video.");
      } else {
        setStatus([
          list.notice,
          list.onlineAllowed
            ? "No English subtitles are stored for this video. Show English subtitles to find them online."
            : "No English subtitles are stored for this video. You can load a subtitle file."
        ].filter(Boolean).join(" "));
      }
    } catch (error) {
      if (current === session && error.name !== "AbortError") setStatus(error.message, true);
    }
  }

  function stop() {
    controller?.abort();
    operationController?.abort();
    session++;
    operation++;
    item = null;
    clearCues();
    setOpen(false);
  }

  toggle.onclick = () => setOpen(panel.hidden);
  fullscreenToggle.onclick = () => setOpen(panel.hidden);
  close.onclick = () => setOpen(false);
  enable.onclick = enableSubtitles;
  trackSelect.onchange = async () => {
    const value = trackSelect.value;
    if (!value) {
      turnOff();
      return;
    }
    prefs.enabled = true;
    save();
    clearCues();
    trackSelect.value = value;
    const ok = await activate(value);
    if (!ok) trackSelect.value = selected;
  };

  font.onchange = () => { prefs.font = font.value; applyStyle(); save(); };
  size.oninput = () => { prefs.size = Number(size.value); applyStyle(); save(); };
  color.oninput = () => { prefs.color = color.value; applyStyle(); save(); };
  reset.onclick = () => {
    prefs.font = defaults.font;
    prefs.size = defaults.size;
    prefs.color = defaults.color;
    applyStyle();
    save();
  };
  auto.onchange = () => { prefs.autoOnline = auto.checked; save(); };

  function changeTiming(delta) {
    offset += delta;
    showTiming();
    if (selected) renderCues();
  }
  earlier.onclick = () => changeTiming(-0.5);
  later.onclick = () => changeTiming(0.5);

  async function searchOnline() {
    if (!item || !list.onlineAllowed) return;
    const current = session;
    const id = item.id;
    const title = searchTitle.value.trim();
    const year = searchYear.value ? Number(searchYear.value) : null;
    const changed = title !== initialTitle || searchYear.value !== initialYear;
    search.disabled = true;
    results.replaceChildren();
    setStatus("Searching online for English subtitles…");
    try {
      const body = changed ? { title: title || null, year } : {};
      const data = await post(`${base(id)}/search`, body, controller.signal);
      if (current !== session) return;
      if (!data.results.length) {
        setStatus(data.message || "No English subtitles were found online.");
        return;
      }
      setStatus(`English subtitles found for ${data.matchedTitle}.`);
      for (const result of data.results) {
        const row = el("div");
        row.className = "subtitle-result";
        const info = el("div");
        info.append(el("span", result.label), el("small", result.provider));
        const download = el("button", "Use these subtitles");
        download.onclick = async () => {
          const op = beginOperation();
          download.disabled = true;
          setStatus("Downloading English subtitles…");
          try {
            const track = await post(`${base(id)}/download`, { key: result.key }, op.signal);
            if (!op.valid()) return;
            await refreshList(op.signal);
            if (!op.valid()) return;
            prefs.enabled = true;
            save();
            offset = 0;
            showTiming();
            if (await activate(track.id, op) && op.valid()) {
              results.replaceChildren();
              setStatus("English subtitles downloaded and saved.");
            }
          } catch (error) {
            if (op.valid() && error.name !== "AbortError") setStatus(error.message, true);
          } finally {
            download.disabled = false;
          }
        };
        row.append(info, download);
        results.append(row);
      }
    } catch (error) {
      if (current === session && error.name !== "AbortError") setStatus(error.message, true);
    } finally {
      search.disabled = false;
    }
  }
  search.onclick = searchOnline;
  for (const input of [searchTitle, searchYear]) {
    input.addEventListener("keydown", (event) => {
      if (event.key === "Enter") {
        event.preventDefault();
        searchOnline();
      }
    });
  }

  upload.onchange = async () => {
    const file = upload.files?.[0];
    if (!file || !item) return;
    if (file.size > 5 * 1024 * 1024) {
      setStatus("Choose a subtitle file smaller than 5 MB.", true);
      upload.value = "";
      return;
    }
    const op = beginOperation();
    try {
      setStatus("Loading subtitle file…");
      const response = await request(`${base()}/upload?fileName=${encodeURIComponent(file.name)}`, {
        method: "POST",
        headers: { "Content-Type": "application/octet-stream", "X-Benos-Request": "1" },
        body: file,
        signal: op.signal
      });
      const track = await response.json();
      if (!op.valid()) return;
      await refreshList(op.signal);
      if (!op.valid()) return;
      prefs.enabled = true;
      save();
      offset = 0;
      showTiming();
      await activate(track.id, op);
    } catch (error) {
      if (op.valid() && error.name !== "AbortError") setStatus(error.message, true);
    } finally {
      upload.value = "";
    }
  };

  video.addEventListener("loadedmetadata", () => {
    if (selected && cues.length) renderCues();
  });

  video.textTracks.addEventListener("change", () => {
    if (changing || !textTrack || !item) return;
    if (selected && textTrack.mode !== "showing") {
      turnOff();
    } else if (!selected && textTrack.mode === "showing") {
      textTrack.mode = "disabled";
      enableSubtitles();
    }
  });

  function place() {
    if (popup && !popup.win.closed) {
      const doc = popup.win.document;
      const fullscreen = doc.fullscreenElement;
      fullscreenToggle.hidden = true;
      if (fullscreen && fullscreen === popup.stage) {
        fullscreen.append(panel);
        fullscreenToggle.hidden = false;
        fullscreen.append(fullscreenToggle);
        panel.classList.add("subtitle-floating");
      } else {
        popup.stage.after(panel);
        panel.classList.remove("subtitle-floating");
      }
      panel.classList.add("subtitle-in-popup");
      syncPopupStyle();
      return;
    }
    panel.classList.remove("subtitle-in-popup");
    if (document.fullscreenElement === wrap) {
      wrap.append(fullscreenToggle, panel);
      fullscreenToggle.hidden = false;
      panel.classList.add("subtitle-floating");
    } else {
      actions.after(panel);
      fullscreenToggle.hidden = true;
      panel.classList.remove("subtitle-floating");
    }
  }

  document.addEventListener("fullscreenchange", place);

  function escape(event) {
    if (event.key === "Escape" && !panel.hidden) {
      event.preventDefault();
      event.stopImmediatePropagation();
      setOpen(false);
    }
  }
  document.addEventListener("keydown", escape, true);

  window.videoSubtitles = {
    start,
    attach(win, header, stage) {
      const button = win.document.createElement("button");
      button.type = "button";
      button.id = "popout-subtitles";
      button.textContent = "Subtitles";
      button.onclick = () => setOpen(panel.hidden);
      header.append(button);
      popup = { win, stage, button };
      win.document.addEventListener("fullscreenchange", place);
      win.document.addEventListener("keydown", escape, true);
      place();
      updateButtons();
      if (selected) renderCues();
    },
    detach() {
      if (popup) {
        try {
          popup.win.document.removeEventListener("keydown", escape, true);
          popup.win.document.removeEventListener("fullscreenchange", place);
        } catch { /* The window may already be closed. */ }
      }
      popup = null;
      place();
      updateButtons();
      if (selected) renderCues();
    }
  };

  document.addEventListener("playback-opened", (event) => start(event.detail));
  detailEl.addEventListener("close", () => {
    if (!detailEl.open && !window.videoPopout?.isOpen()) stop();
  });
  document.addEventListener("popout-stopped", stop);

  applyStyle();
  renderTracks();
})();
