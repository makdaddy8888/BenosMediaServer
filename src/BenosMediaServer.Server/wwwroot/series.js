(() => {
  const $ = (id) => document.getElementById(id);
  const dialog = $("series-dialog");
  let movingId = null;

  $("series-back").onclick = () => {
    state.extraFilters.series = "all";
    state.extraFilters.season = "all";
    refreshBrowseResults();
  };

  document.addEventListener("detail-rendered", () => {
    const item = currentDetail;
    const library = state.libraries.find((entry) => entry.id === item?.libraryId);
    $("section-controls").hidden = library?.kind !== "movies";
    $("move-section").textContent = item?.isSeries ? "Move to Movies" : "Move to Series";
    $("section-error").textContent = "";
    if (item?.isSeries) {
      const code = item.season != null && item.episode != null
        ? `S${String(item.season).padStart(2, "0")}E${String(item.episode).padStart(2, "0")}`
        : "";
      const episode = episodeTitleFromFile(item);
      const title = [item.seriesName, [code, episode].filter(Boolean).join(" · ")].filter(Boolean).join(" — ");
      $("detail-title").textContent = title;
      $("fullscreen-title").textContent = title;
    }
  });

  async function move(id, section, seriesName) {
    const response = await fetch(`/api/library/items/${encodeURIComponent(id)}/section`, {
      method: "PUT",
      headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
      body: JSON.stringify({ section, seriesName })
    });
    if (!response.ok) {
      let message = `Unable to move this video (${response.status}).`;
      try {
        const body = await response.json();
        message = body.error || message;
      } catch {
        // Keep the default message.
      }
      throw new Error(message);
    }
    const saved = await response.json();
    if (currentDetail?.id === id) {
      saved.filePath = currentDetail.filePath || saved.filePath;
      renderDetail(saved);
    }
    await Promise.all([loadLibraries(), loadItems()]);
  }

  $("move-section").onclick = async () => {
    const item = currentDetail;
    if (!item) return;
    if (window.watchEditor?.isOpen()) {
      $("section-error").textContent = "Save or close the details panel before moving this video.";
      return;
    }
    if (item.isSeries) {
      $("move-section").disabled = true;
      try {
        await move(item.id, "movies", null);
      } catch (error) {
        $("section-error").textContent = error.message;
      } finally {
        $("move-section").disabled = false;
      }
      return;
    }

    movingId = item.id;
    $("series-name").value = item.showTitle || item.title || "";
    $("series-error").hidden = true;
    $("series-names").replaceChildren();
    dialog.showModal();
    $("series-name").focus();
    $("series-name").select();
    try {
      const items = await fetch("/api/library/items").then((response) => response.json());
      const names = [...new Set(items.filter((entry) => entry.isSeries).map((entry) => entry.seriesName))]
        .sort((a, b) => a.localeCompare(b));
      for (const name of names) {
        const option = document.createElement("option");
        option.value = name;
        $("series-names").appendChild(option);
      }
    } catch {
      // The user can still enter a series name.
    }
  };

  $("series-cancel").onclick = () => dialog.close();
  $("series-form").onsubmit = async (event) => {
    event.preventDefault();
    const name = $("series-name").value.trim();
    if (!name || !movingId) return;
    $("series-save").disabled = true;
    try {
      await move(movingId, "series", name);
      dialog.close();
    } catch (error) {
      $("series-error").textContent = error.message;
      $("series-error").hidden = false;
    } finally {
      $("series-save").disabled = false;
    }
  };
})();
