# Privacy

Haul and the Haul browser extension don't collect, send or sell any data about you. There are no accounts with
Haul, no analytics and no ads.

## The browser extension

- It sends links to the Haul app on the same PC only when you ask it to: from its menu, its right-click items, or
  (if you turn it on) a download you start in the browser. Links go to the app through the browser's native
  messaging, which never leaves your PC.
- It looks at a page only when you choose "Send all links on this page" or "Send selected links", to collect that
  page's links for Haul, or when you open its menu, to list the video streams that page has loaded. A stream goes to
  Haul only when you click it.
- With "Take over the browser's downloads" on, Haul gets each download's address, name, size and type, and the
  address of the page it came from.
- "Send sign-in cookies along" is off unless you turn it on, and the browser then asks you to allow access to all
  sites and their cookies. The extension reads only the cookies for a download it's handing over, and gives them only
  to Haul on the same PC. Haul sends them only to the sites they belong to, and keeps them with that download,
  encrypted for your Windows account, until you remove it from the list. A small script then also runs on the pages
  you visit; it only notices Alt-clicks (which keep a download in the browser) and reads nothing from the page.
  Turning the option off takes the access away again.
- Downloads from private windows are never taken over.
- It keeps its settings in the browser's storage, including the sites whose downloads you chose to leave to the
  browser. They stay in your browser.
- It doesn't load any code from the internet.

## The Haul app

Haul talks to the sites you download from, and to GitHub to check for updates (you can turn that off in Settings).
Site accounts and passwords you add are stored on your PC, encrypted for your Windows account, and are only sent
to the site they belong to.

Questions: open an issue at https://github.com/MirageOne/Haul/issues.
