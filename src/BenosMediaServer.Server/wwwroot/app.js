const state = {
  libraryId: null,
  items: [],
  filteredItems: [],
  libraries: [],
  sizeFilter: "all",
  yearFilter: "all",
  extraFilters: {},
  view: "library",
  personId: null,
  people: [],
  orientation: localStorage.getItem("benos-thumb-orientation") === "landscape" ? "landscape" : "portrait"
};
const GRID_GAP = 16;
const TITLE_BLOCK = 54;
const cardCache = new Map();

const librariesEl = document.getElementById("libraries");
const gridEl = document.getElementById("grid");
const headingEl = document.getElementById("heading");
const metaEl = document.getElementById("meta");
const jobEl = document.getElementById("job");
const searchEl = document.getElementById("search");
const detailEl = document.getElementById("detail");
const playerEl = document.getElementById("player");
const zoomEl = document.getElementById("zoom");
const ZOOM_MIN = 100;
const ZOOM_MAX = 280;
const CARD_CACHE_LIMIT = 280;
const zoomState = {
  current: 150,
  target: 150,
  frame: 0,
  lastTime: 0,
  pointers: new Map(),
  pinchStartDistance: 0,
  pinchStartSize: 150
};

function clampZoom(size) {
  return Math.min(ZOOM_MAX, Math.max(ZOOM_MIN, size));
}

async function loadLibraries() {
  state.libraries = await fetch("/api/libraries").then((r) => r.json());
  librariesEl.innerHTML = "";
  const all = document.createElement("button");
  all.textContent = "All libraries";
  all.className = state.libraryId || state.view !== "library" ? "" : "active";
  all.onclick = () => selectLibrary(null, "All libraries");
  librariesEl.appendChild(all);
  const movieLibraries = state.libraries.filter((library) => library.kind === "movies");
  if (movieLibraries.length > 1) {
    const movies = document.createElement("button");
    movies.textContent = `All movies (${movieLibraries.reduce((sum, library) => sum + library.itemCount, 0)})`;
    movies.id = "all-movies-nav";
    movies.className = state.view === "library" && state.libraryId === ALL_MOVIES ? "active" : "";
    movies.onclick = () => selectLibrary(ALL_MOVIES, "All movies");
    librariesEl.appendChild(movies);
  }
  for (const library of state.libraries) {
    const button = document.createElement("button");
    button.textContent = `${library.name} (${library.itemCount})`;
    button.className = state.view === "library" && state.libraryId === library.id ? "active" : "";
    button.onclick = () => selectLibrary(library.id, library.name);
    librariesEl.appendChild(button);
  }
  const series = document.createElement("button");
  series.id = "series-nav";
  series.textContent = `Series (${movieLibraries.reduce((sum, library) => sum + (library.seriesCount || 0), 0)})`;
  series.className = state.view === "library" && state.libraryId === SERIES_LIBRARY ? "active" : "";
  series.onclick = () => selectLibrary(SERIES_LIBRARY, "Series");
  librariesEl.appendChild(series);
  document.getElementById("people-nav").classList.toggle("active", state.view !== "library");
}

let itemsRequest = 0;
const ALL_MOVIES = "__all_movies";
const SERIES_LIBRARY = "__series";

async function loadItems() {
  const request = ++itemsRequest;
  const params = new URLSearchParams();
  const allMovies = state.libraryId === ALL_MOVIES;
  const seriesView = state.libraryId === SERIES_LIBRARY;
  if (state.libraryId && !allMovies && !seriesView) params.set("libraryId", state.libraryId);
  if (searchEl.value.trim()) params.set("q", searchEl.value.trim());
  let items = await fetch(`/api/library/items?${params}`).then((r) => r.json());
  if (request !== itemsRequest) return;
  if (allMovies) {
    const movieIds = new Set(state.libraries.filter((library) => library.kind === "movies").map((library) => library.id));
    items = items.filter((item) => movieIds.has(item.libraryId));
  }
  if (state.view === "library" && state.libraryId) {
    items = seriesView ? items.filter((item) => item.isSeries) : items.filter((item) => !item.isSeries);
  }
  state.items = items;
  applyFilters();
}

function itemYear(item) {
  if (item.dateStart && /^\d{4}/.test(item.dateStart)) return item.dateStart.slice(0, 4);
  if (item.year) return String(item.year).padStart(4, "0");
  return null;
}

function renderYearFilters(items) {
  const container = document.getElementById("year-filters");
  const counts = new Map();
  for (const item of items) {
    const year = itemYear(item) || "unknown";
    counts.set(year, (counts.get(year) || 0) + 1);
  }
  if (state.yearFilter !== "all" && !counts.has(state.yearFilter)) {
    counts.set(state.yearFilter, 0);
  }
  const years = [...counts.keys()].filter((year) => year !== "unknown").sort((a, b) => Number(b) - Number(a));
  const entries = ["all", ...years];
  if (counts.has("unknown")) entries.push("unknown");

  const scrollLeft = container.scrollLeft;
  const focused = container.contains(document.activeElement) ? document.activeElement.dataset.year : null;
  const fragment = document.createDocumentFragment();
  for (const year of entries) {
    const button = document.createElement("button");
    button.type = "button";
    button.dataset.year = year;
    const label = year === "all" ? "All years" : year === "unknown" ? "Unknown date" : year;
    const count = year === "all" ? items.length : counts.get(year);
    button.textContent = label;
    const badge = document.createElement("span");
    badge.className = "year-count";
    badge.textContent = String(count);
    button.appendChild(badge);
    button.title = `${label}: ${count} ${count === 1 ? "video" : "videos"}`;
    const active = state.yearFilter === year;
    button.classList.toggle("active", active);
    button.setAttribute("aria-pressed", String(active));
    fragment.appendChild(button);
  }
  container.replaceChildren(fragment);
  container.scrollLeft = scrollLeft;
  if (focused !== null) {
    [...container.children].find((button) => button.dataset.year === focused)?.focus({ preventScroll: true });
  }
  updateYearScrollButtons();
}

function updateYearScrollButtons() {
  const container = document.getElementById("year-filters");
  const prev = document.getElementById("years-prev");
  const next = document.getElementById("years-next");
  const overflow = container.scrollWidth > container.clientWidth + 1;
  prev.hidden = !overflow;
  next.hidden = !overflow;
  prev.disabled = container.scrollLeft <= 1;
  next.disabled = container.scrollLeft + container.clientWidth >= container.scrollWidth - 1;
}

