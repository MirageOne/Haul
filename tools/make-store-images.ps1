# Draws the browser extension's store images into store\images from the pages in store\images\source, with
# Edge in headless mode (on a profile of its own in artifacts, so it doesn't touch your Edge).
#   powershell -ExecutionPolicy Bypass -File tools\make-store-images.ps1
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$source = Join-Path $root "store\images\source"
$images = Join-Path $root "store\images"
$work = Join-Path $root "artifacts\store"
New-Item -ItemType Directory -Force $work | Out-Null

$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw "Microsoft Edge wasn't found." }

# The real popup, with the browser's APIs replaced by ones that answer like a running Haul.
$extension = (Join-Path $root "browser-extension").Replace('\', '/')
$stub = @"
<base href="file:///$extension/">
<script>
Object.defineProperty(globalThis, "chrome", { configurable: true, value: {
  runtime: { sendNativeMessage: async () => ({ ok: true, running: true, enabled: true, version: "1.0.7" }),
             sendMessage: async () => ({ ok: true, count: 51 }) },
  storage: { local: { get: async () => ({ startNow: false, takeOver: false }), set: async () => {} }, session: { set: async () => {} } },
  scripting: { executeScript: async () => [] },
  permissions: { contains: async () => false },
  tabs: { query: async () => [{ id: 1, url: "https://example.com/" }] },
} });
addEventListener("load", () => setTimeout(() => document.getElementById("sendPage").click(), 200));
</script>
"@
$popup = [IO.File]::ReadAllText((Join-Path $root "browser-extension\popup.html")) -replace '<head>', "<head>`n$stub"
[IO.File]::WriteAllText((Join-Path $work "popup-preview.html"), $popup)

$shots = @(
    @{ Page = "logo.html"; Out = "logo-300.png"; Size = "300,300"; Transparent = $true },
    @{ Page = "tile.html"; Out = "promo-tile-440x280.png"; Size = "440,280" },
    @{ Page = "screenshot-menu.html"; Out = "screenshot-1-right-click-1280x800.png"; Size = "1280,800" },
    @{ Page = "screenshot-popup.html"; Out = "screenshot-2-send-page-1280x800.png"; Size = "1280,800" }
)
foreach ($shot in $shots) {
    $out = Join-Path $images $shot.Out
    $url = "file:///" + (Join-Path $source $shot.Page).Replace('\', '/')
    $edgeArgs = @("--headless=new", "--disable-gpu", "--hide-scrollbars", "--no-first-run", "--allow-file-access-from-files", "--blink-settings=preferredColorScheme=1",
        "--user-data-dir=$work\edge-profile", "--window-size=$($shot.Size)", "--virtual-time-budget=3000",
        "--screenshot=$out")
    if ($shot.Transparent) { $edgeArgs += "--default-background-color=00000000" }
    Start-Process -FilePath $edge -ArgumentList ($edgeArgs + $url) -Wait -WindowStyle Hidden
    Write-Host "$out"
}
