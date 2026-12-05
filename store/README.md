# Publishing the browser extension

The Haul extension goes to three stores. Once it's listed, people install it like any other extension, with no
developer mode, and Firefox keeps it after a restart.

| Store | Package | Account | Cost |
|---|---|---|---|
| Edge Add-ons | `haul-extension-<version>-chromium.zip` | [Partner Center](https://partner.microsoft.com/dashboard/microsoftedge/overview) | Free |
| Chrome Web Store (also Brave, Vivaldi, Opera) | the same zip | [Developer Dashboard](https://chrome.google.com/webstore/devconsole) | One-time $5 |
| Firefox Add-ons | `haul-extension-<version>-firefox.zip` | [Developer Hub](https://addons.mozilla.org/developers/) | Free |

## 1. Build the packages

```
dotnet run tools\package-extension.cs
```

They go to `artifacts\store`. Each upload needs a higher `version` in `browser-extension\manifest.json` than the
last one (the release script sets it to Haul's version).

## 2. Upload, then tell Haul the store IDs

Edge and Chrome give the extension a new ID when it's first uploaded (shown on its page in the dashboard, 32
letters a–p). Haul only answers extensions it knows, so add both IDs to `NativeHost.StoreExtensionIds` in
`src/Haul.Core/Browser/NativeMessaging.cs` and release Haul. Firefox keeps the ID in the manifest
(`haul-extension@haul.app`), so nothing changes for it.

Until that Haul release is out, the store copy says "This version of Haul doesn't know this copy of the extension."

## 3. Store listing

Use the text and images below. Images are in `store/images`; `store/images/source` has the pages they were drawn
from (`tools\make-store-images.ps1` redraws them).

**Name:** Haul

**Summary** (132 characters at most):
> Send links and downloads to Haul, the download manager for Windows.

**Description:**
> Haul is a free, open-source download manager for Windows. This extension sends links from your browser to it.
>
> **You need the Haul app.** Get it free from https://github.com/MirageOne/Haul/releases/latest and start it once.
> The extension works with Haul 1.0.8 or later, on Windows.
>
> - Right-click a link, image or video and choose "Download with Haul".
> - Send all the links on a page, or just the links in selected text, to Haul's link grabber.
> - Optionally let Haul take over the downloads you start in the browser.
> - Haul starts by itself when you send it something.
>
> Haul downloads in several pieces at once, resumes broken downloads, checks files against their checksums,
> unpacks archives, and understands links from GitHub, Mega, MediaFire, Google Drive, Dropbox, PixelDrain,
> pCloud and many more.
>
> **Private by design.** The extension can't read the sites you visit. It talks only to the Haul app on your PC,
> through the browser's native messaging, and collects no data.

**Category:** Productivity (Firefox: Download Management)

**Search terms (Edge):** download manager, downloader, download accelerator, link grabber, Haul

**Support / homepage:** https://github.com/MirageOne/Haul

**Privacy policy:** https://github.com/MirageOne/Haul/blob/main/PRIVACY.md

## 4. Privacy and permission answers

**Single purpose (Chrome):** Sends links and downloads from the browser to the Haul download manager app on the
user's PC.

**Why each permission is needed:**

| Permission | Reason |
|---|---|
| `nativeMessaging` | The only way the extension talks to the Haul app on the same PC. Nothing goes over the network. |
| `contextMenus` | Adds "Download with Haul" and "Send … to Haul" to the right-click menu. |
| `activeTab` | Lets the extension read the links on the current page, only when the user chooses "Send all links on this page" or "Send selected links". |
| `scripting` | Runs the small script that collects those links, in the current tab, after that click. |
| `storage` | Remembers the two settings in the extension's menu. |
| `downloads` (optional) | Asked for only when the user turns on "Take over the browser's downloads", to hand those downloads to Haul. |

**Host permissions:** none. **Remote code:** no, all code is in the package.

**Data collection:** none. In the Chrome Web Store, leave every data type unchecked and tick the three
certifications. In Firefox, the manifest already says it collects nothing (`data_collection_permissions: none`).

**Notes for reviewers** (Edge and Firefox ask for these):
> The extension needs the Haul desktop app (Windows), which registers itself as the native messaging host
> `app.haul.bridge`. Without it, the menu shows "Haul isn't set up for this browser yet" and a link to get Haul.
> To test: install Haul from https://github.com/MirageOne/Haul/releases/latest, start it, then right-click any
> link and choose "Download with Haul". The link appears in Haul's link grabber. The source is in the
> `browser-extension` folder of https://github.com/MirageOne/Haul; nothing is minified or generated.

## After it's listed

- Point Settings > Browser in Haul at the store pages instead of the unpacked folder.
- Upload each new version's packages after a Haul release.
