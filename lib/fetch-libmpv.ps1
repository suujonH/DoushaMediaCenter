<#
.SYNOPSIS
    Downloads the pinned libmpv build next to this script (<repo>/lib).
.DESCRIPTION
    libmpv is too large for git, so it is fetched on demand. Skips the download when lib/libmpv-2.dll
    already matches the pinned hash. To upgrade, change the pin below and update both hashes.
#>
[CmdletBinding()]
param(
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

# Pinned build: https://github.com/shinchiro/mpv-winbuild-cmake/releases
$Release     = '20261210'
$Asset       = 'mpv-dev-x86_64-20261210-git-afd386480c.7z'
$ArchiveHash = '9F7CB0C52E4E1297AA5AB2E33FE59273B81646A8D93B9361042D8D4C875D3AF5'
$DllHash     = '0CDEA144D82472C0FA7B74E6184D30CBEA123D2BCAD9F4F8DEC9BDED4FCCB62A'

$libDir = $PSScriptRoot
$dll    = Join-Path $libDir 'libmpv-2.dll'

if (-not $Force -and (Test-Path $dll) -and (Get-FileHash $dll -Algorithm SHA256).Hash -eq $DllHash) {
    Write-Host "libmpv is up to date: $((Resolve-Path $dll).Path)"
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) "libmpv-$Release-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $archive = Join-Path $work $Asset
    $url = "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/$Release/$Asset"
    Write-Host "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $archive

    $actual = (Get-FileHash $archive -Algorithm SHA256).Hash
    if ($actual -ne $ArchiveHash) {
        throw "Archive hash mismatch. Expected $ArchiveHash, got $actual."
    }

    # bsdtar (bundled with Windows 10+) reads .7z; fall back to 7z where tar can't (e.g. GNU tar on Linux).
    $extract = Join-Path $work 'x'
    New-Item -ItemType Directory -Path $extract | Out-Null
    if (Get-Command 7z -ErrorAction SilentlyContinue) {
        7z e $archive "-o$extract" libmpv-2.dll -y | Out-Null
    } else {
        tar -xf $archive -C $extract libmpv-2.dll
    }
    if ($LASTEXITCODE -ne 0) { throw "Extraction failed with exit code $LASTEXITCODE." }

    $extracted = Join-Path $extract 'libmpv-2.dll'
    $actual = (Get-FileHash $extracted -Algorithm SHA256).Hash
    if ($actual -ne $DllHash) {
        throw "libmpv-2.dll hash mismatch. Expected $DllHash, got $actual."
    }

    New-Item -ItemType Directory -Path $libDir -Force | Out-Null
    Move-Item $extracted $dll -Force
    Write-Host "libmpv ready: $((Resolve-Path $dll).Path)"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
