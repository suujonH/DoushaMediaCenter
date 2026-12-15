<#
.SYNOPSIS
    Downloads the pinned MetaTube server next to this script (<repo>/lib).
.DESCRIPTION
    The server is too large for git, so it is fetched on demand; the app starts it by itself. Skips the download when
    lib/metatube-server.exe already matches the pinned hash. To upgrade, change the pin below and update both hashes.
#>
[CmdletBinding()]
param(
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

# Pinned build: https://github.com/metatube-community/metatube-sdk-go/releases (Apache-2.0)
$Release     = 'v1.4.1'
$Asset       = 'metatube-server-windows-amd64.zip'
$ArchiveHash = '50D6B8BBE12718C1C3E53FA4817810AD89623E5FB3F812EB0FA28D340DD6FDC4'
$ExeHash     = 'CA703C2E0B010557707ABAC32C6B07C8D3A93F05A10D19FDB0D965E54A996C29'

$exe = Join-Path $PSScriptRoot 'metatube-server.exe'
if (-not $Force -and (Test-Path $exe) -and (Get-FileHash $exe -Algorithm SHA256).Hash -eq $ExeHash) {
    Write-Host "MetaTube is up to date: $exe"
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) "metatube-$Release-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $archive = Join-Path $work $Asset
    $url = "https://github.com/metatube-community/metatube-sdk-go/releases/download/$Release/$Asset"
    Write-Host "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $archive

    $actual = (Get-FileHash $archive -Algorithm SHA256).Hash
    if ($actual -ne $ArchiveHash) {
        throw "Archive hash mismatch. Expected $ArchiveHash, got $actual."
    }

    Expand-Archive $archive (Join-Path $work 'x')
    $extracted = Join-Path $work 'x/metatube-server-windows-amd64.exe'
    $actual = (Get-FileHash $extracted -Algorithm SHA256).Hash
    if ($actual -ne $ExeHash) {
        throw "metatube-server.exe hash mismatch. Expected $ExeHash, got $actual."
    }

    Move-Item $extracted $exe -Force
    Write-Host "MetaTube ready: $exe"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
