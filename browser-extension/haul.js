"use strict";
// Talking to Haul, which listens on this PC only. Shared by the background worker and the popup.

const HAUL = "http://127.0.0.1:9666";
const api = globalThis.browser ?? globalThis.chrome;

/** This extension's origin, e.g. chrome-extension://abc…, which Haul ties the connection to. */
function extensionOrigin() {
  return api.runtime.getURL("").replace(/\/$/, "");
}

function browserName() {
  const brands = navigator.userAgentData?.brands?.map(b => b.brand) ?? [];
  for (const name of ["Microsoft Edge", "Google Chrome", "Brave", "Opera", "Vivaldi"]) {
    if (brands.includes(name)) return name;
  }
  if (/Firefox\//.test(navigator.userAgent)) return "Firefox";
  if (/Edg\//.test(navigator.userAgent)) return "Microsoft Edge";
  return brands.find(b => !/Not.A.Brand|Chromium/i.test(b)) ?? "Chromium";
}

async function haulToken() {
  return (await api.storage.local.get("token")).token ?? "";
}

async function haulFetch(path, body, token) {
  const headers = { "X-Haul-Extension": extensionOrigin() };
  if (body !== undefined) headers["Content-Type"] = "application/json";
  if (token) headers["Authorization"] = "Bearer " + token;
  return fetch(HAUL + path, { method: "POST", headers, body: body === undefined ? undefined : JSON.stringify(body), cache: "no-store" });
}

/** { running, paired } */
async function haulStatus() {
  try {
    const response = await haulFetch("/haul/ping", undefined, await haulToken());
    if (!response.ok) return { running: false, paired: false };
    const state = await response.json();
    return { running: state.app === "Haul", paired: !!state.paired };
  } catch {
    return { running: false, paired: false };
  }
}

/** Asks Haul to let this browser in; Haul shows a prompt. */
async function haulConnect() {
  let response;
  try {
    response = await haulFetch("/haul/pair", { name: browserName() });
  } catch {
    throw new Error("Haul isn't running.");
  }
  if (!response.ok) throw new Error(await response.text());
  const { token } = await response.json();
  await api.storage.local.set({ token });
}

/** Sends links to Haul: { urls, text, package, start }. Returns how many links Haul found. */
async function haulSend(payload) {
  let response;
  try {
    response = await haulFetch("/haul/links", payload, await haulToken());
  } catch {
    throw new Error("Haul isn't running. Start Haul and try again.");
  }
  if (response.status === 401) {
    await api.storage.local.remove("token");
    throw new Error("This browser isn't connected to Haul. Click the Haul button to connect.");
  }
  if (!response.ok) throw new Error(await response.text());
  return (await response.json()).links;
}
