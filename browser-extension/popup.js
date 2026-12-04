"use strict";
const $ = id => document.getElementById(id);

function say(text, bad) {
  $("message").textContent = text;
  $("message").className = bad ? "bad" : "muted";
  $("message").hidden = !text;
}

async function refresh() {
  const { running, paired } = await haulStatus();
  $("dot").className = "dot " + (running && paired ? "ok" : "bad");
  $("connect").hidden = !running || paired;
  $("sendPage").hidden = !(running && paired);
  $("status").textContent = !running
    ? "Haul isn't running, or browser integration is off in Haul's Settings."
    : paired ? "Connected to Haul." : "Connect this browser so it can send links to Haul.";
  $("dot").title = $("status").textContent;
}

$("connect").addEventListener("click", async () => {
  $("connect").disabled = true;
  say("Switch to Haul and allow this browser.");
  try {
    await haulConnect();
    say("");
  } catch (e) {
    say(e.message, true);
  } finally {
    $("connect").disabled = false;
    refresh();
  }
});

$("sendPage").addEventListener("click", async () => {
  $("sendPage").disabled = true;
  const [tab] = await api.tabs.query({ active: true, currentWindow: true });
  const result = await api.runtime.sendMessage({ type: "send-page", tab: { id: tab.id, url: tab.url } });
  say(result.ok ? `Sent ${result.count} link${result.count === 1 ? "" : "s"} to Haul.` : result.error, !result.ok);
  $("sendPage").disabled = false;
});

for (const id of ["startNow", "takeOver"]) {
  $(id).addEventListener("change", () => api.storage.local.set({ [id]: $(id).checked }));
}

(async () => {
  const saved = await api.storage.local.get(["startNow", "takeOver"]);
  $("startNow").checked = !!saved.startNow;
  $("takeOver").checked = !!saved.takeOver;
  refresh();
})();