function currentLibraryKind() {
  if (state.view !== "library") return "all";
  if (state.libraryId === ALL_MOVIES) return "movies";
  if (state.libraryId === SERIES_LIBRARY) return "series";
  return state.libraries.find((library) => library.id === state.libraryId)?.kind || "all";
}

function itemGenres(item) {
  if (!item.genres) return [];
  const text = item.genres.trim();
  // Older Wikipedia records stored a short description in the genre field.
  if (item.source === "wikipedia" &&
      (/\b(film|movie|miniseries)\b.*\b(by|directed)\b/i.test(text) ||
       /^\d{4}\s+.*\b(film|movie)\b/i.test(text) ||
       /\b(film|movie)$/i.test(text))) {
    return [];
  }
  return [...new Set(text.split(/[,;]/).map((genre) => genre.trim()).filter(Boolean))];
}

function singleFilterValue(value, unknown) {
  return value ? [[String(value), String(value)]] : [["__unknown", unknown]];
}

const extraFilterDefinitions = {
  series: {
    label: "Series",
    all: "All series",
    values: (item) => singleFilterValue(item.seriesName || item.showTitle || item.title, "Unknown series")
  },
  season: {
    label: "Season",
    all: "All seasons",
    values: (item) => item.season != null
      ? [[String(item.season), `Season ${item.season}`]]
      : [["__unknown", "Unknown season"]]
  },
  genre: {
    label: "Genre",
    all: "All genres",
    values(item) {
      const genres = itemGenres(item);
      return genres.length
        ? genres.map((genre) => [genre.toLocaleLowerCase(), genre])
        : [["__unknown", "Unknown genre"]];
    }
  },
  decade: {
    label: "Decade",
    all: "All decades",
    values(item) {
      const year = itemYear(item);
      if (!year) return [["__unknown", "Unknown decade"]];
      const decade = Math.floor(Number(year) / 10) * 10;
      return [[String(decade), `${decade}s`]];
    }
  },
  person: {
    label: "People & pets",
    all: "All people & pets",
    values(item) {
      const people = item.people || [];
      return people.length
        ? people.map((person) => [person.id, person.kind === "pet" ? `${person.name} (pet)` : person.name])
        : [["__unknown", "No one tagged"]];
    }
  },
  location: {
    label: "Location",
    all: "All locations",
    values: (item) => singleFilterValue(item.location, "Unknown location")
  },
  folder: {
    label: "Folder",
    all: "All folders",
    values(item) {
      const parts = (item.relativePath || "").split(/[\\/]/);
      if (parts.length < 2) return [["__root", "Main folder"]];
      const library = state.libraries.find((entry) => entry.id === item.libraryId);
      const label = parts[0];
      return [[`${item.libraryId}:${parts[0]}`, label, library?.name]];
    }
  },
  rating: {
    label: "Rating",
    all: "All ratings",
    values(item) {
      if (!item.rating) return [["__unknown", "Unrated"]];
      const values = [];
      for (let stars = 1; stars <= item.rating; stars++) {
        values.push([String(stars), stars === 5 ? "5 stars" : `${stars} ${stars === 1 ? "star" : "stars"} and above`]);
      }
      return values;
    }
  },
  format: {
    label: "Format",
    all: "All formats",
    values(item) {
      const name = item.fileName || "";
      const index = name.lastIndexOf(".");
      return singleFilterValue(index > 0 ? name.slice(index + 1).toUpperCase() : "", "Unknown format");
    }
  }
};

function activeExtraFilters() {
  const kind = currentLibraryKind();
  if (kind === "movies") return ["genre", "decade", "rating", "format"];
  if (kind === "series") return ["series", "season", "genre", "rating", "format"];
  if (kind === "homevideos") return ["person", "location", "folder", "rating", "format"];
  return ["genre", "rating"];
}

function matchesExtraFilters(item, exclude = null) {
  return activeExtraFilters().every((key) => {
    const selected = state.extraFilters[key];
    return key === exclude || !selected || selected === "all" ||
      extraFilterDefinitions[key].values(item).some(([value]) => value === selected);
  });
}

function matchesYear(item) {
  return state.yearFilter === "all" || (itemYear(item) || "unknown") === state.yearFilter;
}

function renderExtraFilters(base) {
  const active = activeExtraFilters();
  const genreContainer = document.getElementById("genre-options");
  const extraContainer = document.getElementById("extra-filters");
  const focusedGenre = genreContainer.contains(document.activeElement) ? document.activeElement.dataset.genre : null;
  const focusedExtra = extraContainer.contains(document.activeElement) ? document.activeElement.id : null;
  genreContainer.replaceChildren();
  extraContainer.replaceChildren();
  document.getElementById("genre-filter").hidden = !active.includes("genre");

  for (const key of active) {
    const definition = extraFilterDefinitions[key];
    const selected = state.extraFilters[key] || "all";
    const counts = new Map();
    const items = base.filter((item) => matchesExtraFilters(item, key) && matchesYear(item));
    for (const item of items) {
      for (const [value, label] of definition.values(item)) {
        if (!counts.has(value)) counts.set(value, { value, label, count: 0 });
        counts.get(value).count++;
      }
    }
    if (selected !== "all" && !counts.has(selected)) {
      let label = selected;
      for (const item of state.items) {
        const found = definition.values(item).find(([value]) => value === selected);
        if (found) { label = found[1]; break; }
      }
      if (label === selected && selected === "__unknown") label = "Unknown";
      counts.set(selected, { value: selected, label, count: 0 });
    }
    const entries = [...counts.values()].sort((a, b) => {
      if (a.value === "__unknown") return 1;
      if (b.value === "__unknown") return -1;
      if (key === "decade" || key === "rating") return Number(b.value) - Number(a.value);
      if (key === "season") return Number(a.value) - Number(b.value);
      return a.label.localeCompare(b.label, undefined, { numeric: true, sensitivity: "base" });
    });

    if (key === "genre") {
      for (const entry of [{ value: "all", label: definition.all, count: items.length }, ...entries]) {
        const button = document.createElement("button");
        button.type = "button";
        button.dataset.genre = entry.value;
        button.textContent = entry.label;
        const count = document.createElement("span");
        count.className = "year-count";
        count.textContent = String(entry.count);
        button.appendChild(count);
        button.classList.toggle("active", selected === entry.value);
        button.setAttribute("aria-pressed", String(selected === entry.value));
        button.onclick = () => {
          state.extraFilters.genre = selected === entry.value ? "all" : entry.value;
          refreshBrowseResults();
        };
        genreContainer.appendChild(button);
      }
    } else {
      const label = document.createElement("label");
      label.className = "extra-filter";
      const text = document.createElement("span");
      text.textContent = definition.label;
      const select = document.createElement("select");
      select.id = `filter-${key}`;
      select.add(new Option(definition.all, "all"));
      for (const entry of entries) {
        select.add(new Option(`${entry.label} (${entry.count})`, entry.value));
      }
      select.value = selected;
      select.onchange = () => {
        state.extraFilters[key] = select.value;
        refreshBrowseResults();
      };
      label.append(text, select);
      extraContainer.appendChild(label);
    }
  }

  const hasFilters = state.sizeFilter !== "all" || state.yearFilter !== "all" ||
    searchEl.value.trim() || active.some((key) => state.extraFilters[key] && state.extraFilters[key] !== "all");
  if (hasFilters) {
    const clear = document.createElement("button");
    clear.type = "button";
    clear.id = "clear-filters";
    clear.textContent = "Clear filters";
    clear.onclick = () => {
      const hadSearch = Boolean(searchEl.value.trim());
      state.sizeFilter = "all";
      state.yearFilter = "all";
      state.extraFilters = {};
      searchEl.value = "";
      syncSizeFilters();
      if (hadSearch) loadItems();
      else refreshBrowseResults();
    };
    extraContainer.appendChild(clear);
  }

  if (focusedGenre !== null) {
    [...genreContainer.children].find((button) => button.dataset.genre === focusedGenre)?.focus({ preventScroll: true });
  }
  if (focusedExtra) document.getElementById(focusedExtra)?.focus({ preventScroll: true });
}

