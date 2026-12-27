(() => {
  const wrap = document.getElementById("player-wrap");
  const controls = document.createElement("div");
  controls.id = "player-seek-controls";
  controls.className = "actions";
  controls.setAttribute("role", "group");
  controls.setAttribute("aria-label", "Skip through video");

  function available() {
    return playerEl.hasAttribute("src") && playerEl.readyState >= 1 &&
      !playerEl.error && !window.videoProgress?.isPending() &&
      !window.videoPopout?.isTransferring();
  }

  function seek(delta) {
    if (!available()) return false;
    const target = Math.max(0, playerEl.currentTime + delta);
    playerEl.currentTime = Number.isFinite(playerEl.duration)
      ? Math.min(playerEl.duration, target)
      : target;
    return true;
  }

  const buttons = [
    { id: "seek-backward", delta: -10, text: "↶ Rewind 10s", label: "Rewind 10 seconds", key: "Left" },
    { id: "seek-forward", delta: 10, text: "Forward 10s ↷", label: "Forward 10 seconds", key: "Right" }
  ].map((option) => {
    const button = document.createElement("button");
    button.type = "button";
    button.id = option.id;
    button.textContent = option.text;
    button.title = `${option.label} (${option.key} arrow)`;
    button.setAttribute("aria-label", option.label);
    button.onclick = () => seek(option.delta);
    controls.append(button);
    return button;
  });
  wrap.after(controls);

  function update() {
    const disabled = !available();
    for (const button of buttons) button.disabled = disabled;
  }

  for (const type of ["loadstart", "loadedmetadata", "loadeddata", "canplay", "emptied", "error", "timeupdate", "seeked"]) {
    playerEl.addEventListener(type, update);
  }
  document.addEventListener("playback-opened", () => {
    for (const button of buttons) button.disabled = true;
  });
  document.addEventListener("popout-changed", update);

  document.addEventListener("fullscreenchange", () => {
    if (document.fullscreenElement === wrap) wrap.append(controls);
    else if (controls.parentElement !== wrap.parentElement || controls.previousElementSibling !== wrap) {
      wrap.after(controls);
    }
  });

  document.addEventListener("keydown", (event) => {
    if (event.key !== "ArrowLeft" && event.key !== "ArrowRight") return;
    if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    if (!detailEl.open || window.videoPopout?.isOpen()) return;

    const target = event.target instanceof Element ? event.target : null;
    if (target?.closest("input, textarea, select, [contenteditable]:not([contenteditable='false']), [role='slider'], .player-resize-handle, #subtitle-panel")) return;
    const dialog = target?.closest("dialog");
    if (dialog && dialog !== detailEl) return;
    const openDialogs = [...document.querySelectorAll("dialog[open]")];
    if (openDialogs.some((other) => other !== detailEl)) return;
    if (window.watchEditor?.isOpen() && target !== playerEl && !controls.contains(target)) return;

    if (seek(event.key === "ArrowLeft" ? -10 : 10)) {
      event.preventDefault();
      event.stopPropagation();
    }
  }, true);

  update();
})();
