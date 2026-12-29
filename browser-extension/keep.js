"use strict";
// Runs on pages only when the user gave the extension site access: tells it that a link was Alt-clicked, so the
// download that follows stays in the browser. It reads nothing from the page.
addEventListener("pointerdown", e => {
  if (e.altKey && e.isTrusted) {
    (globalThis.browser ?? globalThis.chrome).runtime.sendMessage({ type: "keep" });
  }
}, true);