function syncSizeFilters() {
  for (const button of document.querySelectorAll("#size-filters button")) {
    button.classList.toggle("active", button.dataset.size === state.sizeFilter);
  }
}

function applyFilters() {
  const base = state.items.filter((item) =>
    matchesSizeFilter(item, state.sizeFilter) &&
    (state.view !== "person" || (item.people || []).some((person) => person.id === state.personId)));
  const available = base.filter((item) => matchesExtraFilters(item));
  renderYearFilters(available);
  renderExtraFilters(base);
  state.filteredItems = available.filter(matchesYear);
  sortFilteredItems();
  metaEl.textContent = state.filteredItems.length === state.items.length
    ? `${state.filteredItems.length} titles`
    : `${state.filteredItems.length} of ${state.items.length} titles`;

  state.displayItems = state.filteredItems;
  const inSeries = currentLibraryKind() === "series";
  const selectedSeries = inSeries && state.extraFilters.series && state.extraFilters.series !== "all";
  const seriesBack = document.getElementById("series-back");
  seriesBack.hidden = !selectedSeries;
  if (inSeries) {
    const episodeCount = state.filteredItems.length;
    if (!selectedSeries) {
      const groups = new Map();
      for (const item of state.filteredItems) {
        const name = item.seriesName || item.showTitle || item.title;
        const key = name.toLocaleLowerCase();
        if (!groups.has(key)) groups.set(key, []);
        groups.get(key).push(item);
      }
      state.displayItems = [...groups.values()].map((episodes) => {
        const first = episodes[0];
        const representative = episodes.find((episode) => episode.hasPoster) || first;
        return {
          ...representative,
          seriesGroup: true,
          seriesName: first.seriesName || first.showTitle || first.title,
          episodeCount: episodes.length
        };
      });
      metaEl.textContent = `${groups.size} series · ${episodeCount} ${episodeCount === 1 ? "episode" : "episodes"}`;
    } else {
      metaEl.textContent = `${state.extraFilters.series} · ${episodeCount} ${episodeCount === 1 ? "episode" : "episodes"}`;
    }
  }
  cardCache.clear();
  gridEl.innerHTML = "";
  renderVisibleCards();
  requestAnimationFrame(renderVisibleCards);
  document.dispatchEvent(new CustomEvent("browse-changed"));
}

const sortOrderEl = document.getElementById("sort-order");
const savedSortOrder = localStorage.getItem("benos-sort-order");
sortOrderEl.value = [...sortOrderEl.options].some((option) => option.value === savedSortOrder) ? savedSortOrder : "title";

function hasDuration(item) {
  return typeof item.durationSeconds === "number" && Number.isFinite(item.durationSeconds) && item.durationSeconds >= 0;
}

function compareEpisodes(a, b) {
  const byShow = (a.seriesName || a.showTitle || a.title || "").localeCompare(
    b.seriesName || b.showTitle || b.title || "", undefined, { numeric: true, sensitivity: "base" });
  return byShow || (a.season ?? 0) - (b.season ?? 0) || (a.episode ?? 0) - (b.episode ?? 0) ||
    (a.fileName || "").localeCompare(b.fileName || "", undefined, { numeric: true, sensitivity: "base" });
}

function sortFilteredItems() {
  const order = sortOrderEl.value;
  if (order === "title") {
    if (currentLibraryKind() === "series") state.filteredItems.sort(compareEpisodes);
    return;
  }
  state.filteredItems.sort((a, b) => {
    if (order === "rating") return (b.rating || 0) - (a.rating || 0);
    if (order === "shortest" || order === "longest") {
      const aKnown = hasDuration(a);
      const bKnown = hasDuration(b);
      if (!aKnown && !bKnown) return 0;
      if (!aKnown) return 1;
      if (!bKnown) return -1;
      const difference = a.durationSeconds - b.durationSeconds;
      return order === "shortest" ? difference : -difference;
    }
    if (!a.dateStart && !b.dateStart) return 0;
    if (!a.dateStart) return 1;
    if (!b.dateStart) return -1;
    const comparison = a.dateStart < b.dateStart ? -1 : a.dateStart > b.dateStart ? 1 : 0;
    return order === "oldest" ? comparison : -comparison;
  });
}

function refreshBrowseResults() {
  const gridTop = gridEl.getBoundingClientRect().top + window.scrollY;
  if (window.scrollY > gridTop) window.scrollTo(0, 0);
  applyFilters();
}

sortOrderEl.addEventListener("change", () => {
  localStorage.setItem(`benos-sort-order-${browseContext}`, sortOrderEl.value);
  if (browseContext === "all") localStorage.setItem("benos-sort-order", sortOrderEl.value);
  refreshBrowseResults();
});

