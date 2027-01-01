# Haul

A fast, resumable download manager for Windows 11, built from scratch with WinUI 3 and .NET 10. It is inspired by
JDownloader's workflow (link grabber → queue → post-processing) and reimagined as a native, modern Windows app.

## Features

- **Multi-connection downloads.** Large files are split across up to 32 parallel connections. When a connection
  finishes early it takes over half of the biggest remaining piece, so every connection stays busy until the end.
- **Adapts to the server.** If a server limits connections (HTTP 429 / 503), Haul drops the extra connections and
  carries on with the ones that work. Servers without range support fall back to a single stream.
- **Resume anything resumable.** Progress is saved to `%LOCALAPPDATA%\MirageOne\Haul\downloads.json`. Pausing, closing the app
  or losing the network keeps every byte already received. Unfinished data lives in `<file>.haulpart`. If the file
  was replaced on the server in the meantime (going by its size, date and ETag), Haul gets the new one from the start
  instead of joining two versions.
- **Link grabber.** Paste any text (a list, HTML, a chat message), press Ctrl+V anywhere, drop links onto the window,
  or just copy links while clipboard monitoring is on. Each link is checked first: its real file name, size, and
  whether it can resume. Related files (`Movie.part1.rar`, `Movie.part2.rar`) are grouped into packages.
- **Numbered series.** A range in a pasted link stands for all of its links: `https://site/img_[001-200].jpg` is 200 of
  them (leading zeros, letters like `[a-f]`, and several ranges in one link work). Haul shows what it found and asks
  before adding them.
- **Look inside a ZIP first.** "Look inside" on a ZIP in the link grabber, or on one that hasn't finished downloading,
  lists its folders and files with a search box. Haul fetches only the ZIP's table of contents for that.
- **Folders by type.** Turn on "Sort files into folders by type" in Settings and new downloads go to Videos, Music,
  Pictures, Documents, Programs or Archives inside the download folder.
- **New address for an expired link.** Right-click > New address…, paste a fresh link to the same file, and the
  download carries on from what it has. Haul checks the size and version first and refuses a different file.
- **Browser integration.** The Haul extension for Edge, Chrome and Firefox (in `browser-extension/`, and built into
  Haul: Settings > Browser > Install the extension) adds "Download with Haul" to the right-click menu of links, images,
  video and audio, "Send selected links" and "Send all links on this page", saves a video stream the page is playing,
  and can take over the browser's own downloads: Haul checks that it gets the same file, and otherwise the browser
  carries on with it. Sites you choose, files under a size you choose, and the next download when you ask for it stay
  in the browser. For files behind a sign-in, the extension can send the browser's cookies for that download along
  (off by default). It talks to Haul through the browsers' native messaging: Haul tells Edge, Chrome, Brave and Firefox where
  it is (for your Windows account only, on every start), and the browser lets only the Haul extension start it. There's
  no pairing and no open port, and sending links starts Haul if it isn't running. Taking over downloads asks for the
  downloads permission only when you turn it on, and sending cookies for access to all sites and their cookies; without
  that, the extension has no access to websites' data. Haul keeps those cookies encrypted for your Windows account, with
  the download. Click'n'Load
  buttons on download sites work too when turned on in Settings (`/flash/add` and encrypted `/flash/addcrypted2`, on
  `127.0.0.1:9666`, reachable only from this PC); their links always wait in the link grabber for you to look at.
- **Link lists and a watched folder.** Open a `.txt`, `.url`, `.html`, `.crawljob` or `.meta4` file with Haul (or drop it on the
  window) and its links go to the link grabber. Choose a folder in Settings and Haul picks up every list saved there,
  then moves it to the folder's `Added` subfolder. A `.crawljob` can set the package, archive password, save folder and
  whether to start right away (`text=…`, `packageName=…`, `extractPasswords=[…]`, `downloadFolder=…`, `autoStart=TRUE`,
  several jobs separated by blank lines, or the same as JSON); Settings can also start every watched list right away.
- **Duplicate detection.** The link grabber flags links Haul already has, and unticks them: the same link (also over
  http/https or after a redirect) already in your list or downloaded, the same file name and size from another site,
  a file of that name and size already in the folder it would be saved to, or something in your download history.
  Tick one to download it anyway, or remove them all from the ⋯ menu.
