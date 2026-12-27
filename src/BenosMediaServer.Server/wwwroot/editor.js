(() => {
  const $ = (id) => document.getElementById(id);
  const editDialog = $("edit-dialog");
  const personDialog = $("person-dialog");
  let editor = null;
  let editingPerson = null;
  let peopleRequest = 0;

  async function api(url, options = {}) {
    const headers = new Headers(options.headers || {});
    if (options.method && options.method !== "GET") {
      headers.set("X-Benos-Request", "1");
    }
    const response = await fetch(url, { ...options, headers });
    if (!response.ok) {
      let message = `Request failed (${response.status}).`;
      try {
        const body = await response.json();
        message = body.error || body.detail || body.title || message;
      } catch {
        // Keep the default message when the response has no JSON body.
      }
      throw new Error(message);
    }
    return response.status === 204 ? null : response.json();
  }

  function jsonOptions(method, body) {
    return {
      method,
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body)
    };
  }

  function showError(id, message) {
    $(id).textContent = message || "";
    $(id).hidden = !message;
  }

  async function loadPeople() {
    const request = ++peopleRequest;
    const people = await api("/api/people");
    if (request === peopleRequest) {
      state.people = people;
      renderPeople();
    }
    return people;
  }

  function emptyMessage(text) {
    const p = document.createElement("p");
    p.className = "meta";
    p.textContent = text;
    return p;
  }

  function renderPeople() {
    for (const [kind, id] of [["person", "people-list"], ["pet", "pets-list"]]) {
      const container = $(id);
      container.replaceChildren();
      const entries = state.people.filter((person) => person.kind === kind);
      if (!entries.length) {
        container.appendChild(emptyMessage(kind === "person"
          ? "No people added yet. Add someone here or tag them when editing a video."
          : "No pets added yet. Add a pet here or tag one when editing a video."));
        continue;
      }
      for (const person of entries) {
        const button = document.createElement("button");
        button.type = "button";
        button.className = "person-card";
        const avatar = document.createElement("div");
        avatar.className = "person-avatar";
        const initial = () => {
          avatar.replaceChildren();
          avatar.textContent = Array.from(person.name)[0]?.toUpperCase() || "?";
        };
        if (person.coverItemId) {
          const image = document.createElement("img");
          image.alt = "";
          image.loading = "lazy";
          image.src = posterUrl({ id: person.coverItemId, posterVersion: person.coverVersion });
          image.onerror = initial;
          avatar.appendChild(image);
        } else {
          initial();
        }
        const name = document.createElement("strong");
        name.textContent = person.name;
        const count = document.createElement("span");
        count.className = "meta";
        count.textContent = `${person.videoCount} ${person.videoCount === 1 ? "video" : "videos"}`;
        button.append(avatar, name, count);
        button.onclick = () => showPerson(person.id);
        container.appendChild(button);
      }
    }
  }

  async function showPeople() {
    state.libraryId = null;
    switchBrowseContext("people");
    setMainView("people");
    headingEl.textContent = "People & pets";
    window.scrollTo(0, 0);
    loadLibraries();
    try {
      await loadPeople();
    } catch (error) {
      $("people-list").replaceChildren(emptyMessage(error.message));
    }
  }

  function showPerson(id) {
    const person = state.people.find((entry) => entry.id === id);
    if (!person) return;
    if (detailEl.open) detailEl.close();
    state.libraryId = null;
    switchBrowseContext(`person:${id}`);
    setMainView("person");
    state.personId = id;
    state.sizeFilter = "all";
    state.yearFilter = "all";
    state.extraFilters = {};
    searchEl.value = "";
    for (const button of document.querySelectorAll("#size-filters button")) {
      button.classList.toggle("active", button.dataset.size === "all");
    }
    headingEl.textContent = person.name;
    window.scrollTo(0, 0);
    loadLibraries();
    loadItems();
  }

  function renderDetailPeople() {
    const container = $("detail-people");
    container.replaceChildren();
    const people = currentDetail?.people || [];
    if (!people.length) {
      container.appendChild(emptyMessage("No people or pets tagged. Use Edit metadata to add them."));
      return;
    }
    for (const person of people) {
      const button = document.createElement("button");
      button.type = "button";
      button.className = "tag";
      button.textContent = person.kind === "pet" ? `${person.name} (pet)` : person.name;
      button.onclick = async () => {
        try {
          await loadPeople();
          showPerson(person.id);
        } catch (error) {
          showPlaybackStatus(error.message);
        }
      };
      container.appendChild(button);
    }
  }

  function releasePreview() {
    if (editor?.objectUrl) {
      URL.revokeObjectURL(editor.objectUrl);
      editor.objectUrl = null;
    }
  }

  function setPreview(src) {
    const image = $("edit-poster");
    image.hidden = false;
    image.onerror = () => { image.hidden = true; };
    image.src = src;
  }

  function samePerson(a, b) {
    if (a.id && b.id) return a.id === b.id;
    return a.kind === b.kind && a.name.toLocaleLowerCase() === b.name.toLocaleLowerCase();
  }

  function renderEditorPeople() {
    if (!editor) return;
    const selected = $("edit-people");
    selected.replaceChildren();
    if (!editor.people.length) {
      selected.appendChild(emptyMessage("No one tagged yet."));
    }
    for (const person of editor.people) {
      const tag = document.createElement("span");
      tag.className = "tag";
      const label = document.createElement("span");
      label.textContent = person.kind === "pet" ? `${person.name} (pet)` : person.name;
      const remove = document.createElement("button");
      remove.type = "button";
      remove.className = "tag-remove";
      remove.textContent = "×";
      remove.setAttribute("aria-label", `Remove ${person.name}`);
      remove.onclick = () => {
        editor.people = editor.people.filter((entry) => entry !== person);
        renderEditorPeople();
      };
      tag.append(label, remove);
      selected.appendChild(tag);
    }

    const available = $("edit-available-people");
    available.replaceChildren();
    for (const person of state.people) {
      if (editor.people.some((entry) => samePerson(entry, person))) continue;
      const button = document.createElement("button");
      button.type = "button";
      button.className = "tag";
      button.textContent = `+ ${person.name}${person.kind === "pet" ? " (pet)" : ""}`;
      button.onclick = () => {
        editor.people.push({ id: person.id, name: person.name, kind: person.kind });
        renderEditorPeople();
      };
      available.appendChild(button);
    }
  }

  function splitNames(value) {
    return value.split(/[,;]/).map((name) => name.trim()).filter(Boolean);
  }

  function normalizeName(value) {
    return value.trim().normalize("NFD").replace(/[\u0300-\u036f]/g, "").toLocaleLowerCase();
  }

  function validateNames(names) {
    if (names.some((name) => name.length > 100)) {
      return "Each name must be 100 characters or fewer.";
    }
    return "";
  }

  function addEditorNames(names) {
    if (!editor) return false;
    const error = validateNames(names);
    if (error) {
      showError("edit-error", error);
      return false;
    }
    const kind = $("edit-person-kind").value;
    const next = [...editor.people];
    for (const name of names) {
      const matches = state.people.filter((person) =>
        person.name.toLocaleLowerCase() === name.toLocaleLowerCase());
      const existing = matches.find((person) => person.kind === kind)
        || (matches.length === 1 ? matches[0] : null);
      const person = existing
        ? { id: existing.id, name: existing.name, kind: existing.kind }
        : { id: null, name, kind };
      if (!next.some((entry) => samePerson(entry, person))) {
        next.push(person);
      }
    }
    if (next.length > 100) {
      showError("edit-error", "A video can have up to 100 people and pets.");
      return false;
    }
    editor.people = next;
    showError("edit-error", "");
    renderEditorPeople();
    return true;
  }

  function addEditorPerson() {
    const input = $("edit-person-name");
    if (!editor) return true;
    const names = splitNames(input.value);
    if (names.length && !addEditorNames(names)) return false;
    input.value = "";
    closeEditorSuggestions?.();
    return true;
  }

  let closeEditorSuggestions = null;

  function attachNameSuggestions(input, list, options) {
    let matches = [];
    let active = -1;

    input.setAttribute("role", "combobox");
    input.setAttribute("aria-autocomplete", "list");
    input.setAttribute("aria-controls", list.id);
    input.setAttribute("aria-expanded", "false");

    function close() {
      list.hidden = true;
      list.replaceChildren();
      matches = [];
      active = -1;
      input.setAttribute("aria-expanded", "false");
      input.removeAttribute("aria-activedescendant");
    }

    function choose(person) {
      options.choose(person);
      input.focus();
      close();
    }

    function setActive(index) {
      active = index;
      [...list.children].forEach((element, i) => {
        element.setAttribute("aria-selected", String(i === active));
        element.classList.toggle("active", i === active);
      });
      if (active >= 0) {
        const element = list.children[active];
        input.setAttribute("aria-activedescendant", element.id);
        element.scrollIntoView({ block: "nearest" });
      } else {
        input.removeAttribute("aria-activedescendant");
      }
    }

    function update() {
      if (options.enabled && !options.enabled()) {
        close();
        return;
      }
      const parts = input.value.split(/[,;]/);
      const query = normalizeName(parts[parts.length - 1] || "");
      if (!query) {
        close();
        return;
      }

      matches = state.people
        .filter((person) => !options.exclude || !options.exclude(person))
        .map((person) => {
          const name = normalizeName(person.name);
          let score = -1;
          if (name.startsWith(query)) score = 0;
          else if (name.split(/\s+/).some((word) => word.startsWith(query))) score = 1;
          else if (name.includes(query)) score = 2;
          return { person, score };
        })
        .filter((entry) => entry.score >= 0)
        .sort((a, b) => a.score - b.score || a.person.name.localeCompare(b.person.name))
        .slice(0, 8)
        .map((entry) => entry.person);

      list.replaceChildren();
      active = -1;
      input.removeAttribute("aria-activedescendant");
      matches.forEach((person, index) => {
        const option = document.createElement("div");
        option.id = `${list.id}-${index}`;
        option.className = "name-suggestion";
        option.setAttribute("role", "option");
        option.setAttribute("aria-selected", "false");
        const name = document.createElement("span");
        name.textContent = person.name;
        const kind = document.createElement("span");
        kind.className = "meta";
        kind.textContent = person.kind === "pet" ? "Pet" : "Person";
        option.append(name, kind);
        option.addEventListener("mousedown", (event) => event.preventDefault());
        option.addEventListener("click", () => choose(person));
        list.appendChild(option);
      });
      list.hidden = matches.length === 0;
      input.setAttribute("aria-expanded", String(matches.length > 0));
    }

    input.addEventListener("keydown", (event) => {
      if (event.isComposing) return;
      if (event.key === "ArrowDown" || event.key === "ArrowUp") {
        if (list.hidden) update();
        if (!matches.length) return;
        event.preventDefault();
        if (event.key === "ArrowDown") {
          setActive(active + 1 >= matches.length ? 0 : active + 1);
        } else {
          setActive(active <= 0 ? matches.length - 1 : active - 1);
        }
      } else if ((event.key === "Enter" || (event.key === "Tab" && !event.shiftKey)) && active >= 0 && !list.hidden) {
        event.preventDefault();
        event.stopImmediatePropagation();
        choose(matches[active]);
      } else if (event.key === "Escape" && !list.hidden) {
        event.preventDefault();
        event.stopPropagation();
        close();
      } else if (event.key === "Enter" && options.enter) {
        event.preventDefault();
        options.enter();
      }
    });
    input.addEventListener("blur", close);
    input.closest("dialog").addEventListener("close", close);
    return { update, close };
  }

  const editDialogHome = editDialog.parentElement;
  let editorOpening = false;

  function editorSnapshot() {
    if (!editor) return "";
    return JSON.stringify({
      fields: [...$("edit-form").querySelectorAll("input, textarea, select")]
        .filter((element) => element.type !== "file" && element.id !== "edit-frame-time")
        .map((element) => [element.id, element.value]),
      people: editor.people,
      imageMode: editor.imageMode
    });
  }

  function restoreEditorPosition() {
    editDialog.classList.remove("live-editor");
    $("player-wrap").classList.remove("live-editing");
    detailEl.classList.remove("live-editing");
    $("live-edit-rating").hidden = true;
    $("edit-heading").textContent = "Edit metadata";
    if (editDialog.parentElement !== editDialogHome) editDialogHome.appendChild(editDialog);
  }

  window.watchEditor = {
    isOpen: () => editDialog.open || editorOpening,
    isDirty: () => !!editor && editDialog.open && editor.initialSnapshot !== editorSnapshot(),
    isSaving: () => !!editor?.saving,
    close: () => {
      if (editor?.saving) return false;
      if (editDialog.open) editDialog.close();
      return true;
    }
  };

  function canEditWhileWatching(item) {
    if (!item) return false;
    const library = state.libraries.find((entry) => entry.id === item.libraryId);
    return library ? library.kind === "homevideos" : item.mediaKind === "homevideo";
  }

  document.addEventListener("detail-rendered", () => {
    const available = canEditWhileWatching(currentDetail);
    $("video-edit-surface").hidden = !available;
    $("live-edit").hidden = !available;
    document.querySelector("#detail .playback-hint").hidden = !available;
  });

  async function openEditor(live = false) {
    if (!currentDetail || editorOpening) return;
    if (editDialog.open) return;
    live = live === true;
    if (live && !canEditWhileWatching(currentDetail)) return;
    if (!live) playerEl.pause();
    const item = currentDetail;
    editorOpening = true;
    try {
      const [fresh] = await Promise.all([
        api(`/api/library/items/${encodeURIComponent(item.id)}`),
        loadPeople()
      ]);
      if (!detailEl.open || currentDetail?.id !== item.id || editDialog.open) return;
      if (live && !canEditWhileWatching(currentDetail)) return;
      editor = {
        item: fresh,
        people: (fresh.people || []).map((person) => ({ ...person })),
        imageMode: "keep",
        file: null,
        frameTime: 0,
        objectUrl: null,
        saving: false,
        previewRequest: 0
      };
      $("edit-file").textContent = `${fresh.fileName} — changes are saved to the library. The original video file stays unchanged.`;
      $("edit-title").value = fresh.title || "";
      $("edit-date").value = metadataDate(fresh);
      updateDatePreview();
      $("edit-location").value = fresh.location || "";
      const locationSuggestions = $("location-suggestions");
      locationSuggestions.replaceChildren();
      const locations = [...new Set(state.items.map((entry) => entry.location).filter(Boolean))]
        .sort((a, b) => a.localeCompare(b));
      for (const location of locations) {
        const option = document.createElement("option");
        option.value = location;
        locationSuggestions.appendChild(option);
      }
      $("edit-genres").value = fresh.genres || "";
      $("edit-overview").value = fresh.overview || "";
      $("edit-episode-fields").hidden = fresh.mediaKind !== "episode";
      $("edit-show").value = fresh.showTitle || "";
      $("edit-season").value = fresh.season ?? "";
      $("edit-episode").value = fresh.episode ?? "";
      $("edit-image").value = "";
      $("edit-person-name").value = "";
      $("edit-person-kind").value = "person";
      $("edit-frame-time").value = String(Math.round((playerEl.currentTime || 0) * 10) / 10);
      if (fresh.durationSeconds) {
        $("edit-frame-time").max = String(fresh.durationSeconds);
      } else {
        $("edit-frame-time").removeAttribute("max");
      }
      $("edit-image-status").textContent = "Current image";
      $("edit-restore").hidden = !fresh.hasCustomPoster;
      showError("edit-error", "");
      setPreview(posterUrl(fresh));
      renderEditorPeople();
      editor.initialSnapshot = editorSnapshot();
      editor.live = live;
      if (live) {
        $("player-wrap").appendChild(editDialog);
        editDialog.classList.add("live-editor");
        $("player-wrap").classList.add("live-editing");
        detailEl.classList.add("live-editing");
        $("live-edit-rating").hidden = false;
        $("edit-heading").textContent = "Add details while watching";
        editDialog.show();
        $("player-wrap").scrollIntoView({ block: "nearest" });
        $("edit-location").focus({ preventScroll: true });
      } else {
        restoreEditorPosition();
        editDialog.showModal();
        $("edit-title").focus();
      }
      document.dispatchEvent(new CustomEvent("watch-editor-opened"));
    } catch (error) {
      showPlaybackStatus(`Unable to open the editor. ${error.message}`);
    } finally {
      editorOpening = false;
    }
  }

  let datePreviewTimer = 0;
  let datePreviewRequest = 0;

  function describeDate(date) {
    if (!date.text) return "";
    if (!date.start) {
      return "This date wasn't recognized. You can still save the text, but the video will appear after dated videos when sorting by date.";
    }
    const [day, time] = date.start.split("T");
    const [year, month, dayOfMonth] = day.split("-");
    const monthName = new Date(Date.UTC(2000, Number(month) - 1, 1))
      .toLocaleString("en-AU", { month: "long", timeZone: "UTC" });
    let formatted;
    if (date.precision === "year") {
      formatted = String(Number(year));
    } else if (date.precision === "month") {
      formatted = `${monthName} ${Number(year)}`;
    } else if (date.precision === "season") {
      formatted = `Australian season beginning ${Number(dayOfMonth)} ${monthName} ${Number(year)}`;
    } else {
      formatted = `${Number(dayOfMonth)} ${monthName} ${Number(year)}`;
      if (date.precision !== "day") {
        formatted += `, ${time.replace(/\.0+$/, "")}`;
        if (date.offset) formatted += ` (UTC${date.offset})`;
      }
    }
    return `Timeline: ${date.approximate ? "approximately " : ""}${formatted}`;
  }

  function updateDatePreview() {
    clearTimeout(datePreviewTimer);
    const request = ++datePreviewRequest;
    const value = $("edit-date").value;
    const preview = $("edit-date-preview");
    preview.textContent = "";
    preview.classList.remove("date-warning");
    if (!value.trim()) return;
    datePreviewTimer = setTimeout(async () => {
      try {
        const date = await api(`/api/metadata/date?value=${encodeURIComponent(value)}`);
        if (request !== datePreviewRequest) return;
        preview.textContent = describeDate(date);
        preview.classList.toggle("date-warning", !date.start);
      } catch (error) {
        if (request === datePreviewRequest) preview.textContent = error.message;
      }
    }, 150);
  }

  $("edit-date").addEventListener("input", updateDatePreview);
  $("edit-video").onclick = () => {
    if (editDialog.open) {
      $("edit-location").focus();
      return;
    }
    openEditor(false);
  };
  $("video-edit-surface").onclick = () => openEditor(true);
  $("live-edit").onclick = () => openEditor(true);

  $("edit-image").onchange = () => {
    const file = $("edit-image").files[0];
    if (!file || !editor) return;
    if (!["image/jpeg", "image/png", "image/webp"].includes(file.type)) {
      showError("edit-error", "Choose a JPEG, PNG, or WebP image.");
      $("edit-image").value = "";
      return;
    }
    if (file.size > 10 * 1024 * 1024) {
      showError("edit-error", "The image must be 10 MB or smaller.");
      $("edit-image").value = "";
      return;
    }
    showError("edit-error", "");
    releasePreview();
    editor.previewRequest++;
    editor.imageMode = "upload";
    editor.file = file;
    editor.objectUrl = URL.createObjectURL(file);
    setPreview(editor.objectUrl);
    $("edit-image-status").textContent = `New image: ${file.name}`;
  };

  $("edit-use-frame").onclick = async () => {
    if (!editor) return;
    const field = $("edit-frame-time");
    const time = Number(field.value);
    const duration = editor.item.durationSeconds;
    if (field.value === "" || !Number.isFinite(time) || time < 0 || (duration && time > duration)) {
      showError("edit-error", "Choose a valid time within the video.");
      return;
    }
    showError("edit-error", "");
    releasePreview();
    const active = editor;
    const request = ++active.previewRequest;
    active.imageMode = "frame";
    active.file = null;
    active.frameTime = time;
    $("edit-image").value = "";
    $("edit-image-status").textContent = `Video frame at ${time.toFixed(1)} seconds will be used when you save.`;

    if (!playerEl.hasAttribute("src") || playerEl.readyState < 1) return;
    const target = duration ? Math.min(time, Math.max(0, duration - 0.5)) : time;
    try {
      if (Math.abs(playerEl.currentTime - target) > 0.05 || playerEl.readyState < 2) {
        await new Promise((resolve, reject) => {
          const cleanup = () => {
            clearTimeout(timer);
            playerEl.removeEventListener("seeked", done);
            playerEl.removeEventListener("error", failed);
          };
          const done = () => { cleanup(); resolve(); };
          const failed = () => { cleanup(); reject(new Error("Preview unavailable")); };
          const timer = setTimeout(failed, 8000);
          playerEl.addEventListener("seeked", done);
          playerEl.addEventListener("error", failed);
          playerEl.currentTime = target;
        });
      }
      if (editor !== active || request !== active.previewRequest) return;
      const canvas = document.createElement("canvas");
      canvas.width = playerEl.videoWidth;
      canvas.height = playerEl.videoHeight;
      if (!canvas.width || !canvas.height) return;
      canvas.getContext("2d").drawImage(playerEl, 0, 0);
      setPreview(canvas.toDataURL("image/jpeg", 0.85));
    } catch {
      // The server will still capture the selected frame when saving.
    }
  };

  $("edit-restore").onclick = () => {
    if (!editor) return;
    releasePreview();
    editor.previewRequest++;
    editor.imageMode = "restore";
    editor.file = null;
    $("edit-image").value = "";
    setPreview(posterUrl(editor.item, true));
    $("edit-image-status").textContent = "The original image will be restored when you save.";
  };

  const editorNameInput = $("edit-person-name");
  const editorSuggestions = attachNameSuggestions(editorNameInput, $("edit-person-suggestions"), {
    enabled: () => !!editor && !editor.saving,
    exclude: (person) => !!editor && editor.people.some((entry) => samePerson(entry, person)),
    choose: (person) => {
      const parts = editorNameInput.value.split(/[,;]/);
      parts.pop();
      const previous = splitNames(parts.join(","));
      if (previous.length && !addEditorNames(previous)) return;
      if (addEditorNames([])) {
        if (!editor.people.some((entry) => samePerson(entry, person))) {
          if (editor.people.length >= 100) {
            showError("edit-error", "A video can have up to 100 people and pets.");
            return;
          }
          editor.people.push({ id: person.id, name: person.name, kind: person.kind });
        }
        editorNameInput.value = "";
        renderEditorPeople();
      }
    },
    enter: () => addEditorPerson()
  });
  closeEditorSuggestions = editorSuggestions.close;

  $("edit-add-person").onclick = () => {
    addEditorPerson();
    editorNameInput.focus();
  };

  editorNameInput.addEventListener("input", (event) => {
    if (event.isComposing || !editor) return;
    if (/[,;]/.test(editorNameInput.value)) {
      const parts = editorNameInput.value.split(/[,;]/);
      const remainder = parts.pop().trimStart();
      const completed = splitNames(parts.join(","));
      if (!completed.length || addEditorNames(completed)) {
        editorNameInput.value = remainder;
      }
    }
    editorSuggestions.update();
  });
  editorNameInput.addEventListener("compositionend", () => {
    editorNameInput.dispatchEvent(new Event("input", { bubbles: true }));
  });

  const personNameInput = $("person-name");
  const personSuggestions = attachNameSuggestions(personNameInput, $("person-name-suggestions"), {
    enabled: () => !editingPerson,
    choose: (person) => {
      const parts = personNameInput.value.split(/[,;]/);
      parts[parts.length - 1] = person.name;
      personNameInput.value = parts.map((part) => part.trim()).filter(Boolean).join(", ");
    }
  });
  personNameInput.addEventListener("input", (event) => {
    if (!event.isComposing) personSuggestions.update();
  });

  function closeEditor() {
    if (editor?.saving) return;
    editDialog.close();
  }
  $("edit-cancel").onclick = closeEditor;
  editDialog.addEventListener("cancel", (event) => {
    if (editor?.saving) event.preventDefault();
  });
  editDialog.addEventListener("close", () => {
    if (editDialog.open) return;
    releasePreview();
    editor = null;
    restoreEditorPosition();
    document.dispatchEvent(new CustomEvent("watch-editor-closed"));
  });

  function setSaving(saving) {
    if (editor) editor.saving = saving;
    for (const control of $("edit-form").querySelectorAll("input, textarea, select, button")) {
      control.disabled = saving;
    }
    $("edit-save").textContent = saving ? "Saving…" : "Save changes";
  }

  $("edit-form").onsubmit = async (event) => {
    event.preventDefault();
    if (!editor || editor.saving) return;
    if (!addEditorPerson()) return;
    const title = $("edit-title").value.trim();
    if (!title) {
      showError("edit-error", "Enter a title for the video.");
      return;
    }

    const form = new FormData();
    form.set("title", title);
    form.set("date", $("edit-date").value);
    form.set("location", $("edit-location").value);
    form.set("genres", $("edit-genres").value);
    form.set("overview", $("edit-overview").value);
    form.set("showTitle", $("edit-show").value);
    form.set("season", $("edit-season").value);
    form.set("episode", $("edit-episode").value);
    form.set("people", JSON.stringify(editor.people));
    form.set("imageMode", editor.imageMode);
    if (editor.imageMode === "upload") form.set("image", editor.file);
    if (editor.imageMode === "frame") form.set("frameTime", String(editor.frameTime));

    const active = editor;
    showError("edit-error", "");
    setSaving(true);
    try {
      const saved = await api(`/api/library/items/${encodeURIComponent(active.item.id)}/edit`, {
        method: "POST",
        body: form
      });
      setSaving(false);
      renderDetail(saved);
      editDialog.close();
      await Promise.all([loadItems(), loadPeople()]);
    } catch (error) {
      setSaving(false);
      if (editDialog.open) {
        showError("edit-error", error.message);
      } else {
        showPlaybackStatus(error.message);
      }
    }
  };

  function openPersonDialog(person = null) {
    editingPerson = person;
    $("person-dialog-title").textContent = person ? "Edit person or pet" : "Add person or pet";
    $("person-name").value = person?.name || "";
    $("person-name-help").hidden = !!person;
    personSuggestions.close();
    $("person-kind").value = person?.kind || "person";
    $("person-delete").hidden = !person;
    showError("person-error", "");
    personDialog.showModal();
    $("person-name").focus();
  }

  $("people-nav").onclick = showPeople;
  $("back-to-people").onclick = showPeople;
  $("add-person").onclick = () => openPersonDialog();
  $("edit-selected-person").onclick = () => {
    const person = state.people.find((entry) => entry.id === state.personId);
    if (person) openPersonDialog(person);
  };
  $("person-cancel").onclick = () => personDialog.close();

  $("person-form").onsubmit = async (event) => {
    event.preventDefault();
    const name = $("person-name").value.trim();
    const kind = $("person-kind").value;
    const names = editingPerson ? (name ? [name] : []) : splitNames(name);
    if (!names.length) {
      showError("person-error", "Enter a name.");
      return;
    }
    const validationError = validateNames(names);
    if (validationError) {
      showError("person-error", validationError);
      return;
    }
    $("person-save").disabled = true;
    try {
      if (editingPerson) {
        await api(`/api/people/${encodeURIComponent(editingPerson.id)}`, jsonOptions("PUT", { name, kind }));
      } else {
        const unique = new Map();
        for (const entry of names) {
          const key = entry.toLocaleLowerCase();
          if (!unique.has(key)) unique.set(key, entry);
        }
        for (const entry of unique.values()) {
          await api("/api/people", jsonOptions("POST", { name: entry, kind }));
        }
      }
      personDialog.close();
      await loadPeople();
      if (state.view === "person") {
        const person = state.people.find((entry) => entry.id === state.personId);
        if (person) headingEl.textContent = person.name;
      }
      await loadItems();
    } catch (error) {
      showError("person-error", error.message);
      loadPeople().catch(() => {});
    } finally {
      $("person-save").disabled = false;
    }
  };

  $("person-delete").onclick = async () => {
    if (!editingPerson) return;
    const person = editingPerson;
    if (!window.confirm(`Delete ${person.name} and remove this tag from all videos? The videos will remain in your library.`)) {
      return;
    }
    $("person-delete").disabled = true;
    try {
      await api(`/api/people/${encodeURIComponent(person.id)}`, { method: "DELETE" });
      personDialog.close();
      await showPeople();
      await loadItems();
    } catch (error) {
      showError("person-error", error.message);
    } finally {
      $("person-delete").disabled = false;
    }
  };

  const playerWrap = $("player-wrap");
  $("fullscreen-with-info").onclick = async () => {
    try {
      if (document.fullscreenElement) {
        await document.exitFullscreen();
      } else {
        await playerWrap.requestFullscreen();
      }
    } catch {
      showPlaybackStatus("Unable to open fullscreen with video information.");
    }
  };
  if (!playerWrap.requestFullscreen) {
    $("fullscreen-with-info").hidden = true;
  }
  document.addEventListener("fullscreenchange", () => {
    $("fullscreen-info").hidden = document.fullscreenElement !== playerWrap;
  });

  document.addEventListener("detail-rendered", renderDetailPeople);
  document.addEventListener("library-refreshed", () => {
    loadPeople().catch(() => {});
  });

  loadPeople().catch(() => {});
})();
