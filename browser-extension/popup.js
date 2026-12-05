"use strict";
const $ = id => document.getElementById(id);

function say(text, bad) {
  $("message").textContent = text;
  $("message").className = bad ? "bad" : "muted";
  $("message").hidden = !text;
}

async function refresh() {
  const { setUp, running, enabled, error } = await haulStatus();
  const ready = setUp && enabled;
  $("dot").className = "dot " + (ready && running ? "ok" : ready ? "" : "bad");
  $("sendPage").hidden = !ready;
  $("getHaul").hidden = setUp;
  $("status").textContent = !setUp ? error
    : !running ? "Haul isn't running. It starts when you send it something."
    : !enabled ? "Browser integration is off in Haul's Settings."
    : "Connected to Haul.";
  $("dot").title = $("status").textContent;
}

$("sendPage").addEventListener("click", async () => {
  $("sendPage").disabled = true;
  say("");
  const [tab] = await api.tabs.query({ active: true, currentWindow: true });
  const result = await api.runtime.sendMessage({ type: "send-page", tab: { id: tab.id, url: tab.url } });
  say(result.ok ? `Sent ${result.count} link${result.count === 1 ? "" : "s"} to Haul.` : result.error, !result.ok);
  $("sendPage").disabled = false;
  refresh();
});

$("startNow").addEventListener("change", () => api.storage.local.set({ startNow: $("startNow").checked }));

// Taking over downloads needs the downloads permission, asked for here (it must come straight from the click).
$("takeOver").addEventListener("change", () => {
  const box = $("takeOver");
  const request = box.checked
    ? api.permissions.request({ permissions: ["downloads"] })
    : api.permissions.remove({ permissions: ["downloads"] }).then(() => false);
  request.then(granted => {
    box.checked = !!granted;
    api.storage.local.set({ takeOver: !!granted });
  }, e => {
    box.checked = false;
    say(e.message, true);
  });
});

(async () => {
  const saved = await api.storage.local.get(["startNow", "takeOver"]);
  const allowed = await api.permissions.contains({ permissions: ["downloads"] });
  $("startNow").checked = !!saved.startNow;
  $("takeOver").checked = !!saved.takeOver && allowed;
  refresh();
})();
