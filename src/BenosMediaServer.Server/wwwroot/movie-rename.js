(() => {
  const $ = (id) => document.getElementById(id);
  const area = document.createElement("section");
  area.id = "movie-rename";
  area.className = "movie-rename";
  area.hidden = true;
  $("movie-update-status").after(area);

  let sequence = 0;
  let busy = false;
  let notice = null;

  function element(tag, text, className) {
    const node = document.createElement(tag);
    if (text !== undefined && text !== null) node.textContent = text;
    if (className) node.className = className;
    return node;
  }

  function button(id, text, action, primary = false) {
    const node = element("button", text, primary ? "primary" : "");
    node.type = "button";
    node.id = id;
    node.onclick = action;
    return node;
  }

  async function request(url, body) {
    const response = await fetch(url, body === undefined ? {} : {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
      body: JSON.stringify(body)
    });
    let data = null;
    try { data = await response.json(); } catch { /* Show a general error below. */ }
    if (!response.ok)
      throw new Error(data?.error || `Unable to rename the file (${response.status}).`);
    return data;
  }

  const endpoint = (id) => `/api/library/items/${encodeURIComponent(id)}/rename`;

  function isMovie(item) {
    if (!item) return false;
    const library = state.libraries.find((entry) => entry.id === item.libraryId);
    return library?.kind === "movies" && item.mediaKind !== "homevideo" && !item.isSeries;
  }

  async function load(showPreview = false) {
    const item = currentDetail;
    const token = ++sequence;
    if (!isMovie(item) || !detailEl.open) {
      area.hidden = true;
      area.replaceChildren();
      return;
    }
    try {
      const data = await request(endpoint(item.id));
      if (token !== sequence || currentDetail?.id !== item.id || !detailEl.open) return;
      render(item.id, data, showPreview);
    } catch (error) {
      if (token === sequence) {
        area.hidden = false;
        area.replaceChildren(element("p", error.message, "meta"));
      }
    }
  }

  function fileList(files) {
    const list = element("ul", null, "movie-rename-files");
    for (const file of files) {
      const row = element("li");
      row.append(element("div", file.from, "meta"), element("div", `→ ${file.to}`));
      list.append(row);
    }
    return list;
  }

  function render(id, data, showPreview) {
    area.replaceChildren();
    const preview = data.preview;
    const message = notice?.id === id ? notice.message : null;
    const needsRename = preview && preview.currentFileName !== preview.newFileName;
    if (!needsRename && !data.undo && !data.error && !message) {
      area.hidden = true;
      return;
    }
    area.hidden = false;

    if (message) {
      const status = element("p", message, "meta");
      status.setAttribute("role", "status");
      area.append(status);
    }
    if (data.error) area.append(element("p", data.error, "meta"));

    const actions = element("div", null, "movie-rename-actions");
    if (needsRename) {
      actions.append(button("movie-rename-open", "Rename file to match title", () => load(true)));
    }
    if (data.undo) {
      actions.append(button("movie-rename-undo", "Undo rename", () => showUndo(id, data)));
    }

    if (showPreview && needsRename) {
      const panel = element("div", null, "movie-search-panel");
      panel.append(
        element("h3", "Rename file on hard drive"),
        element("p", `This renames the file to match the online title "${preview.title}". The file stays in the same folder.`, "meta"),
        fileList(preview.files)
      );
      if (preview.note) panel.append(element("p", preview.note, "meta"));

      let updateTitle = null;
      if (preview.titleDiffers) {
        const label = element("label", null, "movie-replace");
        updateTitle = element("input");
        updateTitle.type = "checkbox";
        updateTitle.id = "movie-rename-update-title";
        updateTitle.checked = true;
        label.append(updateTitle, element("span",
          `Also change the title shown in the library from "${preview.displayTitle}" to "${preview.title}"`));
        panel.append(label);
      }

      const error = element("p", preview.error || "", "movie-rename-error");
      error.setAttribute("role", "alert");
      panel.append(error);

      const confirm = button("movie-rename-confirm", "Rename file", () => perform(id, endpoint(id), {
        currentFileName: preview.currentFileName,
        newFileName: preview.newFileName,
        files: preview.files,
        updateTitle: Boolean(updateTitle?.checked)
      }, panel, error), true);
      confirm.disabled = Boolean(preview.error);
      const controls = element("div", null, "movie-rename-actions");
      controls.append(confirm, button("movie-rename-cancel", "Cancel", () => load(false)));
      panel.append(controls);
      area.append(panel);
      panel.scrollIntoView({ block: "nearest" });
    } else if (actions.childElementCount) {
      area.append(actions);
    }
  }

  function showUndo(id, data) {
    const panel = element("div", null, "movie-search-panel");
    panel.append(element("h3", "Restore previous filename"), fileList(data.undo.files));
    const error = element("p", "", "movie-rename-error");
    error.setAttribute("role", "alert");
    const controls = element("div", null, "movie-rename-actions");
    controls.append(
      button("movie-rename-undo-confirm", "Restore filename",
        () => perform(id, `${endpoint(id)}/undo`, { historyId: data.undo.historyId }, panel, error), true),
      button("movie-rename-cancel", "Cancel", () => load(false))
    );
    panel.append(error, controls);
    area.replaceChildren(panel);
  }

  async function perform(id, url, body, panel, error) {
    if (busy) return;
    if (window.watchEditor?.isOpen()) {
      error.textContent = "Save or close the details editor before renaming this file.";
      return;
    }
    busy = true;
    ++sequence;
    const controls = [...panel.querySelectorAll("button, input")];
    controls.forEach((control) => { control.disabled = true; });
    error.textContent = "";

    const position = Number.isFinite(playerEl.currentTime) ? playerEl.currentTime : 0;
    window.videoProgress?.suspend();
    playbackController?.abort();
    playbackController = null;
    playerEl.pause();
    playerEl.removeAttribute("src");
    playerEl.load();

    let succeeded = false;
    try {
      const result = await request(url, body);
      succeeded = true;
      notice = { id, message: result.message };
      if (currentDetail?.id === id && detailEl.open) renderDetail(result.item);
      if (typeof cardCache !== "undefined") cardCache.clear();
      await loadItems();
    } catch (failure) {
      error.textContent = failure.message;
    } finally {
      busy = false;
      if (currentDetail?.id === id && detailEl.open) {
        const item = currentDetail;
        const restore = () => {
          if (position > 0 && currentDetail?.id === id) {
            try { playerEl.currentTime = position; } catch { /* Playback can start from the beginning. */ }
          }
        };
        if (!/\.(mts|m2ts|ts)$/i.test(item.fileName)) {
          playerEl.addEventListener("loadedmetadata", restore, { once: true });
          playerEl.src = `/api/library/items/${encodeURIComponent(id)}/stream`;
        } else {
          request(`/api/library/items/${encodeURIComponent(id)}/playback`).then((playback) => {
            if (currentDetail?.id === id && detailEl.open) {
              playerEl.addEventListener("loadedmetadata", restore, { once: true });
              playerEl.src = playback.url;
            }
          }).catch(() => showPlaybackStatus("Unable to prepare this video for playback. Close this window and try again."));
        }
        if (!succeeded) controls.forEach((control) => { control.disabled = false; });
      }
    }
  }

  document.addEventListener("detail-rendered", () => {
    if (notice && notice.id !== currentDetail?.id) notice = null;
    if (area.dataset.item !== currentDetail?.id) {
      area.hidden = true;
      area.replaceChildren();
    }
    area.dataset.item = currentDetail?.id || "";
    // The dialog opens after the first render, so wait until the current call finishes.
    setTimeout(() => load(false), 0);
  });

  detailEl.addEventListener("close", () => {
    if (detailEl.open) return;
    ++sequence;
    notice = null;
    area.hidden = true;
    area.replaceChildren();
  });
})();
