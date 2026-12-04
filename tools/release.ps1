# Publishes a new version of Haul as a GitHub release, which is where Haul's updater looks for it.
#
#   $env:GITHUB_TOKEN = "<a token that can write to the repository's contents>"
#   .\tools\release.ps1 -Version 1.1.0 -Notes "What's new in this version"
#   .\tools\release.ps1 -Version 1.1.0 -NotesFile notes.md -Arm64
#
# It sets the version (Directory.Build.props and the browser extension), runs the tests and builds
# artifacts\Haul-<version>-<arch>.exe with a .sha256 file next to it, commits, tags v<version>, pushes, and
# creates the release with those files attached. The updater only installs a file whose SHA-256 matches.
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [string]$Notes = "",
    [string]$NotesFile = "",
    [switch]$Arm64,
    [string]$Repository = "MirageOne/Haul"
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$tag = "v$Version"

# The token: this session's GITHUB_TOKEN, or one saved for your Windows account.
$token = $env:GITHUB_TOKEN
if (-not $token) { $token = [Environment]::GetEnvironmentVariable("GITHUB_TOKEN", "User") }
if (-not $token) { throw "Set GITHUB_TOKEN to a GitHub token that can create releases first." }
if (git -C $root status --porcelain) { throw "Commit or stash your changes first: the release is built from a clean tree." }
if (git -C $root tag --list $tag) { throw "Tag $tag already exists." }
if ($NotesFile) { $Notes = [IO.File]::ReadAllText((Resolve-Path $NotesFile)) }  # a plain string: Get-Content's extras end up in the JSON

# 1. Version numbers
$props = Join-Path $root "Directory.Build.props"
[IO.File]::WriteAllText($props, ((Get-Content $props -Raw) -replace "<Version>[^<]+</Version>", "<Version>$Version</Version>"))
$manifest = Join-Path $root "browser-extension\manifest.json"
[IO.File]::WriteAllText($manifest, ((Get-Content $manifest -Raw) -replace '"version":\s*"[^"]+"', "`"version`": `"$Version`""))  # no BOM: browsers reject it

# 2. Build (with tests) and checksums
$files = @()
foreach ($arch in @("x64") + $(if ($Arm64) { @("arm64") } else { @() })) {
    & (Join-Path $root "publish.ps1") -Arch $arch -SkipTests:($arch -ne "x64")
    if ($LASTEXITCODE) { throw "Publishing $arch failed." }
    $exe = Join-Path $root "artifacts\Haul-$Version-$arch.exe"
    $hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content "$exe.sha256" "$hash  $(Split-Path $exe -Leaf)" -NoNewline -Encoding ascii
    $files += $exe, "$exe.sha256"
}

# 3. Commit, tag, push
# git reports progress on stderr, which Windows PowerShell turns into errors when redirected, so judge by the exit code alone.
function Invoke-Git {
    $ErrorActionPreference = "Continue"
    git -C $root @args 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE) { throw "git $($args -join ' ') failed." }
}
if (git -C $root status --porcelain) {
    Invoke-Git add $props $manifest
    Invoke-Git commit -m "Release $tag"
    Invoke-Git push
}
Invoke-Git tag -a $tag -m "Haul $Version"
Invoke-Git push origin $tag

# 4. The release, with its files
$headers = @{ Authorization = "Bearer $token"; Accept = "application/vnd.github+json"; "X-GitHub-Api-Version" = "2022-11-28" }
# Made as a draft and published once its files are up: publishing starts the setup workflow (which needs the exe),
# and the updater never sees a release whose files are still uploading.
$body = @{ tag_name = $tag; name = "Haul $Version"; body = $Notes; draft = $true; prerelease = $false } | ConvertTo-Json
$release = Invoke-RestMethod -Method Post -Uri "https://api.github.com/repos/$Repository/releases" -Headers $headers -Body ([Text.Encoding]::UTF8.GetBytes($body)) -ContentType "application/json; charset=utf-8"
foreach ($file in $files) {
    $name = [Uri]::EscapeDataString((Split-Path $file -Leaf))
    $upload = $release.upload_url -replace '\{.*\}$', "?name=$name"
    Invoke-RestMethod -Method Post -Uri $upload -Headers $headers -InFile $file -ContentType "application/octet-stream" | Out-Null
    Write-Host "Uploaded $(Split-Path $file -Leaf)"
}
$published = Invoke-RestMethod -Method Patch -Uri $release.url -Headers $headers -Body '{"draft":false}' -ContentType "application/json"
Write-Host "`nReleased: $($published.html_url)" -ForegroundColor Green
Write-Host "GitHub Actions now adds the setup to it (Actions > Installer)."
