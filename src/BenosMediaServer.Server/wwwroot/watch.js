(() => {
  const $ = (id) => document.getElementById(id);
  const wrap = $("player-wrap");
  let random = null;
  let playToken = 0;
  let skipTimer = 0;
  let advanceAfterEdit = false;
  let ratingSaving = false;

  function shuffle(items) {
    const result = [...items];
    for (let i = result.length - 1; i > 0; i--) {
      const j = Math.floor(Math.random() * (i + 1));
      [result[i], result[j]] = [result[j], result[i]];
    }
    return result;
  }

  function updateRandomControls() {
    $("random-controls").hidden = !random;
    $("fullscreen-random").hidden = !random || document.fullscreenElement !== wrap;
    if (!random) return;
    const text = `Random play · ${random.index + 1} of ${random.queue.length}`;
    $("random-position").textContent = text;
    $("fullscreen-random-position").textContent = text;
    for (const id of ["random-prev", "fullscreen-random-prev"]) {
      $(id).disabled = random.index <= 0;
    }
    for (const id of ["random-next", "fullscreen-random-next"]) {
      $(id).disabled = random.index >= random.queue.length - 1;
    }
  }

  function stopRandom() {
    random = null;
    playToken++;
    clearTimeout(skipTimer);
    advanceAfterEdit = false;
    updateRandomControls();
  }

  function prepareToLeaveEditor() {
    if (!window.watchEditor) return true;
    if (window.watchEditor.isSaving()) return false;
    if (window.watchEditor.isDirty() &&
        !window.confirm("Discard the unsaved details for this video?")) return false;
    return window.watchEditor.close();
  }

  function watching() {
    return detailEl.open || Boolean(window.videoPopout?.isOpen());
  }

  async function playRandomCurrent() {
    if (!random) return;
    clearTimeout(skipTimer);
    advanceAfterEdit = false;
    const token = ++playToken;
    const item = random.queue[random.index];
    updateRandomControls();
    await openDetail(item, true);
    if (!random || token !== playToken || !watching()) return;
    if (detailEl.open) wrap.scrollIntoView({ block: "nearest" });
    if (!playerEl.hasAttribute("src")) return;
    try {
      await playerEl.play();
    } catch (error) {
      if (token === playToken && error.name === "NotAllowedError") {
        showPlaybackStatus("Press play on the video to start watching.");
      }
    }
  }

  function moveRandom(direction) {
    if (!random) return;
    const next = random.index + direction;
    if (next < 0 || next >= random.queue.length) return;
    if (!prepareToLeaveEditor()) return;
    random.index = next;
    playRandomCurrent();
  }

  $("random-play").onclick = () => {
    const items = state.filteredItems.filter((item) => !item.missing);
    if (!items.length) return;
    stopRandom();
    random = { queue: shuffle(items), index: 0 };
    playRandomCurrent();
  };

  for (const id of ["random-prev", "fullscreen-random-prev"]) {
    $(id).onclick = () => moveRandom(-1);
  }
  for (const id of ["random-next", "fullscreen-random-next"]) {
    $(id).onclick = () => moveRandom(1);
  }
  $("random-stop").onclick = stopRandom;

  document.addEventListener("single-video-opened", stopRandom);

  let removalOpen = false;
  window.watchRemoval = {
    begin() {
      removalOpen = true;
      clearTimeout(skipTimer);
    },
    cancel() {
      removalOpen = false;
      if (random && watching() &&
          (playerEl.ended || playerEl.error || (!playerEl.hasAttribute("src") && !playbackController))) {
        if (playerEl.ended) advanceAutomatically();
        else skipUnavailable();
      }
    },
    finish(id) {
      removalOpen = false;
      if (random) {
        const current = random.queue[random.index];
        const before = random.queue.slice(0, random.index).filter((item) => item.id === id).length;
        random.queue = random.queue.filter((item) => item.id !== id);
        random.index -= before;
        if (current?.id === id) {
          if (random.index < random.queue.length) {
            playRandomCurrent();
            return;
          }
        } else {
          updateRandomControls();
          return;
        }
      }
      detailEl.close();
    }
  };

  function advanceAutomatically() {
    if (!random || !detailEl.open || removalOpen) return;
    if (window.watchEditor?.isOpen()) {
      advanceAfterEdit = true;
      return;
    }
    advanceAfterEdit = false;
    if (random.index + 1 < random.queue.length) {
      random.index++;
      playRandomCurrent();
    } else {
      showPlaybackStatus("Random play finished. All videos in this selection have been played or skipped.");
    }
  }

  playerEl.addEventListener("ended", () => {
    if (random) advanceAutomatically();
  });

  function skipUnavailable() {
    if (!random || !detailEl.open || removalOpen) return;
    if (playbackFallback?.pending || playbackFallback?.active) return;
    clearTimeout(skipTimer);
    const token = playToken;
    if (random.index + 1 >= random.queue.length) {
      showPlaybackStatus("This video cannot be played. Random play has reached the end of this selection.");
      return;
    }
    showPlaybackStatus("This video cannot be played in the browser. Skipping to the next random video…");
    skipTimer = setTimeout(() => {
      if (token === playToken) advanceAutomatically();
    }, 1200);
  }

  playerEl.addEventListener("error", () => {
    if (playerEl.hasAttribute("src")) skipUnavailable();
  });
  document.addEventListener("playback-fallback", (event) => {
    if (!random || currentDetail?.id !== event.detail || !watching()) return;
    clearTimeout(skipTimer);
    const token = playToken;
    playerEl.play().catch((error) => {
      if (token === playToken && error.name === "NotAllowedError") {
        showPlaybackStatus("Press play to continue the video.");
      }
    });
  });
  document.addEventListener("playback-fallback-failed", (event) => {
    if (currentDetail?.id === event.detail) skipUnavailable();
  });
  document.addEventListener("playback-preparation-failed", (event) => {
    if (random && currentDetail?.id === event.detail) skipUnavailable();
  });

  document.addEventListener("watch-editor-closed", () => {
    if (advanceAfterEdit) {
      advanceAfterEdit = false;
      if (random && watching()) advanceAutomatically();
    }
  });

  $("close").addEventListener("click", (event) => {
    if (!prepareToLeaveEditor()) {
      event.preventDefault();
      event.stopImmediatePropagation();
    }
  }, true);

  detailEl.addEventListener("cancel", (event) => {
    if (window.watchEditor?.isOpen()) {
      event.preventDefault();
      prepareToLeaveEditor();
    }
  });

  document.addEventListener("keydown", (event) => {
    if (event.key !== "Escape" || !$("edit-dialog").classList.contains("live-editor") ||
        !$("edit-dialog").open) return;
    if (event.defaultPrevented) return;
    event.preventDefault();
    event.stopPropagation();
    prepareToLeaveEditor();
  });

  document.addEventListener("popout-stopped", stopRandom);

  detailEl.addEventListener("close", () => {
    if (detailEl.open) return;
    if (!window.videoPopout?.isOpen()) stopRandom();
    window.watchEditor?.close();
  });

  document.addEventListener("fullscreenchange", updateRandomControls);

  function renderRatings() {
    const rating = currentDetail?.rating || 0;
    for (const id of ["detail-rating", "live-rating"]) {
      const container = $(id);
      container.replaceChildren();
      for (let star = 1; star <= 5; star++) {
        const button = document.createElement("button");
        button.type = "button";
        button.textContent = star <= rating ? "★" : "☆";
        button.className = star <= rating ? "selected" : "";
        button.setAttribute("aria-label", `${star} ${star === 1 ? "star" : "stars"}`);
        button.setAttribute("aria-pressed", String(star === rating));
        button.title = `${star} ${star === 1 ? "star" : "stars"}`;
        button.disabled = ratingSaving;
        button.onclick = () => saveRating(star);
        container.appendChild(button);
      }
    }
    $("clear-rating").hidden = !rating;
    $("clear-rating").disabled = ratingSaving;
  }

  async function saveRating(rating) {
    if (!currentDetail || ratingSaving) return;
    const id = currentDetail.id;
    ratingSaving = true;
    $("rating-status").hidden = true;
    renderRatings();
    try {
      const response = await fetch(`/api/library/items/${encodeURIComponent(id)}/rating`, {
        method: "PUT",
        headers: { "Content-Type": "application/json", "X-Benos-Request": "1" },
        body: JSON.stringify({ rating })
      });
      if (!response.ok) throw new Error(`Unable to save rating (${response.status}).`);
      const saved = await response.json();
      if (currentDetail?.id === id) currentDetail.rating = saved.rating;
      for (const item of state.items) {
        if (item.id === id) item.rating = saved.rating;
      }
      if (random) {
        for (const item of random.queue) {
          if (item.id === id) item.rating = saved.rating;
        }
      }
      applyFilters();
    } catch (error) {
      $("rating-status").textContent = error.message;
      $("rating-status").hidden = false;
      if (document.fullscreenElement === wrap) {
        showPlaybackStatus(error.message);
      }
    } finally {
      ratingSaving = false;
      renderRatings();
    }
  }

  $("clear-rating").onclick = () => saveRating(null);
  let renderedId = null;
  document.addEventListener("detail-rendered", () => {
    if (renderedId !== currentDetail?.id) {
      $("rating-status").hidden = true;
      renderedId = currentDetail?.id;
    }
    renderRatings();
  });

  function updateRandomAvailability() {
    $("random-play").disabled = state.filteredItems.length === 0;
  }
  new MutationObserver(updateRandomAvailability).observe($("meta"), {
    childList: true, characterData: true, subtree: true
  });
  updateRandomAvailability();
})();
