(() => {
  const $ = (id) => document.getElementById(id);
  const dialog = $("downloads-dialog");
  const removeDialog = $("torrent-remove-dialog");
  let timer = 0;
  let busy = false;
  let loading = false;
  let current = null;
  let removing = null;
  let lastRender = "";
  let importedSnapshot = null;
  const importChoices = new Map();

  function error(id, message) {
    $(id).textContent = message || "";
    $(id).hidden = !message;
  }

  async function api(path = "", options = {}) {
    const headers = { "X-Benos-Request": "1" };
    let body;
    if (options.form) body = options.form;
    else if (options.post) {
      headers["Content-Type"] = "application/json";
      body = JSON.stringify(options.body || {});
    }
    let response;
    try {
      response = await fetch(`/api/torrents${path}`, {
        method: options.post || options.form ? "POST" : "GET",
        headers,
        body
      });
    } catch {
      throw new Error("Unable to connect to the media server. Check that the media server is running and try again.");
    }
    if (!response.ok) {
      let message = path === "/start"
        ? "The media server could not start BitTorrent and did not provide a reason."
        : "The media server could not complete the BitTorrent request and did not provide a reason.";
      try {
        const data = await response.json();
        message = data.error || data.detail || data.title || message;
      } catch {
        // Keep the default message.
      }
      throw new Error(message);
    }
    return response.json();
  }

  function fillLibraries(select, firstLabel) {
    const previous = select.value;
    select.replaceChildren();
    const first = document.createElement("option");
    first.value = "";
    first.textContent = firstLabel;
    select.appendChild(first);
    for (const library of current.status.libraries) {
      const option = document.createElement("option");
      option.value = library.id;
      option.textContent = library.name;
      select.appendChild(option);
    }
    if ([...select.options].some((option) => option.value === previous)) select.value = previous;
  }

  function describe(torrent) {
    if (torrent.securityError) return "Blocked";
    if (torrent.pendingCheck) {
      if (torrent.state === "metaDL" || torrent.state === "forcedMetaDL") return "Getting torrent information";
      if (torrent.state === "stoppedDL" || torrent.state === "pausedDL") return "Checking files or paused";
    }
    if (torrent.state === "error") return "Error";
    if (torrent.state === "missingFiles") return "Files missing";
    if (torrent.state.startsWith("checking") || torrent.state === "checkingResumeData") return "Checking files";
    if (torrent.completed) {
      if (torrent.state === "stoppedUP" || torrent.state === "pausedUP") return "Completed";
      return "Completed · Seeding";
    }
    if (torrent.state === "stoppedDL" || torrent.state === "pausedDL") return "Paused";
    if (torrent.state === "metaDL" || torrent.state === "forcedMetaDL") return "Getting torrent information";
    if (torrent.state === "stalledDL") return "Waiting for peers";
    if (torrent.state === "queuedDL") return "Queued";
    return "Downloading";
  }

  function duration(seconds) {
    if (!seconds || seconds < 0 || seconds >= 8640000) return "";
    if (seconds < 60) return `${Math.ceil(seconds)} sec remaining`;
    if (seconds < 3600) return `${Math.ceil(seconds / 60)} min remaining`;
    return `${(seconds / 3600).toFixed(1)} hr remaining`;
  }

  function button(text, handler, primary = false) {
    const element = document.createElement("button");
    element.type = "button";
    element.textContent = text;
    if (primary) element.className = "primary";
    element.disabled = busy;
    element.onclick = handler;
    return element;
  }

  function render() {
    if (!current) return;
    const status = current.status;
    const toggle = $("torrent-toggle");
    toggle.hidden = !status.installed;
    toggle.textContent = status.running ? "Stop BitTorrent" : "Start BitTorrent";
    toggle.disabled = busy;
    $("torrent-status").textContent = !status.installed
      ? "qBittorrent 5.3 or later is required. Install qBittorrent, then reopen Downloads."
      : status.running
        ? "BitTorrent is running with qBittorrent."
        : status.startupError
          ? `BitTorrent is stopped. ${status.startupError}`
          : "BitTorrent is stopped. Start it to add or resume downloads.";
    $("torrent-directory").textContent = `Download folder: ${status.downloadDirectory}`;
    for (const control of $("torrent-form").querySelectorAll("input, select, button")) {
      control.disabled = busy || !status.running;
    }
    for (const control of $("torrent-limits").querySelectorAll("input, select, button")) {
      control.disabled = busy || !status.running;
    }

    const list = $("torrent-list");
    const signature = JSON.stringify([current, busy]);
    if (signature === lastRender) return;
    const focused = list.contains(document.activeElement) ? document.activeElement : null;
    const focusKey = focused?.dataset.focusKey;
    lastRender = signature;
    list.replaceChildren();

    if (!current.torrents.length) {
      const empty = document.createElement("p");
      empty.className = "meta torrent-empty";
      empty.textContent = status.running ? "No downloads yet." : "";
      list.appendChild(empty);
      return;
    }

    for (const torrent of current.torrents) {
      const row = document.createElement("article");
      row.className = "torrent-row";
      row.dataset.hash = torrent.hash;
      const title = document.createElement("h3");
      title.textContent = torrent.name;
      const progress = document.createElement("progress");
      progress.max = 1;
      progress.value = torrent.progress;
      progress.setAttribute("aria-label", `${torrent.name} download progress`);
      const details = document.createElement("p");
      details.className = "meta";
      const parts = [
        describe(torrent),
        `${Math.floor(torrent.progress * 100)}%`,
        torrent.size > 0 ? formatBytes(torrent.size) : ""
      ];
      if (!torrent.completed && !["stoppedDL", "pausedDL"].includes(torrent.state)) {
        parts.push(`Download ${formatBytes(torrent.downloadSpeed)}/s`);
        parts.push(`${torrent.seeds} ${torrent.seeds === 1 ? "seed" : "seeds"}`);
        parts.push(duration(torrent.eta));
      }
      if (torrent.uploadSpeed > 0) parts.push(`Upload ${formatBytes(torrent.uploadSpeed)}/s`);
      details.textContent = parts.filter(Boolean).join(" · ");
      row.append(title, progress, details);

      if (torrent.securityError) {
        const blocked = document.createElement("p");
        blocked.className = "error";
        blocked.textContent = torrent.securityError;
        row.appendChild(blocked);
      }
      const libraryName = (id) => status.libraries.find((library) => library.id === id)?.name || id;
      if (torrent.importedLibraryId || torrent.libraryId || torrent.importError) {
        const info = document.createElement("p");
        info.className = torrent.importError ? "error" : "meta";
        info.textContent = torrent.importError
          ? `Could not add to library: ${torrent.importError}`
          : torrent.importedLibraryId
            ? `Added ${torrent.importedCount} ${torrent.importedCount === 1 ? "video" : "videos"} to ${libraryName(torrent.importedLibraryId)}.`
            : `Will be added to ${libraryName(torrent.libraryId)} when complete.`;
        row.appendChild(info);
      }

      const actions = document.createElement("div");
      actions.className = "actions";
      const stopped = torrent.state.startsWith("stopped") || torrent.state.startsWith("paused");
      const pause = button(stopped ? (torrent.completed ? "Start seeding" : "Resume")
        : (torrent.completed ? "Stop seeding" : "Pause"),
        () => run(() => api(`/${torrent.hash}/${stopped ? "resume" : "pause"}`, { post: true })));
      pause.dataset.focusKey = `${torrent.hash}-pause`;
      actions.appendChild(pause);

      if (torrent.completed) {
        const select = document.createElement("select");
        select.setAttribute("aria-label", `Library for ${torrent.name}`);
        fillLibraries(select, "Choose a library");
        select.value = importChoices.get(torrent.hash) || torrent.libraryId || "";
        select.disabled = busy;
        select.dataset.focusKey = `${torrent.hash}-library`;
        select.onchange = () => importChoices.set(torrent.hash, select.value);
        const add = button(torrent.importedLibraryId ? "Add to library again" : "Add to library", () => {
          if (!select.value) {
            error("torrent-error", "Choose a library for this download.");
            select.focus();
            return;
          }
          run(() => api(`/${torrent.hash}/import`, { post: true, body: { libraryId: select.value } }));
        }, !torrent.importedLibraryId);
        add.dataset.focusKey = `${torrent.hash}-import`;
        actions.append(select, add);
      }

      const remove = button("Remove", () => {
        removing = torrent;
        $("torrent-remove-name").textContent = torrent.name;
        $("torrent-delete-files").checked = false;
        error("torrent-remove-error", "");
        updateRemoveButton();
        removeDialog.showModal();
      });
      remove.dataset.focusKey = `${torrent.hash}-remove`;
      actions.appendChild(remove);
      row.appendChild(actions);
      list.appendChild(row);
    }
    if (focusKey) {
      [...list.querySelectorAll("[data-focus-key]")].find((element) => element.dataset.focusKey === focusKey)?.focus();
    }
  }

  async function load() {
    if (loading) return;
    loading = true;
    try {
      current = await api();
      const select = $("torrent-library");
      if (select.options.length !== current.status.libraries.length + 1) {
        fillLibraries(select, "Keep in Downloads");
        if (current.status.libraries.length) select.value = current.status.libraries[0].id;
      }
      const imported = current.torrents
        .filter((torrent) => torrent.importedLibraryId)
        .map((torrent) => `${torrent.hash}:${torrent.importedLibraryId}`)
        .sort().join("|");
      if (importedSnapshot !== null && imported !== importedSnapshot && current.status.running) {
        pollJob();
      }
      if (current.status.running) importedSnapshot = imported;
      render();
    } catch (ex) {
      error("torrent-error", ex.message);
    } finally {
      loading = false;
    }
  }

  async function run(action) {
    if (busy) return false;
    busy = true;
    error("torrent-error", "");
    render();
    let success = false;
    try {
      await action();
      success = true;
    } catch (ex) {
      error("torrent-error", ex.message);
    } finally {
      busy = false;
      while (loading) await new Promise((resolve) => setTimeout(resolve, 50));
      await load();
      render();
      if (!success && current?.status.startupError &&
          $("torrent-error").textContent === current.status.startupError) {
        error("torrent-error", "");
      }
    }
    return success;
  }

  $("downloads-nav").onclick = async () => {
    error("torrent-error", "");
    lastRender = "";
    dialog.showModal();
    await load();
    if (current) {
      $("torrent-download-limit").value = Math.round(current.status.downloadLimit / 1024);
      $("torrent-upload-limit").value = Math.round(current.status.uploadLimit / 1024);
    }
    clearInterval(timer);
    timer = setInterval(load, 2000);
  };
  $("downloads-close").onclick = () => dialog.close();
  dialog.addEventListener("close", () => clearInterval(timer));

  $("torrent-toggle").onclick = () => {
    const running = current?.status.running;
    run(() => api(running ? "/stop" : "/start", { post: true }));
  };

  $("torrent-form").onsubmit = async (event) => {
    event.preventDefault();
    const magnet = $("torrent-magnet").value.trim();
    const file = $("torrent-file").files[0];
    if ((!magnet && !file) || (magnet && file)) {
      error("torrent-error", "Enter one magnet link or choose one .torrent file.");
      return;
    }
    const form = new FormData();
    if (magnet) form.append("magnet", magnet);
    if (file) form.append("torrent", file);
    form.append("libraryId", $("torrent-library").value);
    form.append("seed", String($("torrent-seed").checked));
    if (await run(() => api("/add", { form }))) {
      $("torrent-magnet").value = "";
      $("torrent-file").value = "";
    }
  };

  $("torrent-limits").onsubmit = (event) => {
    event.preventDefault();
    const download = Number($("torrent-download-limit").value);
    const upload = Number($("torrent-upload-limit").value);
    run(() => api("/limits", {
      post: true,
      body: { downloadLimit: Math.round(download * 1024), uploadLimit: Math.round(upload * 1024) }
    }));
  };

  function updateRemoveButton() {
    const deleting = $("torrent-delete-files").checked;
    const confirm = $("torrent-remove-confirm");
    confirm.textContent = deleting ? "Delete download and files" : "Remove download";
    confirm.className = deleting ? "danger removal-danger" : "primary";
  }
  $("torrent-delete-files").onchange = updateRemoveButton;
  $("torrent-remove-cancel").onclick = () => removeDialog.close();
  $("torrent-remove-form").onsubmit = async (event) => {
    event.preventDefault();
    if (!removing) return;
    const confirm = $("torrent-remove-confirm");
    confirm.disabled = true;
    error("torrent-remove-error", "");
    try {
      await api(`/${removing.hash}/remove`, {
        post: true,
        body: { deleteFiles: $("torrent-delete-files").checked }
      });
      importChoices.delete(removing.hash);
      removing = null;
      removeDialog.close();
      await load();
    } catch (ex) {
      error("torrent-remove-error", ex.message);
    } finally {
      confirm.disabled = false;
    }
  };
})();