document.getElementById("year-filters").addEventListener("click", (event) => {
  const button = event.target.closest("button[data-year]");
  if (!button) return;
  const year = button.dataset.year;
  state.yearFilter = state.yearFilter === year ? "all" : year;
  refreshBrowseResults();
});

for (const [id, direction] of [["years-prev", -1], ["years-next", 1]]) {
  document.getElementById(id).addEventListener("click", () => {
    const container = document.getElementById("year-filters");
    container.scrollBy({ left: direction * Math.max(150, container.clientWidth * 0.8), behavior: "smooth" });
  });
}
document.getElementById("year-filters").addEventListener("scroll", updateYearScrollButtons, { passive: true });
new ResizeObserver(updateYearScrollButtons).observe(document.getElementById("year-filters"));

function metadataDate(item) {
  return item.dateText ?? (item.year ? String(item.year) : "");
}

function gridMetrics() {
  const landscape = state.orientation === "landscape";
  const size = landscape
    ? Math.min(zoomState.current * 1.75, gridEl.clientWidth || zoomState.current * 1.75)
    : zoomState.current;
  const width = Math.max(gridEl.clientWidth, size);
  const columns = Math.max(1, Math.floor((width + GRID_GAP) / (size + GRID_GAP)));
  const cardHeight = size * (landscape ? 9 / 16 : 1.5) + TITLE_BLOCK;
  const rows = Math.ceil((state.displayItems || state.filteredItems).length / columns) || 1;
  return {
    size,
    columns,
    cardHeight,
    rowHeight: cardHeight + GRID_GAP,
    rows,
    totalHeight: rows * (cardHeight + GRID_GAP)
  };
}

function renderVisibleCards() {
  const metrics = gridMetrics();
  gridEl.style.height = `${metrics.totalHeight}px`;
  const gridTop = gridEl.getBoundingClientRect().top + window.scrollY;
  const viewTop = window.scrollY - gridTop - metrics.rowHeight;
  const viewBottom = window.scrollY + window.innerHeight - gridTop + metrics.rowHeight;
  const firstRow = Math.max(0, Math.floor(viewTop / metrics.rowHeight));
  const lastRow = Math.min(metrics.rows - 1, Math.ceil(viewBottom / metrics.rowHeight));
  const needed = new Set();

  for (let row = firstRow; row <= lastRow; row += 1) {
    for (let column = 0; column < metrics.columns; column += 1) {
      const index = row * metrics.columns + column;
          const item = (state.displayItems || state.filteredItems)[index];
      if (!item) continue;
      needed.add(item.id);
      const card = cardCache.get(item.id) || createCard(item);
      cardCache.set(item.id, card);
      card.style.width = `${metrics.size}px`;
      card.style.transform = `translate(${column * (metrics.size + GRID_GAP)}px, ${row * metrics.rowHeight}px)`;
      if (!card.isConnected) gridEl.appendChild(card);
    }
  }

  for (const [id, card] of cardCache) {
    if (!needed.has(id) && card.isConnected) {
      card.remove();
    }
  }
  if (cardCache.size > CARD_CACHE_LIMIT) {
    for (const [id, card] of cardCache) {
      if (!needed.has(id)) {
        card.remove();
        cardCache.delete(id);
        if (cardCache.size <= CARD_CACHE_LIMIT) break;
      }
    }
  }
}

function createCard(item) {
  const card = document.createElement("article");
  card.className = "card";
  card.tabIndex = 0;
  card.onclick = () => openDetail(item);
  const posterWrap = document.createElement("div");
  posterWrap.className = "poster-wrap";
  const poster = document.createElement("img");
  poster.className = "poster";
  poster.alt = item.title;
  poster.loading = "lazy";
  poster.src = posterUrl(item);
  const backdrop = document.createElement("div");
  backdrop.className = "poster-backdrop";
  backdrop.setAttribute("aria-hidden", "true");
  poster.onload = () => {
    if (poster.naturalHeight > poster.naturalWidth) {
      poster.classList.add("portrait-art");
      backdrop.style.backgroundImage = `url("${poster.src}")`;
      posterWrap.classList.add("has-backdrop");
    }
  };
  poster.onerror = () => {
    const fallback = document.createElement("div");
    fallback.className = "poster-fallback";
    fallback.textContent = item.title;
    poster.replaceWith(fallback);
    backdrop.remove();
    posterWrap.classList.remove("has-backdrop");
  };
  const hover = document.createElement("div");
  hover.className = "hover-details";
  hover.innerHTML = hoverDetailsHtml(item);
  posterWrap.append(backdrop, poster, hover);
  const fileName = item.fileName || "";
  const extensionIndex = fileName.lastIndexOf(".");
  const extension = extensionIndex > 0 ? fileName.slice(extensionIndex + 1).toUpperCase() : "";
  if (extension) {
    const badge = document.createElement("span");
    badge.className = "format-badge";
    badge.textContent = extension;
    badge.title = `File format: ${extension}`;
    badge.setAttribute("aria-label", `File format: ${extension}`);
    posterWrap.appendChild(badge);
  }
  if (item.videoCodec) {
    const codecNames = {
      h264: "H.264",
      hevc: "HEVC",
      mpeg4: "MPEG-4",
      mpeg2video: "MPEG-2",
      mpeg1video: "MPEG-1",
      msmpeg4v3: "MS-MPEG4",
      av1: "AV1"
    };
    const codec = codecNames[item.videoCodec.toLowerCase()] || item.videoCodec.toUpperCase();
    const codecBadge = document.createElement("span");
    codecBadge.className = "format-badge codec-badge";
    codecBadge.textContent = codec;
    codecBadge.title = `Video codec: ${codecLabel(item)}`;
    codecBadge.setAttribute("aria-label", `Video codec: ${codec}`);
    posterWrap.appendChild(codecBadge);
  }
  const badges = [...posterWrap.querySelectorAll(".format-badge")];
  if (badges.length) {
    const badgeRow = document.createElement("div");
    badgeRow.className = "thumbnail-badges";
    badges.sort((a, b) => Number(b.classList.contains("codec-badge")) - Number(a.classList.contains("codec-badge")));
    badgeRow.append(...badges);
    posterWrap.appendChild(badgeRow);
  }
  const title = document.createElement("h3");
  title.textContent = item.showTitle ? `${item.showTitle}` : item.title;
  const sub = document.createElement("p");
  sub.textContent = item.mediaKind === "episode"
    ? `S${String(item.season).padStart(2, "0")}E${String(item.episode).padStart(2, "0")} · ${item.title}`
    : currentLibraryKind() === "movies"
      ? [metadataDate(item), itemGenres(item).slice(0, 2).join(", ")].filter(Boolean).join(" · ")
      : [metadataDate(item), item.videoCodec, item.audioCodec].filter(Boolean).join(" · ");
  if (item.rating) {
    sub.textContent = [`${"★".repeat(item.rating)}`, sub.textContent].filter(Boolean).join(" · ");
  }
  if (sortOrderEl.value === "shortest" || sortOrderEl.value === "longest") {
    sub.textContent = [hasDuration(item) ? formatDuration(item.durationSeconds) : "Unknown length", sub.textContent]
      .filter(Boolean).join(" · ");
  }
  if (item.isSeries && !item.seriesGroup) {
    title.textContent = item.seriesName || item.showTitle || item.title;
    const code = item.season != null && item.episode != null
      ? `S${String(item.season).padStart(2, "0")}E${String(item.episode).padStart(2, "0")}`
      : "";
    const episodeTitle = episodeTitleFromFile(item);
    sub.textContent = [item.rating ? "★".repeat(item.rating) : "", code, episodeTitle].filter(Boolean).join(" · ");
  } else if (!item.isSeries && item.mediaKind === "episode") {
    title.textContent = item.title;
    sub.textContent = [metadataDate(item), itemGenres(item).slice(0, 2).join(", ")].filter(Boolean).join(" · ");
  }
  if (item.seriesGroup) {
    title.textContent = item.seriesName;
    sub.textContent = `${item.episodeCount} ${item.episodeCount === 1 ? "episode" : "episodes"}`;
    poster.alt = item.seriesName;
    card.classList.add("series-card");
    posterWrap.querySelector(".thumbnail-badges")?.remove();
    hover.innerHTML = [
      ["Series", item.seriesName],
      ["Episodes", String(item.episodeCount)],
      ["Genre", itemGenres(item).join(", ") || "Unknown"]
    ].map(([label, value]) => `<div><span>${label}</span><strong>${escapeHtml(value)}</strong></div>`).join("");
    card.onclick = () => {
      state.extraFilters.series = item.seriesName;
      refreshBrowseResults();
      window.scrollTo(0, 0);
    };
  }
  card.onkeydown = (event) => {
    if (event.target === card && (event.key === "Enter" || event.key === " ")) {
      event.preventDefault();
      card.click();
    }
  };
  card.append(posterWrap, title, sub);
  return card;
}