- **Mirrors.** Links to the same file on different sites (same name and size) become one download, with the others as
  mirrors; add more later with right-click > Add mirror. When a link fails for good, or keeps failing after its
  retries, Haul moves on to the next mirror and carries on from where it stopped if that site has the same file
  (otherwise it starts that file over). It fails only once every source was tried.
- **Plugins.** Links are run through plugins before they're checked: a GitHub release becomes its files (verified
  against GitHub's SHA-256), a GitHub file view becomes the raw file, a repository becomes a ZIP of its code, Dropbox and
  Google Drive share links download the file, a server's "Index of" folder becomes its files, and any other web page
  becomes the files it links to. Each plugin can be turned off on the Plugins page.
- **MEGA.** File and folder links (a folder keeps its subfolders). Haul decrypts each file as it downloads, over
  several connections and resumably, with the key in the link (which never leaves your PC), then checks it against
  MEGA's own checksum. MEGA's free transfer quota still applies; Haul says so when it's used up.
- **OneDrive and SharePoint.** OneDrive share links (`1drv.ms`, `onedrive.live.com`; a folder becomes its files, in
  their subfolders, checked against OneDrive's checksums) and SharePoint / OneDrive for work or school links shared
  with "Anyone with the link". Personal links are read the way OneDrive's own page reads them for a visitor who isn't
  signed in, through a service Microsoft doesn't document, so a change on Microsoft's side can break them until Haul
  is updated.
- **MediaFire.** File and folder links (a folder keeps its subfolders), checked against MediaFire's checksums. If
  MediaFire asks to check you're not a robot, Haul says so rather than getting around it.
- **PixelDrain.** File and list links, checked against PixelDrain's SHA-256. When PixelDrain asks for a captcha or
  you've hit its free limit, Haul says so instead of downloading.
- **pCloud and Yandex Disk.** Public file and folder links (a folder keeps its subfolders). No account needed;
  Yandex's checksums are checked. Their download addresses expire, so Haul asks for a fresh one each time.
- **GoFile.** Folder links, checked against GoFile's MD5. GoFile opens its API to premium accounts only, so add
  your GoFile API token as an account for gofile.io in Plugins.
- **Datanodes, and any site that wants a person on the page.** Haul's browser window opens the page (Open in
  Haul's browser, on a link the grabber couldn't check or a failed download). Wait out the countdown, pass the
  robot check yourself and press the site's Download button: Haul takes the download over with that window's
  cookies for the site, so it gets Haul's speed and resume. If the site only gives the file to the window, the
  window downloads it itself, into your download folder. The window has its own profile, apart from your browsers.
- **GitLab, Codeberg/Gitea/Forgejo and Bitbucket.** Like GitHub: a release page becomes its files (the latest
  release, or the tag's), a file view becomes the raw file, and a repository becomes a ZIP of its code (on GitLab a
  folder link too). Covers gitlab.com and public GitLab sites (GNOME, freedesktop.org, KDE, Debian, Arch, VideoLAN…),
  Codeberg, gitea.com and other known Forgejo sites, and a Bitbucket repository's Downloads page.
