# Starts a new release of Haul. GitHub builds and publishes it (.github/workflows/release.yml), which is where
# Haul's updater looks for it.
#
#   .\tools\release.ps1 -Version 1.1.0 -Notes "What's new in this version"
#   .\tools\release.ps1 -Version 1.1.0 -NotesFile notes.md
#
# It sets the version (Directory.Build.props and the browser extension), saves the notes as
# release-notes\<version>.md, runs the tests, commits, tags v<version> and pushes. The push starts the Release
# workflow, which tests again, builds Haul-<version>-x64.exe with its .sha256, publishes the release with them
# and adds the setup. No token is needed here: pushing uses your usual git sign-in.
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [string]$Notes = "",
    [string]$NotesFile = "",
    [switch]$SkipTests,
    [string]$Repository = "MirageOne/Haul"
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$tag = "v$Version"

if (git -C $root status --porcelain) { throw "Commit or stash your changes first: the release is built from a clean tree." }
if (git -C $root tag --list $tag) { throw "Tag $tag already exists." }
if ($NotesFile) { $Notes = [IO.File]::ReadAllText((Resolve-Path $NotesFile)) }
if (-not $Notes.Trim()) { throw "Give the release notes with -Notes or -NotesFile." }

# git reports progress on stderr, which Windows PowerShell turns into errors when redirected, so judge by the exit code alone.
function Invoke-Git {
    $ErrorActionPreference = "Continue"
    git -C $root @args 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE) { throw "git $($args -join ' ') failed." }
}

# 1. Version numbers and notes
$props = Join-Path $root "Directory.Build.props"
[IO.File]::WriteAllText($props, ((Get-Content $props -Raw) -replace "<Version>[^<]+</Version>", "<Version>$Version</Version>"))
$manifest = Join-Path $root "browser-extension\manifest.json"
[IO.File]::WriteAllText($manifest, ((Get-Content $manifest -Raw) -replace '"version":\s*"[^"]+"', "`"version`": `"$Version`""))  # no BOM: browsers reject it
$notesDir = Join-Path $root "release-notes"
New-Item -ItemType Directory -Force $notesDir | Out-Null
$notesPath = Join-Path $notesDir "$Version.md"
[IO.File]::WriteAllText($notesPath, $Notes.Trim() + "`n", [Text.UTF8Encoding]::new($false))

# 2. Tests, so a broken build never gets a tag
if (-not $SkipTests) {
    dotnet test (Join-Path $root "tests\Haul.Core.Tests") -c Release --nologo
    if ($LASTEXITCODE) {
        Invoke-Git checkout -- $props $manifest
        Remove-Item $notesPath
        throw "The tests failed; nothing was committed."
    }
}

# 3. Commit, tag, push: the tag starts the Release workflow
Invoke-Git add $props $manifest $notesPath
Invoke-Git commit -m "Release $tag"
Invoke-Git push
Invoke-Git tag -a $tag -m "Haul $Version"
Invoke-Git push origin $tag

Write-Host "`nPushed $tag. GitHub now builds and publishes it:" -ForegroundColor Green
Write-Host "  https://github.com/$Repository/actions/workflows/release.yml"
Write-Host "  https://github.com/$Repository/releases/tag/$tag (when it's done, in about 10 minutes)"
