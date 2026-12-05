"use strict";
// Chrome and Edge run this as a service worker (and load haul.js here); Firefox loads both from the manifest.
if (typeof haulSend === "undefined" && typeof importScripts === "function") {
  importScripts("haul.js");
}

const MENU = {
  link: "haul-link",
  media: "haul-media",
  selection: "haul-selection",
  page: "haul-page",
};
const MAX_PAGE_LINKS = 5000;

api.runtime.onInstalled.addListener(() => {
  api.storage.local.remove("token"); // from the days of pairing over 127.0.0.1:9666
  api.contextMenus.removeAll(() => {
    api.contextMenus.create({ id: MENU.link, title: "Download with Haul", contexts: ["link"] });
    api.contextMenus.create({ id: MENU.media, title: "Download with Haul", contexts: ["image", "video", "audio"] });
    api.contextMenus.create({ id: MENU.selection, title: "Send selected links to Haul", contexts: ["selection"] });
    api.contextMenus.create({ id: MENU.page, title: "Send all links on this page to Haul", contexts: ["page"] });
  });
});

async function settings() {
  return Object.assign({ startNow: false, takeOver: false }, await api.storage.local.get(["startNow", "takeOver"]));
}

/** A brief mark on the toolbar button: ✓ sent, ! went wrong (the tooltip says what). */
async function flash(ok, message) {
  await api.action.setBadgeBackgroundColor({ color: ok ? "#0f7b0f" : "#c42b1c" });
  await api.action.setBadgeText({ text: ok ? "✓" : "!" });
  await api.action.setTitle({ title: message });
  setTimeout(async () => {
    await api.action.setBadgeText({ text: "" });
    await api.action.setTitle({ title: "Haul" });
  }, ok ? 2500 : 8000);
}

async function send(payload) {
  try {
    const count = await haulSend(Object.assign({ start: (await settings()).startNow }, payload));
    await flash(true, `Sent ${count} link${count === 1 ? "" : "s"} to Haul`);
  } catch (e) {
    await flash(false, e.message);
  }
}

/** Links in the page: in the selection, or all of them. Runs inside the page. */
function collectLinks(selectionOnly, max) {
  const urls = new Set();
  const add = href => { if (/^(https?|ftp):/i.test(href) && urls.size < max) urls.add(href); };
  if (selectionOnly) {
    const selection = getSelection();
    for (let i = 0; i < selection.rangeCount; i++) {
      const box = document.createElement("div");
      box.appendChild(selection.getRangeAt(i).cloneContents());
      box.querySelectorAll("a[href]").forEach(a => add(new URL(a.getAttribute("href"), document.baseURI).href));
    }
    return { urls: [...urls], text: selection.toString() };
  }
  document.querySelectorAll("a[href], area[href]").forEach(a => add(a.href));
  document.querySelectorAll("video[src], audio[src], source[src]").forEach(m => add(m.src));
  return { urls: [...urls], text: "" };
}

async function linksIn(tab, selectionOnly) {
  const [result] = await api.scripting.executeScript({
    target: { tabId: tab.id },
    func: collectLinks,
    args: [selectionOnly, MAX_PAGE_LINKS],
  });
  return result?.result ?? { urls: [], text: "" };
}

api.contextMenus.onClicked.addListener(async (info, tab) => {
  switch (info.menuItemId) {
    case MENU.link:
      return send({ urls: [info.linkUrl] });
    case MENU.media:
      return send({ urls: [info.srcUrl] });
    case MENU.selection: {
      let found = { urls: [], text: info.selectionText ?? "" };
      try { found = await linksIn(tab, true); } catch { /* a page scripts can't run on: the plain text will do */ }
      return send({ urls: found.urls, text: found.text || info.selectionText || "" });
    }
    case MENU.page:
      try {
        const found = await linksIn(tab, false);
        return send({ urls: found.urls.length ? found.urls : [tab.url] });
      } catch {
        return flash(false, "Haul can't read the links on this page.");
      }
  }
});

// The popup asks for the current page's links this way.
api.runtime.onMessage.addListener((message, sender, reply) => {
  if (message?.type === "send-page") {
    (async () => {
      try {
        const found = await linksIn(message.tab, false);
        const count = await haulSend({ urls: found.urls.length ? found.urls : [message.tab.url], start: (await settings()).startNow });
        reply({ ok: true, count });
      } catch (e) {
        reply({ ok: false, error: e.message });
      }
    })();
    return true; // replies later
  }
  return false;
});

// Taking over the browser's own downloads, when turned on: Haul gets the link and the browser lets go.
// If Haul doesn't take it (not set up, turned off), the browser carries on as usual. This needs the downloads
// permission, which the extension asks for only when the option is turned on.
async function onDownload(item) {
  const { takeOver } = await settings();
  const url = item.finalUrl || item.url;
  if (!takeOver || !/^(https?|ftp):/i.test(url) || item.state !== "in_progress") return;

  try {
    await haulSend({ urls: [url], start: true });
  } catch (e) {
    await flash(false, "Left to the browser: " + e.message);
    return;
  }
  try {
    await api.downloads.cancel(item.id);
    await api.downloads.erase({ id: item.id });
  } catch {
    // Already finished: both have it now.
  }
  await flash(true, "Haul took over the download");
}

let watchingDownloads = false;
function watchDownloads() {
  if (api.downloads && !watchingDownloads) {
    api.downloads.onCreated.addListener(onDownload);
    watchingDownloads = true;
  }
}
watchDownloads();

// The popup asks for the permission; the answer may come after it has closed (Firefox closes it for the prompt).
api.permissions.onAdded.addListener(p => {
  if (p.permissions?.includes("downloads")) {
    api.storage.local.set({ takeOver: true });
    watchDownloads();
  }
});
api.permissions.onRemoved.addListener(p => {
  if (p.permissions?.includes("downloads")) api.storage.local.set({ takeOver: false });
});
