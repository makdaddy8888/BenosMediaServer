(() => {
  const $ = (id) => document.getElementById(id);
  const button = document.createElement("button");
  button.type = "button";
  button.id = "update-movie-details";
  button.textContent = "Update cover and details";
  button.hidden = true;
  $("edit-video").after(button);

  const section = document.createElement("section");
  section.id = "movie-details";
  section.className = "detail-section";
  section.hidden = true;
  $("detail-overview").after(section);

  const panel = document.createElement("section");
  panel.id = "movie-search-panel";
  panel.className = "movie-search-panel";
  panel.hidden = true;
  panel.innerHTML = `
    <h3>Update cover and details</h3>
    <form id="movie-search-form" class="movie-search-form">
      <label>Title <input id="movie-search-title" maxlength="300" required></label>
      <label>Year <input id="movie-search-year" type="number" min="1888" max="2100"></label>
      <button type="submit" id="movie-search-submit">Search</button>
    </form>
    <label id="movie-replace-label" class="movie-replace">
      <input type="checkbox" id="movie-replace-edits">
      Replace my edited description, genres, and custom cover
    </label>
    <p class="meta" id="movie-edit-note">Your existing edited details and custom cover are kept unless you select this option. Empty fields are filled automatically.</p>
    <p id="movie-search-status" role="status"></p>
    <div id="movie-search-results"></div>
    <button type="button" id="movie-search-close">Close search</button>`;
  section.before(panel);

  const status = document.createElement("p");
  status.id = "movie-update-status";
  status.className = "meta";
  status.setAttribute("role", "status");
  status.hidden = true;
  section.before(status);

  let displayedId = null;
  let loadSequence = 0;
  let searchSequence = 0;
  let applying = false;

  function isMovie(item) {
    if (!item) return false;
    const library = state.libraries.find((entry) => entry.id === item.libraryId);
    return library?.kind === "movies" && item.mediaKind !== "homevideo" && !item.isSeries;
  }

  async function request(url, options) {
    const response = await fetch(url, options);
    let body = null;
    try { body = await response.json(); } catch { /* Use the default error below. */ }
    if (!response.ok) {
      throw new Error(body?.error || (response.status === 404
        ? "This feature is unavailable. Restart the media server after updating it."
        : `Unable to update movie details (${response.status}).`));
    }
    return body;
  }

  function endpoint(id) {
    return `/api/library/items/${encodeURIComponent(id)}/movie-details`;
  }

  function showDetails(details) {
    section.replaceChildren();
    section.hidden = !details;
    if (!details) return;
    const heading = document.createElement("h3");
    heading.textContent = "Movie details";
    const list = document.createElement("dl");
    list.className = "video-info movie-details-list";
    const rows = [
      ["Genre", details.genres],
      ["Director", (details.directors || []).join(", ")],
      ["Cast", (details.actors || []).join(", ")],
      ["Writers", (details.writers || []).join(", ")],
      ["Producers", (details.producers || []).join(", ")],
      ["Music", (details.composers || []).join(", ")],
      ["Released", details.releaseDate || (details.year ? String(details.year) : "")],
      ["Runtime", details.runtimeMinutes ? `${details.runtimeMinutes} minutes` : ""],
      ["Country", (details.countries || []).join(", ")],
      ["Language", (details.languages || []).join(", ")],
      ["Source", details.source]
    ];
    for (const [label, value] of rows) {
      if (!value) continue;
      const row = document.createElement("div");
      const term = document.createElement("dt");
      term.textContent = label;
      const description = document.createElement("dd");
      description.textContent = value;
      row.append(term, description);
      list.appendChild(row);
    }
    section.append(heading, list);
  }

  async function loadDetails(id) {
    const sequence = ++loadSequence;
    try {
      const response = await fetch(endpoint(id));
      if (!response.ok) return;
      const body = await response.json();
      if (sequence === loadSequence && currentDetail?.id === id) showDetails(body.details);
    } catch {
      // The rest of the video details remain available.
    }
  }

  function closePanel() {
    searchSequence++;
    panel.hidden = true;
  }

  document.addEventListener("detail-rendered", () => {
    const item = currentDetail;
    const movie = isMovie(item);
    button.hidden = !movie;
    button.disabled = applying;
    if (!movie || displayedId !== item.id) {
      closePanel();
      showDetails(null);
      status.hidden = true;
      loadSequence++;
    }
    displayedId = movie ? item.id : null;
    if (movie) loadDetails(item.id);
  });

  detailEl.addEventListener("close", () => {
    if (detailEl.open) return;
    closePanel();
    displayedId = null;
    loadSequence++;
  });

  async function search() {
    const item = currentDetail;
    if (!isMovie(item) || applying) return;
    const id = item.id;
    const sequence = ++searchSequence;
    const title = $("movie-search-title").value.trim();
    const year = $("movie-search-year").value;
    const results = $("movie-search-results");
    results.replaceChildren();
    if (!title) {
      $("movie-search-status").textContent = "Enter a movie title.";
      return;
    }
    $("movie-search-status").textContent = "Searching online…";
    const params = new URLSearchParams({ title });
    if (year) params.set("year", year);
    try {
      const matches = await request(`${endpoint(id)}/search?${params}`);
      if (sequence !== searchSequence || currentDetail?.id !== id || !detailEl.open) return;
      $("movie-search-status").textContent = matches.length
        ? "Choose the correct movie to save its cover and details."
        : "No movies found. Change the title or remove the year and search again.";
      for (const match of matches) {
        const choice = document.createElement("button");
        choice.type = "button";
        choice.className = "movie-search-result";
        const name = document.createElement("strong");
        name.textContent = match.title + (match.year ? ` (${match.year})` : "");
        const description = document.createElement("span");
        description.textContent = [match.description, match.source].filter(Boolean).join(" · ");
        choice.append(name, description);
        choice.onclick = () => apply(id, match);
        results.appendChild(choice);
      }
    } catch (error) {
      if (sequence === searchSequence && currentDetail?.id === id)
        $("movie-search-status").textContent = error.message;
    }
  }

  function setBusy(busy) {
    applying = busy;
    button.disabled = busy;
    for (const control of panel.querySelectorAll("button, input")) control.disabled = busy;
  }

  async function apply(id, match) {
    if (applying) return;
    if (window.watchEditor?.isOpen()) {
      $("movie-search-status").textContent = "Save or close the details editor before updating this movie.";
      return;
    }
    setBusy(true);
    $("movie-search-status").textContent = "Downloading cover and movie details…";
    try {
      const result = await request(endpoint(id), {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
        body: JSON.stringify({ key: match.key, replaceEdits: $("movie-replace-edits").checked })
      });
      if (currentDetail?.id === id && detailEl.open) {
        closePanel();
        renderDetail(result.item);
        loadSequence++;
        showDetails(result.details);
        status.textContent = result.message;
        status.hidden = false;
      }
      await loadItems();
    } catch (error) {
      if (currentDetail?.id === id && detailEl.open)
        $("movie-search-status").textContent = error.message;
    } finally {
      setBusy(false);
    }
  }

  button.onclick = () => {
    const item = currentDetail;
    if (!isMovie(item) || applying) return;
    if (window.watchEditor?.isOpen()) {
      status.textContent = "Save or close the details editor before updating this movie.";
      status.hidden = false;
      return;
    }
    status.hidden = true;
    panel.hidden = false;
    $("movie-search-title").value = item.title || "";
    $("movie-search-year").value = item.year || "";
    $("movie-replace-edits").checked = false;
    $("movie-replace-label").hidden = !item.edited;
    $("movie-edit-note").hidden = !item.edited;
    panel.scrollIntoView({ block: "nearest" });
    search();
  };

  $("movie-search-form").onsubmit = (event) => {
    event.preventDefault();
    search();
  };
  $("movie-search-close").onclick = closePanel;
})();
