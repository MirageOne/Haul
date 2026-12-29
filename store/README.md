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
> - Save a video stream (HLS or DASH) that the page is playing.
> - Optionally let Haul take over the downloads you start in the browser, except from sites or below a size you choose.
>   What Haul can't get stays in the browser.
> - Haul starts by itself when you send it something.
>
> Haul downloads in several pieces at once, resumes broken downloads, checks files against their checksums,
> unpacks archives, and understands links from GitHub, Mega, MediaFire, Google Drive, Dropbox, PixelDrain,
> pCloud and many more.
>
> **Private by design.** The extension has no access to the sites you visit unless you turn on "Send sign-in cookies
> along", for downloads that need you to be signed in. It talks only to the Haul app on your PC, through the
> browser's native messaging.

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
| `activeTab` | Lets the extension read the links on the current page, only when the user chooses "Send all links on this page" or "Send selected links", and list the video streams it has loaded when the user opens the extension's menu. |
| `scripting` | Runs the small scripts that collect those links and streams, in the current tab, after that click. With the optional site access, also registers the script that notices Alt-clicks. |
| `storage` | Remembers the settings in the extension's menu. |
| `downloads` (optional) | Asked for only when the user turns on "Take over the browser's downloads", to hand those downloads to Haul. |
| `cookies` (optional) | Asked for only when the user turns on "Send sign-in cookies along" (off by default). Reads the cookies for the address of a download being handed to Haul, so files that need a sign-in work. |
| `<all_urls>` (optional host permission) | Asked for together with `cookies`: the browser gives cookies only for sites the extension may access, and a download can come from any site. Also lets an Alt-click keep a download in the browser. |

**Host permissions:** none required; all sites, optional, as above. **Remote code:** no, all code is in the package.

**Data collection:** nothing goes to the developer or over the internet, but the optional cookies do leave the
browser, for the Haul app on the same PC. Stores can count that as handling authentication information, so check this
before each upload:

- Chrome Web Store: tick "Authentication information", say it's optional and stays on the PC, and tick the three
  certifications.
- Firefox: the manifest says `data_collection_permissions: none`. Read Mozilla's current rules on native apps first;
  if they count it, add `authenticationInfo` as optional there and ask for it with the cookies permission.

**Notes for reviewers** (Edge and Firefox ask for these):
> The extension needs the Haul desktop app (Windows), which registers itself as the native messaging host
> `app.haul.bridge`. Without it, the menu shows "Haul isn't set up for this browser yet" and a link to get Haul.
> To test: install Haul from https://github.com/MirageOne/Haul/releases/latest, start it, then right-click any
> link and choose "Download with Haul". The link appears in Haul's link grabber. The source is in the
> `browser-extension` folder of https://github.com/MirageOne/Haul; nothing is minified or generated.

## After it's listed

- Point Settings > Browser in Haul at the store pages instead of the unpacked folder.
- Upload each new version's packages after a Haul release.
