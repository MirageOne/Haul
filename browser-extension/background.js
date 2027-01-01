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
  watchAltClicks();
  api.contextMenus.removeAll(() => {
    api.contextMenus.create({ id: MENU.link, title: "Download with Haul", contexts: ["link"] });
    api.contextMenus.create({ id: MENU.media, title: "Download with Haul", contexts: ["image", "video", "audio"] });
    api.contextMenus.create({ id: MENU.selection, title: "Send selected links to Haul", contexts: ["selection"] });
    api.contextMenus.create({ id: MENU.page, title: "Send all links on this page to Haul", contexts: ["page"] });
  });
});

const DEFAULTS = {
  startNow: false,
  takeOver: false,
  sendCookies: false, // send the browser's cookies along with a download it takes over
  minSizeMB: 0,       // smaller downloads stay in the browser
  skipSites: [],      // hosts whose downloads stay in the browser
};

async function settings() {
  return Object.assign({}, DEFAULTS, await api.storage.local.get(Object.keys(DEFAULTS)));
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
  if (message?.type === "keep") {
    keepNext(10_000); // an Alt-click on a page: the download it starts stays in the browser
    return false;
  }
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

/** Whether the next download was asked to stay in the browser (popup button, or Alt-click). Counts once. */
async function keepAsked() {
  const { keepUntil = 0 } = await api.storage.session.get("keepUntil");
  if (keepUntil) await api.storage.session.remove("keepUntil");
  return Date.now() < keepUntil;
}

const isWeb = url => /^https?:/i.test(url ?? "");

/** Whether an address is on one of the sites the user leaves to the browser (or a subdomain of one). */
function onSkippedSite(sites, url) {
  if (!isWeb(url)) return false;
  const host = new URL(url).hostname;
  return sites.some(site => host === site || host.endsWith("." + site));
}

const sizeOf = item => Math.max(item.fileSize ?? -1, item.totalBytes ?? -1);

/** The browser's cookies for some addresses, when the user lets the extension send them. */
async function cookiesFor(urls, storeId) {
  if (!api.cookies || !await api.permissions.contains(SITE_ACCESS)) return [];
  const found = new Map();
  for (const url of urls) {
    for (const c of await api.cookies.getAll(storeId ? { url, storeId } : { url })) {
      found.set([c.name, c.domain, c.path].join("\n"),
        { name: c.name, value: c.value, domain: c.domain, path: c.path, secure: c.secure, expirationDate: c.expirationDate });
    }
  }
  return [...found.values()];
}

// Taking over the browser's own downloads, when turned on: Haul checks that it gets the same file and the browser
// lets go. If Haul can't have it (a sign-in, a one-time link) or isn't there, the browser carries on as usual. This
// needs the downloads permission, which the extension asks for only when the option is turned on.
async function onDownload(item) {
  const { takeOver, sendCookies, minSizeMB, skipSites } = await settings();
  if (!takeOver || item.incognito || !isWeb(item.url) || item.state !== "in_progress") return;
  if (await keepAsked()) return;
  if ([item.referrer, item.url, item.finalUrl].some(url => onSkippedSite(skipSites, url))) return;

  let size = sizeOf(item);
  if (size <= 0) {
    // The size often comes a moment after the download starts.
    await new Promise(done => setTimeout(done, 400));
    const [now] = await api.downloads.search({ id: item.id });
    if (!now || now.state !== "in_progress") return;
    item = now;
    size = sizeOf(item);
  }
  if (size > 0 && size < minSizeMB * 1024 * 1024) return;

  // It waits while Haul looks at it. (Pausing in Firefox drops the connection, which not every download survives.)
  let paused = false;
  if (!IS_FIREFOX) {
    try { await api.downloads.pause(item.id); paused = true; } catch { /* finished already, or can't be paused */ }
  }
  // A small file can be finished before the browser has even woken the extension: it stays there, or there would be two.
  const [current] = await api.downloads.search({ id: item.id });
  if (!current || current.state !== "in_progress") return;
  item = current;

  const finalUrl = isWeb(item.finalUrl) ? item.finalUrl : item.url;
  let answer;
  try {
    answer = await haulRequest({
      type: "download",
      browser: browserName(),
      url: item.url,
      finalUrl,
      referrer: isWeb(item.referrer) ? item.referrer : "",
      fileName: (item.filename ?? "").split(/[\\/]/).pop(),
      size,
      mime: item.mime ?? "",
      cookies: sendCookies ? await cookiesFor([...new Set([item.url, finalUrl])], item.cookieStoreId) : [],
    });
    if (!answer.ok && /doesn't know that request/i.test(answer.error ?? "")) {
      // Haul before 1.0.12: it gets just the link.
      answer = await haulRequest({ type: "links", browser: browserName(), urls: [finalUrl], start: true });
    }
  } catch (e) {
    answer = { ok: false, error: e.message };
  }

  if (!answer.ok) {
    if (paused) {
      try { await api.downloads.resume(item.id); } catch { /* the user cancelled it meanwhile */ }
    }
    await flash(false, "Left to the browser: " + answer.error);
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

/** With site access, Alt-clicking a link keeps its download in the browser. */
async function watchAltClicks() {
  const id = "haul-keep";
  try {
    const [there] = await api.scripting.getRegisteredContentScripts({ ids: [id] });
    const allowed = await api.permissions.contains(SITE_ACCESS);
    if (allowed && !there) {
      await api.scripting.registerContentScripts([{ id, js: ["keep.js"], matches: ["<all_urls>"], allFrames: true, runAt: "document_start" }]);
    } else if (!allowed && there) {
      await api.scripting.unregisterContentScripts({ ids: [id] });
    }
  } catch { /* the button in the menu does the same */ }
}

// The popup asks for the permission; the answer may come after it has closed (Firefox closes it for the prompt).
api.permissions.onAdded.addListener(p => {
  if (p.permissions?.includes("cookies")) api.storage.local.set({ sendCookies: true });
  watchAltClicks();
  if (p.permissions?.includes("downloads")) {
    api.storage.local.set({ takeOver: true });
    watchDownloads();
  }
});
api.permissions.onRemoved.addListener(p => {
  if (p.permissions?.includes("cookies") || p.origins?.length) {
    api.storage.local.set({ sendCookies: false });
    watchAltClicks();
  }
  if (p.permissions?.includes("downloads")) api.storage.local.set({ takeOver: false });
});