function episodeTitleFromFile(item) {
  const name = (item.fileName || "").replace(/\.[^.]+$/, "");
  const match = name.match(/(?:S\d{1,2}[\s._-]*E\d{1,3}|\d{1,2}x\d{2,3}|(?:Season|Series)[\s._-]*\d{1,2}[\s._-]*(?:Episode|Ep)[\s._-]*\d{1,3})(?=$|[\s._-])[\s._-]*(.*)$/i);
  if (match) return match[1].replace(/\.+$/, "").trim();
  return item.title !== item.seriesName ? item.title : "";
}

function hoverDetailsHtml(item) {
  const rows = [
    ["Title", displayTitle(item)],
    ["Video date", metadataDate(item) || "Unknown"],
    ...(item.mediaKind !== "homevideo" ? [["Genre", itemGenres(item).join(", ") || "Unknown"]] : []),
    ["Location", item.location || "Unknown"],
    ["Codec", codecLabel(item)],
    ["Audio", item.audioCodec || "Unknown"],
    ["Resolution", resolutionLabel(item)],
    ["Frame size", frameSizeLabel(item)],
    ["Format", formatLabel(item)],
    ["Size", formatBytes(item.sizeBytes)],
    ["Duration", formatDuration(item.durationSeconds)],
    ["File modified", formatDate(item.lastWriteUtc)],
    ["File", item.fileName]
  ];
  return rows
    .map(([label, value]) => `<div><span>${label}</span><strong>${escapeHtml(value)}</strong></div>`)
    .join("");
}

function displayTitle(item) {
  if (item.mediaKind === "episode" && item.showTitle) {
    return `${item.showTitle} S${String(item.season).padStart(2, "0")}E${String(item.episode).padStart(2, "0")}`;
  }
  return item.title || item.fileName;
}

function codecLabel(item) {
  return [item.videoCodec, item.interlaced ? "interlaced" : ""]
    .filter(Boolean)
    .join(" · ") || "Unknown";
}

function resolutionLabel(item) {
  if (!item.height) return "Unknown";
  if (item.height >= 2000) return "2160p";
  if (item.height >= 1000) return "1080p";
  if (item.height >= 700) return "720p";
  if (item.height >= 560) return "576p";
  if (item.height >= 460) return "480p";
  return "SD";
}

function matchesSizeFilter(item, filter) {
  const label = resolutionLabel(item);
  if (filter === "all") return true;
  if (filter === "hd") return label === "720p";
  if (filter === "sd") return label !== "720p" && label !== "1080p" && label !== "2160p";
  return label === filter;
}

function frameSizeLabel(item) {
  return item.width && item.height ? `${item.width}×${item.height}` : "Unknown";
}

function formatLabel(item) {
  const extension = (item.fileName.split(".").pop() || "").toUpperCase();
  const container = item.container ? item.container.split(",")[0] : "";
  return [extension, container && container.toUpperCase() !== extension ? container : ""]
    .filter(Boolean)
    .join(" · ") || "Unknown";
}