- **SourceForge.** A project's page becomes its latest download (the Windows one when the project has one), a folder
  becomes its files with their subfolders (the newest 100, which is all SourceForge's file list gives), and a file
  link its download; each is checked against SourceForge's SHA-256 or MD5, and comes from a nearby mirror.
- **Hugging Face.** A model, dataset or Space, or a folder in one, becomes its files in their folders (large files
  checked against their SHA-256); a file view becomes the file. For a gated or private one, accept its terms on the
  site and add a Hugging Face access token for `huggingface.co` in Accounts.
- **Internet Archive.** An archive.org item becomes its original files (not the copies the Archive makes from them),
  in their folders; a folder or file link gets just that. Each is checked against the Archive's SHA-1. Files the
  Archive only lends are left out, with a note saying so.
- **Video sites, through yt-dlp.** YouTube, Vimeo, Twitch, SoundCloud, TikTok, Bandcamp and other video sites: a
  video becomes a download, a playlist or channel its videos, in the quality chosen in Settings (the best up to
  4K…480p, or sound only). The downloads run through [yt-dlp](https://github.com/yt-dlp/yt-dlp) with the usual
  progress, pause and resume. Settings > Video sites gets yt-dlp (and FFmpeg, which joins the separate video and
  sound streams sites send for the best qualities) from their GitHub releases, checks them against their published
  checksums, and keeps yt-dlp up to date; a yt-dlp or FFmpeg on the PATH is used too. When a site asks for a sign-in
  to prove you're not a bot, Haul says so rather than getting around it.
- **Video streams on other pages.** HLS (`.m3u8`) and DASH (`.mpd`) streams named in a web page, or pasted as links,
  are saved as MP4 through yt-dlp and FFmpeg. Copy-protected streams aren't supported.
- **Convert videos and songs.** Right-click any finished video or song > Convert, with FFmpeg: an MP4 that plays
  everywhere (H.264 and AAC, copying the streams that already fit and re-encoding only the rest), a smaller 720p MP4,
  or just the sound as MP3 or M4A. The copy goes beside the original, one conversion at a time, with progress in the
  list. Optionally, video-site downloads that come as VP9 or AV1 are converted to MP4 by themselves when they finish.
- **Metalink.** A link to a `.meta4` or `.metalink` file (or the file itself, opened or dropped) becomes the files it
  lists, each with all its mirrors, best first, and checked against its checksum once downloaded.
- **Accounts.** Add a token or user name and password for a site (e.g. a GitHub token for private repos and higher
  limits). Secrets are encrypted with Windows DPAPI, sent only over HTTPS, and never follow a redirect to another site.
- **Reliable connecting.** When a site has several addresses and some are unreachable from your network, Haul tries the
  next one after 250 ms instead of waiting out a dead one (Happy Eyeballs, RFC 8305).
- **Packages.** Downloads that belong together show as one package with combined progress, speed and status, and
  fold away with a click. Rename a package, move downloads into another package (or a new one) to merge or split them,
  pause, resume or extract a whole package at once, or move it to another folder: finished files and their extracted
  output move along, and running downloads carry on from the new place.
- **History.** Every finished download is listed on the History page, newest first, and stays there after you
  remove it from the downloads list: search it, open the file or its folder, copy the link, download it again (through
  the link grabber), or remove entries. Links to something in the history count as duplicates ("Downloaded before").
  Kept in `%LOCALAPPDATA%\MirageOne\Haul\history.json` (up to 20,000 entries); can be turned off in Settings.
- **Queue.** Choose how many downloads run at once. Downloads can be paused, resumed, moved to the front of the
  queue, retried automatically with backoff, or searched and filtered.
- **Speed limit** shared by every download, switchable from the toolbar.
- **Per-download settings.** Right-click > Download settings… gives downloads (or a whole package) their own
  connection count, speed limit and whether to extract when finished, on top of the overall settings. A running
  download picks up a new connection count by restarting, keeping what it already has; a speed limit changes at once.
- **Schedule.** Rules like "every day at 01:00, start downloads" and "at 07:00, pause downloads", or "weekdays at 08:00,
  limit speed to 500 KB/s", set up in Settings. A pause puts the queue on hold: downloads wait their turn and carry on
  by themselves at the next start, while ones you paused yourself stay paused. Haul works out where the schedule
  stands when it starts, a banner shows when downloads continue, and "Start now" overrides a hold until the next pause.
- **Keeps the PC awake** while downloads run, are about to be retried, or are being extracted (a Windows power
  request; the screen can still turn off). Can be turned off in Settings.
- **When downloads finish**, Haul can close itself, sleep, hibernate or shut down the PC (from the ⋯ menu or the tray
  icon; sleep and hibernate only where the PC supports them). A one-minute countdown lets you cancel, new downloads
  push it back, and the choice applies once, so it never surprises you on a later day.
- **Extraction.** ZIP, RAR (versions 2 to 5), 7z, TAR and TAR.GZ, including multi-part sets (`.part1.rar`, `.rar` +
  `.r00`, `.7z.001`, `.zip` + `.z01`) and encrypted archives (ZipCrypto, AES, RAR with encrypted names). A set is
  extracted once all of its parts have downloaded. Encrypted archives are tried with your saved passwords, the last one
  that worked first; if none fits, Haul asks for one, and remembers it (encrypted for your Windows account) once it works.
  A password given next to the links ("Password: abc", "pw: abc", also in copied HTML) is picked up with them, or set
  one for a package in the link grabber's ⋯ menu (or with right-click > Archive password later), so Haul never has to
  stop and ask.
  One file or folder lands directly in the download folder instead of in an extra folder; an archive that only wraps
  another one (a `.tar` inside a `.gz`) is unpacked all the way. Entry names can't write outside the output folder, and
  links inside archives are skipped. Right-click > Stop extracting ends an extraction and deletes what it had written;
  the archive stays, and Extract starts it again.
- **Checksum files.** When a `.sfv`, `.md5`, `.sha1`, `.sha256`, `.sha512` or `SHA256SUMS`-style file comes with your
  downloads, every file it lists is checked after it finishes (or right away, if the checksum file arrives last), and
  before it's extracted. A file that doesn't match shows as Damaged, isn't extracted, and gets a notification;
  right-click it and choose Download again. Checksums a site publishes (like GitHub's) are checked the same way, and
  "Check file" checks again later. Can be turned off in Settings.
- **Remote control.** Turn it on in Settings and open the address it shows on your phone (same Wi-Fi) to paste links,
  which are checked and started, and to see, pause, resume or remove downloads, start or pause everything, and set the
  speed limit. Every request needs the access key (or open the link "Copy link" makes, which carries it); five wrong
  keys shut a device out for ten minutes. Only this PC and devices on your home network can connect, never the internet;
  it can also be limited to this PC. There's a JSON API at `/api/` (`GET state`, `POST links`, `POST start-all`,
  `POST pause-all`, `POST speed-limit`, `POST downloads/{id}/start|pause|remove`, with `Authorization: Bearer <key>`).
  It's plain HTTP, so use it on networks you trust.
- **Event scripts.** Run a program or script of your own (`.exe`, `.bat`, `.cmd`, `.ps1`) when a download finishes
  or fails, an archive is extracted, a whole package is done (downloaded, checked and extracted), or everything is.
  Its arguments can use `{file}`, `{name}`, `{folder}`, `{url}`, `{package}`, `{size}`, `{extracted}`, `{error}` and
  `{count}`, also passed as `HAUL_FILE`-style environment variables. Arguments are split before the values go in, so a
  file name can't add arguments or commands. Set up in Settings with a "Try it" button; each run is logged in
  `%LOCALAPPDATA%\MirageOne\Haul\scripts.log`, and a script that can't start gets a notification.
- **Updates itself.** Haul looks for a new release on GitHub shortly after it starts and then daily (can be turned off
  in Settings, where "Check now" is too). A banner offers it with "What's new", "Skip this version" and "Update now":
  Haul downloads the build for your PC, checks it against the SHA-256 GitHub publishes for it, puts it in place of
  `Haul.exe` and restarts into it; downloads carry on where they were. (Only the published single-file `Haul.exe`
  updates itself; a development build just says a new version is out.)
- **Runs in the notification area.** Closing the window keeps downloads going; the tray icon shows live speed in its tooltip,
  reopens Haul on click, and its menu offers paste links, start / pause all, a speed limit and Exit.
- **Windows 11 native.** Mica, Fluent controls, light and dark themes, toast notifications with Open / Show in
  folder buttons, adaptive layout for narrow or portrait screens, and a single running instance
  (`Haul.exe <links>` hands the links to the open window).
- **Safe by default.** Never overwrites an existing file (it becomes `name (2).ext`), cleans up file names that
  Windows can't use, and sends deleted downloads to the Recycle Bin. Downloads, and what's extracted from them, carry
  Windows' "from the internet" mark like a browser's do, so SmartScreen and Office's Protected View look after them.

## Install

Download Haul from the [latest release](https://github.com/MirageOne/Haul/releases/latest):

- `Haul-<version>-x64-Setup.exe` installs it for you alone (no admin prompt) into `%LOCALAPPDATA%\Programs\Haul`,
  with a Start menu shortcut, and it can be uninstalled from Settings > Apps.
- `Haul-<version>-x64.exe` is the same program as one portable file: put it anywhere and run it.

Either way Haul updates itself, and your settings and download list stay in `%LOCALAPPDATA%\MirageOne\Haul` (uninstalling
leaves them). Up to 1.0.9 that was `%LOCALAPPDATA%\Haul`; Haul moves its files over on its first start. Windows SmartScreen may warn the first time, because the files aren't code-signed.

Haul isn't in winget. The `Dunebits.Haul` package there is a different company's app with the same name. Up to 1.0.9,
`winget upgrade --all` could install it as an "update" to this one; `winget pin add --id Dunebits.Haul --blocking`
stops that.

## Build and run

Requires the .NET 10 SDK on Windows 11.

```powershell
dotnet build src\Haul.App
.\src\Haul.App\bin\Debug\net10.0-windows10.0.26100.0\win-x64\Haul.exe
```

Run the tests:

```powershell
dotnet test tests\Haul.Core.Tests
```

Make a portable single-file `Haul.exe` (in `artifacts\`):

```powershell
.\publish.ps1
```

Release a new version, which installed copies of Haul then offer to update to. The script sets the version, saves
the notes in `release-notes\`, runs the tests, commits, tags `v<version>` and pushes; GitHub Actions then builds the
exe and its `.sha256`, publishes the release with them and adds the setup. No token is needed, only your usual git
sign-in:

```powershell
.\tools\release.ps1 -Version 1.1.0 -NotesFile notes.md
```

## Layout

| Path | What's there |
| --- | --- |
| `src/Haul.Core` | UI-free engine: `SegmentedDownloader`, `DownloadManager` (queue, retries, persistence, extraction), `FastConnect`, `LinkExtractor`, `LinkProbe`, `Links/` (`LinkFiles`, `Metalink`), `Archives/` (`ArchiveExtractor`, `ArchiveNames`, `PasswordStore`), `Checksums/` (`ChecksumFile`, `FileHash`), `Plugins/` (`ILinkPlugin`, `IPagePlugin`, built-ins incl. `MetalinkPlugin`, `HuggingFacePlugin`, `InternetArchivePlugin`, `Mega/`, `OneDrive/`, `MediaFire/`, `FileHosts/` for PixelDrain, GoFile, pCloud, Yandex Disk and Datanodes, `CodeHosts/` for GitLab, Gitea, Bitbucket and SourceForge), `Downloads/DownloadSource` (sites whose addresses expire or whose files need decoding), `Downloads/DownloadRunner` (downloads a helper program runs), `Downloads/BrowserSession` (downloads handed over from the browser window), `Browser/` (`NativeHost`, `BridgePipe`, `NativeHostRegistration`, `BrowserExtension`, Click'n'Load), `Video/` (yt-dlp: `VideoTools`, `VideoPlugin`, `YtDlpRunner`; FFmpeg: `Converter`), `Accounts/`, `Remote/` (`MiniHttpServer`, `RemoteControl`, the phone page), `Scripts/` (`ScriptRunner`), `Updates/` (`Updater`), settings |
| `src/Haul.App` | WinUI 3 app: Downloads, Link grabber and Settings pages, view models, clipboard and notification services |
| `tests/Haul.Core.Tests` | Engine tests against an in-memory HTTP server that can drop connections, refuse ranges and limit connections |
| `browser-extension` | The Edge / Chrome / Firefox extension (Manifest V3), embedded into Haul at build time |
| `tools/release.ps1` | Starts a release: sets the version and notes, tags and pushes |
| `.github/workflows/release.yml` | Builds and publishes each tagged version as a GitHub release (what the updater installs) |
| `release-notes/` | Each version's release notes |
| `installer/Haul.iss` | The Inno Setup script for the setup |
| `.github/workflows/installer.yml` | Builds the setup from a release's exe and attaches it to the release |
| `tools/make-icon.ps1` | Regenerates the app and extension icons |

## Not yet included

Things JDownloader has that Haul doesn't yet: loading third-party plugin DLLs, and its extension isn't in the browsers'
stores yet (load it unpacked; in Firefox only until it closes). By design Haul does not solve captchas (you do, in its browser window), get around a site's waiting times or download limits,
or download copy-protected video.
