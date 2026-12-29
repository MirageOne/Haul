"use strict";
// Talking to Haul through the browser's native messaging: the browser starts Haul's helper, which Haul registered
// for this Windows user, and only this extension may use it. Shared by the background script and the popup.

const HAUL_HOST = "app.haul.bridge";
const api = globalThis.browser ?? globalThis.chrome;
const IS_FIREFOX = /Firefox\//.test(navigator.userAgent);

/** What sending cookies with a download needs; asked for only when the user turns that on. */
const SITE_ACCESS = { permissions: ["cookies"], origins: ["<all_urls>"] };

/** The next download that starts within this time stays in the browser. */
const keepNext = milliseconds => api.storage.session.set({ keepUntil: Date.now() + milliseconds });

function browserName() {
  const brands = navigator.userAgentData?.brands?.map(b => b.brand) ?? [];
  for (const name of ["Microsoft Edge", "Google Chrome", "Brave", "Opera", "Vivaldi"]) {
    if (brands.includes(name)) return name;
  }
  if (/Firefox\//.test(navigator.userAgent)) return "Firefox";
  if (/Edg\//.test(navigator.userAgent)) return "Microsoft Edge";
  return brands.find(b => !/Not.A.Brand|Chromium/i.test(b)) ?? "Chromium";
}

/** What went wrong reaching Haul, in words. */
function explain(error) {
  const text = String(error?.message ?? error);
  if (/not found|no such native application/i.test(text)) {
    return "Haul isn't set up for this browser yet. Install Haul, or start it once if you have it (1.0.6 or later), then try again.";
  }
  if (/forbidden/i.test(text)) {
    return "This version of Haul doesn't know this copy of the extension. Update Haul, or install the extension from Haul: Settings > Browser.";
  }
  return "Couldn't reach Haul: " + text;
}

/** Sends a message to Haul and returns its answer: { ok, running, error, … }. */
async function haulRequest(message) {
  try {
    return await api.runtime.sendNativeMessage(HAUL_HOST, message);
  } catch (e) {
    return { ok: false, setUp: false, error: explain(e) };
  }
}

/** { setUp, running, enabled, error } */
async function haulStatus() {
  const answer = await haulRequest({ type: "ping" });
  return {
    setUp: answer.setUp !== false,
    running: !!answer.running,
    enabled: answer.enabled !== false,
    error: answer.error ?? "",
  };
}

/** Sends links to Haul (starting it if need be): { urls, text, package, start }. Returns how many links Haul found. */
async function haulSend(payload) {
  const answer = await haulRequest(Object.assign({ type: "links", browser: browserName() }, payload));
  if (!answer.ok) throw new Error(answer.error || "Haul didn't take the links.");
  return answer.links;
}