function formatBytes(bytes) {
  if (!bytes && bytes !== 0) return "Unknown";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${value >= 10 || unit === 0 ? value.toFixed(0) : value.toFixed(1)} ${units[unit]}`;
}

function formatDuration(seconds) {
  if (!seconds && seconds !== 0) return "Unknown";
  const total = Math.round(seconds);
  const hours = Math.floor(total / 3600);
  const minutes = Math.floor((total % 3600) / 60);
  const secs = total % 60;
  return hours > 0
    ? `${hours}:${String(minutes).padStart(2, "0")}:${String(secs).padStart(2, "0")}`
    : `${minutes}:${String(secs).padStart(2, "0")}`;
}

function formatDate(value) {
  if (!value) return "Unknown";
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? "Unknown" : date.toLocaleString();
}

function escapeHtml(value) {
  return String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

function setMainView(view) {
  state.view = view;
  if (view !== "person") state.personId = null;
  const peopleView = view === "people";
  document.getElementById("people-view").hidden = !peopleView;
  gridEl.hidden = peopleView;
  metaEl.hidden = peopleView;
  document.querySelector(".toolbar").hidden = peopleView;
  document.getElementById("browse-controls").hidden = peopleView;
  document.getElementById("library-filters").hidden = peopleView;
  document.getElementById("browse-summary").hidden = peopleView;
  document.getElementById("person-actions").hidden = view !== "person";
  if (view !== "library") document.getElementById("series-back").hidden = true;
  document.dispatchEvent(new CustomEvent("browse-changed"));
}

const savedBrowseContexts = new Map();
let browseContext = "all";

function switchBrowseContext(key) {
  if (key === browseContext) return;
  savedBrowseContexts.set(browseContext, {
    sizeFilter: state.sizeFilter,
    yearFilter: state.yearFilter,
    extraFilters: { ...state.extraFilters },
    sort: sortOrderEl.value,
    search: searchEl.value
  });
  browseContext = key;
  const saved = savedBrowseContexts.get(key);
  state.sizeFilter = saved?.sizeFilter || "all";
  state.yearFilter = saved?.yearFilter || "all";
  state.extraFilters = saved ? { ...saved.extraFilters } : {};
  searchEl.value = saved?.search || "";

  const library = state.libraries.find((entry) => entry.id === state.libraryId);
  const kind = state.libraryId === ALL_MOVIES ? "movies" : state.libraryId === SERIES_LIBRARY ? "series" : library?.kind;
  const storedSort = localStorage.getItem(`benos-sort-order-${key}`);
  const fallbackSort = kind === "homevideos" ? "newest" : kind === "movies" || kind === "series" ? "title" : (localStorage.getItem("benos-sort-order") || "title");
  const sort = saved?.sort || storedSort || fallbackSort;
  sortOrderEl.value = [...sortOrderEl.options].some((option) => option.value === sort) ? sort : "title";

  searchEl.placeholder = kind === "movies" ? "Search movies" : kind === "series" ? "Search series" : kind === "homevideos" ? "Search home videos" : "Search titles";
  document.getElementById("year-label").textContent = kind === "movies" ? "Release year" : "Year";
  syncSizeFilters();
  document.getElementById("year-filters").scrollLeft = 0;
}

function selectLibrary(id, name) {
  state.libraryId = id;
  switchBrowseContext(id || "all");
  setMainView("library");
  headingEl.textContent = name;
  loadLibraries();
  loadItems();
}

function posterUrl(item, original = false) {
  const params = new URLSearchParams();
  if (original) params.set("original", "true");
  if (item.posterVersion) params.set("v", item.posterVersion);
  const query = params.toString();
  return `/api/library/items/${encodeURIComponent(item.id)}/poster${query ? `?${query}` : ""}`;
}

const playbackStatusEl = document.getElementById("playback-status");
let playbackController = null;
let currentDetail = null;

function renderDetail(item) {
  currentDetail = item;
  const title = item.showTitle ? `${item.showTitle} · ${item.title}` : item.title;
  document.getElementById("detail-title").textContent = title;
  document.getElementById("detail-sub").textContent = [
    metadataDate(item),
    item.location,
    itemGenres(item).join(", "),
    item.videoCodec && item.audioCodec ? `${item.videoCodec}/${item.audioCodec}` : item.videoCodec,
    item.edited ? "Edited" : item.source
  ].filter(Boolean).join(" · ");
  document.getElementById("detail-overview").textContent = item.overview || "No overview stored yet.";
  const poster = document.getElementById("detail-poster");
  poster.hidden = false;
  poster.onerror = () => { poster.hidden = true; };
  poster.src = posterUrl(item);

  const library = state.libraries.find((entry) => entry.id === item.libraryId);
  const rows = [
    ["Title", displayTitle(item)],
    ["Video date", metadataDate(item) || "Unknown"],
    ...(item.mediaKind !== "homevideo" ? [["Genre", itemGenres(item).join(", ") || "Unknown"]] : []),
    ["Location", item.location || "Unknown"],
    ["Codec", codecLabel(item)],
    ["Audio", item.audioCodec || "Unknown"],
    ["Resolution", resolutionLabel(item)],
    ["Frame size", frameSizeLabel(item)],
    ["Format", formatLabel(item)],
    ["Size", formatBytes(item.sizeBytes)],
    ["Duration", formatDuration(item.durationSeconds)],
    ["File modified", formatDate(item.lastWriteUtc)],
    ["File", item.fileName],
    ["Library", library ? library.name : item.libraryId],
    ["File location", item.filePath || item.relativePath || item.fileName]
  ];
  if (item.probeError) rows.push(["File issue", item.probeError]);
  const info = document.getElementById("detail-info");
  info.replaceChildren();
  for (const [label, value] of rows) {
    const row = document.createElement("div");
    const term = document.createElement("dt");
    term.textContent = label;
    const description = document.createElement("dd");
    description.textContent = value ?? "Unknown";
    row.append(term, description);
    info.appendChild(row);
  }

  document.getElementById("fullscreen-title").textContent = title;
  document.getElementById("fullscreen-details").textContent = [
    metadataDate(item),
    item.location,
    resolutionLabel(item),
    frameSizeLabel(item),
    codecLabel(item),
    item.audioCodec,
    formatLabel(item),
    formatBytes(item.sizeBytes),
    formatDuration(item.durationSeconds),
    (item.people || []).map((person) => person.name).join(", ")
  ].filter(Boolean).join(" · ");
  document.dispatchEvent(new CustomEvent("detail-rendered"));
}

function showPlaybackStatus(message) {
  playbackStatusEl.textContent = message;
  playbackStatusEl.hidden = !message;
}

let playbackSession = 0;
let playbackFallback = null;

async function openDetail(item, random = false) {
  if (window.videoPopout?.beforeOpen(item, random) === "restored") return;
  window.videoProgress?.finish();
  playbackSession++;
  playbackFallback = null;
  if (!random) document.dispatchEvent(new CustomEvent("single-video-opened"));
  playbackController?.abort();
  playbackController = null;
  playerEl.pause();
  playerEl.removeAttribute("src");
  playerEl.load();
  showPlaybackStatus("");
  renderDetail(item);
  if (!detailEl.open && !window.videoPopout?.isOpen()) detailEl.showModal();
  document.dispatchEvent(new CustomEvent("playback-opened", { detail: item }));
  fetch(`/api/library/items/${encodeURIComponent(item.id)}`)
    .then((response) => response.ok ? response.json() : null)
    .then((fresh) => {
      if (fresh && (detailEl.open || window.videoPopout?.isOpen()) && currentDetail === item) renderDetail(fresh);
    })
    .catch(() => {});
  if (!/\.(mts|m2ts|ts)$/i.test(item.fileName)) {
    playerEl.src = `/api/library/items/${item.id}/stream`;
    return;
  }

  const controller = new AbortController();
  playbackController = controller;
  showPlaybackStatus("Preparing video for playback…");
  try {
    const response = await fetch(`/api/library/items/${item.id}/playback`, { signal: controller.signal });
    if (!response.ok) {
      throw new Error(`Playback preparation failed (${response.status})`);
    }
    const playback = await response.json();
    if (controller.signal.aborted) return;
    showPlaybackStatus("");
    playerEl.src = playback.url;
  } catch (error) {
    if (!controller.signal.aborted) {
      showPlaybackStatus("Unable to prepare this video for playback. Close this window and try again.");
      document.dispatchEvent(new CustomEvent("playback-preparation-failed", { detail: item.id }));
    }
  } finally {
    if (playbackController === controller) {
      playbackController = null;
    }
  }
}

detailEl.addEventListener("close", () => {
  if (detailEl.open || window.videoPopout?.isOpen()) return;
  window.videoProgress?.finish();
  playbackController?.abort();
  playbackController = null;
  playerEl.pause();
  playerEl.removeAttribute("src");
  playerEl.load();
  showPlaybackStatus("");
});

function findPlayableCopy(item, items) {
  const normalize = (value) => (value || "").trim().toLocaleLowerCase();
  const title = normalize(item.title);
  if (!title || !item.year || !item.durationSeconds) return null;
  const tolerance = Math.max(10, item.durationSeconds * 0.005);
  const candidates = items.filter((other) => {
    if (other.id === item.id || other.missing || other.probeError) return false;
    if (other.mediaKind !== "movie" || normalize(other.title) !== title || other.year !== item.year) return false;
    if (!other.durationSeconds || Math.abs(other.durationSeconds - item.durationSeconds) > tolerance) return false;
    if (!/\.(mp4|m4v|webm)$/i.test(other.fileName || "")) return false;
    const video = (other.videoCodec || "").toLowerCase();
    const audio = (other.audioCodec || "").toLowerCase();
    const videoTypes = {
      h264: 'video/mp4; codecs="avc1.42E01E"',
      vp8: 'video/webm; codecs="vp8"',
      vp9: 'video/webm; codecs="vp9"',
      av1: 'video/mp4; codecs="av01.0.05M.08"'
    };
    if (!videoTypes[video] || !playerEl.canPlayType(videoTypes[video])) return false;
    return !audio || ["aac", "mp3", "opus", "vorbis"].includes(audio);
  });
  candidates.sort((a, b) =>
    Number(b.libraryId === item.libraryId) - Number(a.libraryId === item.libraryId) ||
    (b.height || 0) - (a.height || 0));
  return candidates[0] || null;
}

async function tryPlayableCopy(item) {
  const session = playbackSession;
  const source = playerEl.getAttribute("src");
  const fallback = { session, pending: true, active: false };
  playbackFallback = fallback;
  const active = () => session === playbackSession && currentDetail?.id === item.id &&
    playerEl.getAttribute("src") === source &&
    (detailEl.open || Boolean(window.videoPopout?.isOpen()));
  showPlaybackStatus("Looking for a playable copy of this movie…");
  try {
    const response = await fetch(`/api/library/items/${encodeURIComponent(item.id)}`);
    if (!response.ok) throw new Error("Unable to load movie details.");
    const fresh = await response.json();
    const listResponse = await fetch("/api/library/items");
    if (!listResponse.ok) throw new Error("Unable to load the library.");
    const items = await listResponse.json();
    if (!active()) return;
    const copy = findPlayableCopy(fresh, items);
    if (!copy) throw new Error("No playable copy found.");
    const position = Number.isFinite(playerEl.currentTime) ? playerEl.currentTime : 0;
    const url = `/api/library/items/${encodeURIComponent(copy.id)}/stream`;
    fallback.pending = false;
    fallback.active = true;
    playerEl.src = url;
    playerEl.addEventListener("loadedmetadata", () => {
      if (session !== playbackSession || playerEl.getAttribute("src") !== url) return;
      if (position > 0 && position < playerEl.duration) playerEl.currentTime = position;
    }, { once: true });
    showPlaybackStatus(`This AVI file cannot play in the browser. Using ${copy.fileName}.`);
    document.dispatchEvent(new CustomEvent("playback-fallback", { detail: item.id }));
  } catch {
    if (active()) {
      fallback.pending = false;
      fallback.active = false;
      showPlaybackStatus("This video could not be played in the browser.");
      document.dispatchEvent(new CustomEvent("playback-fallback-failed", { detail: item.id }));
    }
  }
}

playerEl.addEventListener("error", () => {
  if (playerEl.hasAttribute("src")) {
    const item = currentDetail;
    if (item && item.mediaKind === "movie" && /\.avi$/i.test(item.fileName || "") &&
        !playbackFallback &&
        playerEl.getAttribute("src") === `/api/library/items/${item.id}/stream`) {
      tryPlayableCopy(item);
      return;
    }
    if (playbackFallback) {
      playbackFallback.pending = false;
      playbackFallback.active = false;
    }
    showPlaybackStatus("This video could not be played in the browser.");
  }
});

async function pollJob() {
  const status = await fetch("/api/refresh").then((r) => r.json());
  if (status.state === "idle") {
    jobEl.textContent = status.message || "Idle";
  } else {
    jobEl.textContent = `${status.state}: ${status.processed}/${status.total} ${status.message || ""}`;
  }
  if (status.state !== "idle" && status.state !== "error") {
    setTimeout(pollJob, 1000);
  } else if (status.finishedUtc) {
    loadLibraries();
    loadItems();
    document.dispatchEvent(new CustomEvent("library-refreshed"));
  }
}

document.getElementById("refresh").onclick = async () => {
  const response = await fetch("/api/refresh", { method: "POST" });
  if (response.ok || response.status === 202 || response.status === 409) {
    pollJob();
  }
};
document.getElementById("close").onclick = () => {
  window.videoProgress?.finish();
  playbackController?.abort();
  playbackController = null;
  playerEl.pause();
  playerEl.removeAttribute("src");
  detailEl.close();
};
searchEl.oninput = () => loadItems();
zoomEl.addEventListener("input", () => setThumbTarget(Number(zoomEl.value)));
zoomEl.addEventListener("wheel", (event) => {
  event.preventDefault();
  nudgeZoom(event.deltaY < 0 ? 6 : -6);
}, { passive: false });
restoreThumbSize();
document.getElementById("size-filters").onclick = (event) => {
  const button = event.target.closest("button[data-size]");
  if (!button) return;
  state.sizeFilter = button.dataset.size;
  for (const item of document.querySelectorAll("#size-filters button")) {
    item.classList.toggle("active", item === button);
  }
  refreshBrowseResults();
};

const orientationEl = document.getElementById("orientation");

function applyThumbOrientation() {
  gridEl.classList.toggle("landscape", state.orientation === "landscape");
  for (const button of orientationEl.querySelectorAll("button[data-orientation]")) {
    const active = button.dataset.orientation === state.orientation;
    button.classList.toggle("active", active);
    button.setAttribute("aria-pressed", String(active));
  }
}

orientationEl.addEventListener("click", (event) => {
  const button = event.target.closest("button[data-orientation]");
  if (!button || button.dataset.orientation === state.orientation) return;

  const previous = gridMetrics();
  const gridTop = gridEl.getBoundingClientRect().top + window.scrollY;
  const scrolledIntoGrid = window.scrollY > gridTop;
  const anchor = scrolledIntoGrid
    ? Math.floor((window.scrollY - gridTop) / previous.rowHeight) * previous.columns
    : 0;

  state.orientation = button.dataset.orientation;
  localStorage.setItem("benos-thumb-orientation", state.orientation);
  applyThumbOrientation();

  const next = gridMetrics();
  gridEl.style.height = `${next.totalHeight}px`;
  if (scrolledIntoGrid) {
    window.scrollTo(0, gridTop + Math.floor(anchor / next.columns) * next.rowHeight);
  }
  renderVisibleCards();
});

applyThumbOrientation();

function restoreThumbSize() {
  const raw = localStorage.getItem("benos-thumb-size");
  const saved = raw === null ? NaN : Number(raw);
  const size = Number.isFinite(saved) ? clampZoom(saved) : 150;
  zoomEl.value = String(size);
  zoomState.current = size;
  zoomState.target = size;
  applyThumbSize(size);
}

function nudgeZoom(amount) {
  setThumbTarget(clampZoom(zoomState.target + amount));
}

function setThumbTarget(size) {
  const next = clampZoom(size);
  zoomState.target = next;
  zoomEl.value = String(next);
  localStorage.setItem("benos-thumb-size", String(Math.round(next)));
  document.getElementById("zoom-value").textContent = String(Math.round(next));
  if (!zoomState.frame) {
    zoomState.lastTime = 0;
    zoomState.frame = requestAnimationFrame(animateThumbSize);
  }
}

function animateThumbSize(now) {
  const previous = zoomState.lastTime || now;
  const dt = Math.min(32, Math.max(8, now - previous));
  zoomState.lastTime = now;
  const follow = 1 - Math.exp(-dt / 55);
  zoomState.current += (zoomState.target - zoomState.current) * follow;
  if (Math.abs(zoomState.target - zoomState.current) < 0.15) {
    zoomState.current = zoomState.target;
  }
  applyThumbSize(zoomState.current);
  renderVisibleCards();
  if (zoomState.current !== zoomState.target) {
    zoomState.frame = requestAnimationFrame(animateThumbSize);
  } else {
    zoomState.frame = 0;
    zoomState.lastTime = 0;
  }
}

function applyThumbSize(size) {
  document.documentElement.style.setProperty("--thumb-size", `${size}px`);
  document.getElementById("zoom-value").textContent = String(Math.round(size));
}

function pointerDistance() {
  const points = [...zoomState.pointers.values()];
  if (points.length < 2) return 0;
  return Math.hypot(points[0].x - points[1].x, points[0].y - points[1].y);
}

window.addEventListener("scroll", () => renderVisibleCards(), { passive: true });
window.addEventListener("resize", () => renderVisibleCards());
gridEl.addEventListener("wheel", (event) => {
  if (!event.ctrlKey && !event.metaKey) return;
  event.preventDefault();
  nudgeZoom(event.deltaY < 0 ? 8 : -8);
}, { passive: false });
gridEl.addEventListener("pointerdown", (event) => {
  zoomState.pointers.set(event.pointerId, { x: event.clientX, y: event.clientY });
  if (zoomState.pointers.size === 2) {
    zoomState.pinchStartDistance = pointerDistance();
    zoomState.pinchStartSize = zoomState.target;
  }
});
gridEl.addEventListener("pointermove", (event) => {
  if (!zoomState.pointers.has(event.pointerId)) return;
  zoomState.pointers.set(event.pointerId, { x: event.clientX, y: event.clientY });
  if (zoomState.pointers.size < 2 || !zoomState.pinchStartDistance) return;
  event.preventDefault();
  const scale = pointerDistance() / zoomState.pinchStartDistance;
  setThumbTarget(zoomState.pinchStartSize * scale);
});
function endPointer(event) {
  zoomState.pointers.delete(event.pointerId);
  if (zoomState.pointers.size < 2) {
    zoomState.pinchStartDistance = 0;
  }
}
gridEl.addEventListener("pointerup", endPointer);
gridEl.addEventListener("pointercancel", endPointer);
gridEl.addEventListener("pointerleave", endPointer);

let movieRevision = null;
let movieLastReload = 0;

async function pollMovieMetadata() {
  try {
    const response = await fetch("/api/movies/status");
    if (response.ok) {
      const status = await response.json();
      const progress = document.getElementById("movie-progress");
      progress.hidden = !status.running;
      progress.textContent = status.running
        ? `Downloading movie posters and genres: ${status.processed} of ${status.total}`
        : "";
      if (movieRevision === null) {
        movieRevision = status.revision;
      } else if (status.revision !== movieRevision &&
                 (!status.running || Date.now() - movieLastReload > 15000)) {
        movieRevision = status.revision;
        movieLastReload = Date.now();
        await loadItems();
      }
      setTimeout(pollMovieMetadata, status.running ? 3000 : 10000);
      return;
    }
  } catch {
    // Retry if the server is restarting.
  }
  setTimeout(pollMovieMetadata, 10000);
}

loadLibraries();
loadItems();
pollJob();
pollMovieMetadata();
