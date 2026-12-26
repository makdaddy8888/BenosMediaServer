(() => {
  const $ = (id) => document.getElementById(id);
  const dialog = $("updates-dialog");
  const labels = {
    "not-run": "No update check has run yet.",
    running: "Checking for updates…",
    "up-to-date": "Everything is up to date.",
    updated: "Updates installed successfully.",
    "completed-with-warnings": "Update check completed with warnings.",
    deferred: "Update postponed while the library is updating.",
    failed: "The update failed.",
    "rolled-back": "The update failed and the previous version was restored.",
    "rollback-failed": "The update and recovery failed. Check the update logs."
  };

  function fill(list, values) {
    list.replaceChildren();
    for (const value of values || []) {
      const item = document.createElement("li");
      item.textContent = value;
      list.appendChild(item);
    }
  }

  $("updates-nav").onclick = async () => {
    dialog.showModal();
    $("updates-status").textContent = "Loading…";
    fill($("updates-messages"), []);
    fill($("updates-warnings"), []);
    try {
      const response = await fetch("/api/updates");
      if (!response.ok) throw new Error(`The request failed (${response.status}).`);
      const data = await response.json();
      let text = labels[data.state] || data.state;
      const time = data.finishedUtc || data.startedUtc;
      if (time) text += ` Last check: ${new Date(time).toLocaleString()}.`;
      $("updates-status").textContent = text;
      fill($("updates-messages"), data.messages);
      fill($("updates-warnings"), data.warnings);
    } catch (error) {
      $("updates-status").textContent = error.message;
    }
  };
  $("updates-close").onclick = () => dialog.close();
})();
