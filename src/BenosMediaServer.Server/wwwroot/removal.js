(() => {
  const $ = (id) => document.getElementById(id);
  const dialog = $("remove-dialog");
  const listDialog = $("removed-dialog");
  let target = null;
  let busy = false;
  let wasPlaying = false;
  let noticeTimer = 0;
  let openToken = 0;

  function showError(id, message) {
    $(id).textContent = message || "";
    $(id).hidden = !message;
  }

  async function request(url, body) {
    const options = body === undefined ? {} : {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
      body: JSON.stringify(body)
    };
    const response = await fetch(url, options);
    if (!response.ok) {
      let message = `The request failed (${response.status}).`;
      try {
        const data = await response.json();
        message = data.error || message;
      } catch {
        // Use the default message.
      }
      throw new Error(message);
    }
    return response.json();
  }

  function notice(message) {
    const element = $("removal-notice");
    element.textContent = message;
    element.hidden = false;
    clearTimeout(noticeTimer);
    noticeTimer = setTimeout(() => { element.hidden = true; }, 5000);
  }

  async function reloadLibrary() {
    cardCache.clear();
    document.dispatchEvent(new CustomEvent("library-refreshed"));
    try {
      await loadLibraries();
      await loadItems();
    } catch (error) {
      notice(`The change was saved, but the library could not be reloaded. ${error.message}`);
    }
  }

  function selectedMode() {
    return document.querySelector('input[name="remove-mode"]:checked')?.value || "hide";
  }

  function updateConfirm() {
    const mode = selectedMode();
    const button = $("remove-confirm");
    button.textContent = mode === "hide" ? "Remove from list"
      : mode === "trash" ? "Move file to trash" : "Delete permanently";
    button.className = mode === "hide" ? "primary" : "danger removal-danger";
  }

  function openRemoval(item, fromRemovedList = false) {
    target = { item, fromRemovedList };
    const token = ++openToken;
    $("remove-heading").textContent = fromRemovedList ? "Delete video file" : "Remove video";
    $("remove-title").textContent = item.title || item.fileName;
    const location = item.filePath || item.relativePath || item.fileName;
    $("remove-file").textContent = `${location} (${formatBytes(item.sizeBytes)})`;
    showError("remove-error", "");
    $("remove-duplicates").hidden = true;
    $("remove-duplicate-list").replaceChildren();

    for (const label of document.querySelectorAll(".remove-option")) {
      const input = label.querySelector("input");
      let available = true;
      if (fromRemovedList && input.value === "hide") available = false;
      if (fromRemovedList && item.mode === "trash" && input.value === "trash") available = false;
      label.hidden = !available;
      input.disabled = !available;
      input.checked = false;
    }
    const initial = !fromRemovedList ? "hide" : item.mode === "trash" ? "permanent" : "trash";
    document.querySelector(`input[name="remove-mode"][value="${initial}"]`).checked = true;
    updateConfirm();

    if (!fromRemovedList) {
      window.watchRemoval?.begin();
      wasPlaying = !playerEl.paused && !playerEl.ended;
      playerEl.pause();
    }
    dialog.showModal();
    $("remove-cancel").focus();

    if (!fromRemovedList) {
      request(`/api/library/items/${encodeURIComponent(item.id)}`)
        .then((fresh) => {
          if (token !== openToken || !dialog.open) return;
          target.item = { ...target.item, ...fresh };
          $("remove-file").textContent =
            `${fresh.filePath || fresh.relativePath || fresh.fileName} (${formatBytes(fresh.sizeBytes)})`;
        })
        .catch(() => {});
      request("/api/library/items")
        .then((items) => {
          if (token !== openToken || !dialog.open) return;
          const normalize = (value) => (value || "").trim().toLocaleLowerCase();
          const title = normalize(item.title || item.fileName);
          const duplicates = items.filter((other) =>
            other.id !== item.id &&
            normalize(other.title || other.fileName) === title &&
            (!item.showTitle || normalize(other.showTitle) === normalize(item.showTitle)) &&
            (item.season == null || other.season === item.season) &&
            (item.episode == null || other.episode === item.episode));
          if (!duplicates.length) return;
          for (const other of duplicates) {
            const entry = document.createElement("li");
            const library = state.libraries.find((lib) => lib.id === other.libraryId);
            entry.textContent = [
              library ? library.name : "",
              other.relativePath || other.fileName,
              formatBytes(other.sizeBytes)
            ].filter(Boolean).join(" · ");
            $("remove-duplicate-list").appendChild(entry);
          }
          $("remove-duplicates").hidden = false;
        })
        .catch(() => {});
    }
  }

  function cancelRemoval() {
    if (busy) return;
    const current = target;
    dialog.close();
    target = null;
    openToken++;
    if (current && !current.fromRemovedList) {
      window.watchRemoval?.cancel();
      if (wasPlaying && detailEl.open && playerEl.hasAttribute("src")) {
        playerEl.play().catch(() => {});
      }
    }
    wasPlaying = false;
  }

  $("remove-video").onclick = () => {
    if (!currentDetail) return;
    if (window.watchEditor?.isOpen()) {
      showPlaybackStatus("Save or close the details panel before removing this video.");
      return;
    }
    openRemoval(currentDetail);
  };

  for (const input of document.querySelectorAll('input[name="remove-mode"]')) {
    input.addEventListener("change", updateConfirm);
  }
  $("remove-cancel").onclick = cancelRemoval;
  dialog.addEventListener("cancel", (event) => {
    event.preventDefault();
    cancelRemoval();
  });

  $("remove-form").onsubmit = async (event) => {
    event.preventDefault();
    if (!target || busy) return;
    const current = target;
    const mode = selectedMode();
    busy = true;
    showError("remove-error", "");
    const controls = [...dialog.querySelectorAll("button, input")];
    const previouslyDisabled = controls.map((control) => control.disabled);
    controls.forEach((control) => { control.disabled = true; });

    try {
      if (!current.fromRemovedList && mode !== "hide") {
        playbackController?.abort();
        playbackController = null;
        playerEl.pause();
        playerEl.removeAttribute("src");
        playerEl.load();
      }
      const id = encodeURIComponent(current.item.id);
      const url = current.fromRemovedList
        ? `/api/removed/${id}/delete`
        : `/api/library/items/${id}/remove`;
      await request(url, { mode });
      dialog.close();
      target = null;
      openToken++;
      wasPlaying = false;

      if (!current.fromRemovedList) {
        playbackController?.abort();
        playbackController = null;
        playerEl.pause();
        playerEl.removeAttribute("src");
        playerEl.load();
        if (window.watchRemoval) window.watchRemoval.finish(current.item.id);
        else detailEl.close();
      }
      notice(mode === "hide" ? "Video removed from the list. The file is still on the hard drive."
        : mode === "trash" ? "Video moved to the media server trash."
        : "Video permanently deleted from the hard drive.");
      await reloadLibrary();
      if (current.fromRemovedList) await loadRemoved();
    } catch (error) {
      showError("remove-error", error.message);
    } finally {
      busy = false;
      controls.forEach((control, index) => { control.disabled = previouslyDisabled[index]; });
    }
  };

  function actionButton(text, action, danger = false) {
    const button = document.createElement("button");
    button.type = "button";
    button.textContent = text;
    if (danger) button.className = "danger removal-danger";
    button.onclick = action;
    return button;
  }

  async function loadRemoved() {
    const list = $("removed-list");
    try {
      const items = await request("/api/removed");
      list.replaceChildren();
      if (!items.length) {
        const empty = document.createElement("p");
        empty.className = "meta";
        empty.textContent = "No videos have been removed.";
        list.appendChild(empty);
        return;
      }
      for (const item of items) {
        const row = document.createElement("div");
        row.className = "removed-row";
        row.dataset.id = item.id;
        const info = document.createElement("div");
        info.className = "removed-info";
        const title = document.createElement("strong");
        title.textContent = item.title;
        const path = document.createElement("div");
        path.className = "meta remove-path";
        path.textContent = `${item.filePath} (${formatBytes(item.sizeBytes)})`;
        const status = document.createElement("div");
        status.className = "meta";
        status.textContent = item.mode === "hidden" ? "Removed from list · File kept on hard drive"
          : item.mode === "trash" ? "File in media server trash"
          : "File permanently deleted";
        info.append(title, path, status);
        row.appendChild(info);

        const actions = document.createElement("div");
        actions.className = "actions";
        if (item.mode !== "purged") {
          const restore = actionButton("Restore", async () => {
            restore.disabled = true;
            showError("removed-error", "");
            try {
              await request(`/api/removed/${encodeURIComponent(item.id)}/restore`, {});
              notice("Video restored to the library.");
              await reloadLibrary();
              await loadRemoved();
            } catch (error) {
              showError("removed-error", error.message);
              restore.disabled = false;
            }
          });
          actions.appendChild(restore);
          actions.appendChild(actionButton(
            item.mode === "trash" ? "Delete permanently" : "Delete file",
            () => openRemoval(item, true), true));
        }
        row.appendChild(actions);
        list.appendChild(row);
      }
    } catch (error) {
      showError("removed-error", error.message);
    }
  }

  $("removed-nav").onclick = async () => {
    showError("removed-error", "");
    $("removed-list").replaceChildren();
    listDialog.showModal();
    await loadRemoved();
  };
  $("removed-close").onclick = () => listDialog.close();
})();
