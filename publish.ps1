# Builds Haul for distribution: one portable Haul.exe with the .NET runtime and Windows App SDK inside.
#
#   .\publish.ps1               # x64
#   .\publish.ps1 -Arch arm64   # Windows on ARM
#   .\publish.ps1 -SkipTests
#
# Output: artifacts\Haul-<version>-<arch>.exe
param(
    [ValidateSet("x64", "arm64")]
    [string]$Arch = "x64",

    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$artifacts = Join-Path $root "artifacts"
$staging = Join-Path $artifacts "publish-$Arch"
$version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

function Invoke-Step([string]$Title, [scriptblock]$Command) {
    Write-Host "`n==> $Title" -ForegroundColor Cyan
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$Title failed (exit code $LASTEXITCODE)." }
}

New-Item -ItemType Directory -Force $artifacts | Out-Null

if (-not $SkipTests) {
    Invoke-Step "Running tests" { dotnet test "$root\tests\Haul.Core.Tests" -c Release --nologo }
}

Invoke-Step "Publishing Haul ($Arch)" {
    dotnet publish "$root\src\Haul.App\Haul.App.csproj" -c Release -r "win-$Arch" -p:Platform=$Arch `
        -p:PublishSingleFile=true -o $staging --nologo
}

$out = Join-Path $artifacts "Haul-$version-$Arch.exe"
Copy-Item (Join-Path $staging "Haul.exe") $out -Force
Write-Host "`nDone: $out ($([math]::Round((Get-Item $out).Length / 1MB, 1)) MB)" -ForegroundColor Green
