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
  $("streams").hidden = !ready || $("streams").childElementCount < 2;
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
    $("takeOverOptions").hidden = !granted;
    api.storage.local.set({ takeOver: !!granted });
    if (!granted && $("sendCookies").checked) {
      $("sendCookies").checked = false;
      api.storage.local.set({ sendCookies: false });
      api.permissions.remove(SITE_ACCESS);
    }
  }, e => {
    box.checked = false;
    say(e.message, true);
  });
});

$("sendCookies").addEventListener("change", () => {
  const box = $("sendCookies");
  const request = box.checked ? api.permissions.request(SITE_ACCESS) : api.permissions.remove(SITE_ACCESS).then(() => false);
  request.then(granted => {
    box.checked = !!granted;
    api.storage.local.set({ sendCookies: !!granted });
  }, e => {
    box.checked = false;
    say(e.message, true);
  });
});

$("minSize").addEventListener("change", () => api.storage.local.set({ minSizeMB: Number($("minSize").value) }));

$("keepNext").addEventListener("click", async () => {
  await keepNext(5 * 60_000);
  say("The next download you start stays in the browser.");
});

/** "Not on example.com", for the site in the current tab. */
function showSite(tab, skipSites) {
  if (!/^https?:/.test(tab?.url ?? "")) return;
  const host = new URL(tab.url).hostname.replace(/^www\./, "");
  $("skipHost").textContent = host;
  $("skipSite").checked = skipSites.includes(host);
  $("skipRow").hidden = false;
  $("skipSite").addEventListener("change", async () => {
    const { skipSites: sites = [] } = await api.storage.local.get("skipSites");
    const others = sites.filter(s => s !== host);
    api.storage.local.set({ skipSites: $("skipSite").checked ? [...others, host] : others });
  });
}

/** The HLS and DASH streams a page has loaded. Runs inside the page (and the frames the extension may look into). */
function collectStreams() {
  const media = [...document.querySelectorAll("video[src], source[src]")].map(m => m.src);
  const loaded = performance.getEntriesByType("resource").map(r => r.name);
  const isStream = url => { try { return /\.(m3u8|mpd)$/i.test(new URL(url).pathname); } catch { return false; } };
  return [...media, ...loaded].filter(isStream).map(url => ({ url, page: location.href }));
}

async function showStreams(tab) {
  const results = await api.scripting.executeScript({ target: { tabId: tab.id, allFrames: true }, func: collectStreams });
  // The first one a player loads is the list of qualities; the rest are usually its parts.
  const streams = [...new Map(results.flatMap(r => r.result ?? []).map(s => [s.url, s])).values()].slice(0, 4);
  for (const stream of streams) {
    const address = new URL(stream.url);
    const button = document.createElement("button");
    button.textContent = `Save ${address.pathname.split("/").pop()} (${address.hostname})`;
    button.title = stream.url;
    button.addEventListener("click", async () => {
      button.disabled = true;
      const answer = await haulRequest({
        type: "stream", browser: browserName(), url: stream.url, title: tab.title ?? "", referrer: stream.page, start: $("startNow").checked,
      });
      say(answer.ok ? "Sent the video to Haul." : answer.error, !answer.ok);
      button.disabled = false;
    });
    $("streams").append(button);
  }
}

(async () => {
  const saved = await api.storage.local.get(["startNow", "takeOver", "sendCookies", "minSizeMB", "skipSites"]);
  const allowed = await api.permissions.contains({ permissions: ["downloads"] });
  $("startNow").checked = !!saved.startNow;
  $("takeOver").checked = !!saved.takeOver && allowed;
  $("takeOverOptions").hidden = !$("takeOver").checked;
  $("sendCookies").checked = !!saved.sendCookies && await api.permissions.contains(SITE_ACCESS);
  $("minSize").value = String(saved.minSizeMB ?? 0);
  try {
    const [tab] = await api.tabs.query({ active: true, currentWindow: true });
    showSite(tab, saved.skipSites ?? []);
    await showStreams(tab);
  } catch { /* a page scripts can't run on */ }
  refresh();
})();
