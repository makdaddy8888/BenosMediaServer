(() => {
  const button = document.getElementById("update-movies");
  const status = document.getElementById("update-movies-status");
  let timer = null;
  let starting = false;
  let tracking = false;
  let lastProcessed = -1;
  let lastReload = 0;
  let running = false;

  async function reload(finished) {
    await loadLibraries();
    await loadItems();
    lastReload = Date.now();
    if (finished) document.dispatchEvent(new CustomEvent("library-refreshed"));
  }

  async function poll() {
    clearTimeout(timer);
    timer = null;
    try {
      const response = await fetch("/api/movies/update");
      if (!response.ok) throw new Error(`The request failed (${response.status}).`);
      const latest = await response.json();
      running = latest.running;
      button.disabled = starting || running;
      status.hidden = !latest.message;
      status.textContent = running && latest.total > 0
        ? `${latest.message} ${latest.processed} of ${latest.total}`
        : latest.message || "";

      if (running) {
        tracking = true;
        if (latest.processed !== lastProcessed && latest.processed > 0 && Date.now() - lastReload > 5000) {
          lastProcessed = latest.processed;
          await reload(false);
        }
        timer = setTimeout(poll, 1000);
      } else if (tracking) {
        tracking = false;
        lastProcessed = -1;
        await reload(true);
      }
    } catch (error) {
      if (tracking) {
        status.hidden = false;
        status.textContent = `Could not read movie update status. ${error.message}`;
        timer = setTimeout(poll, 3000);
      }
    }
  }

  button.onclick = async () => {
    if (starting) return;
    starting = true;
    button.disabled = true;
    try {
      const response = await fetch("/api/movies/update", {
        method: "POST",
        headers: { "X-Benos-Request": "1" }
      });
      if (!response.ok && response.status !== 409)
        throw new Error(`The request failed (${response.status}).`);
      tracking = true;
      await poll();
    } catch (error) {
      status.hidden = false;
      status.textContent = error.message;
    } finally {
      starting = false;
      button.disabled = running;
    }
  };

  poll();
})();
