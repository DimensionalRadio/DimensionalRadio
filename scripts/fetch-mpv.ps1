#Requires -Version 7
<#
.SYNOPSIS
    从 DimensionalRadio-Mpv 的发行包里取回内置 libmpv，解到 App 项目的 mpv 目录。
#>
param(
    [string]$Repo = "DimensionalRadio/DimensionalRadio-Mpv",
    [string]$Tag = "dradio-0.42.0-2",
    [string]$Asset = "dradio-libmpv-0.42.0-lgpl-win64.zip",
    [string]$Dest = (Join-Path $PSScriptRoot "..\src\DimensionalRadio.App\mpv")
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$base = "https://github.com/$Repo/releases/download/$Tag"
$temp = Join-Path ([IO.Path]::GetTempPath()) ("dradio-mpv-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $temp | Out-Null

try {
    $zipPath = Join-Path $temp $Asset
    $sumsPath = Join-Path $temp "SHA256SUMS.txt"
    Invoke-WebRequest "$base/$Asset" -OutFile $zipPath
    Invoke-WebRequest "$base/SHA256SUMS.txt" -OutFile $sumsPath

    $line = Get-Content $sumsPath | Where-Object { $_ -match "[\s*]$([regex]::Escape($Asset))$" } | Select-Object -First 1
    if (-not $line) { throw "SHA256SUMS.txt 里没有 $Asset" }
    $expected = ($line -split '\s+')[0].ToLowerInvariant()
    $actual = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { throw "libmpv 发行包哈希不匹配：期望 $expected，实际 $actual" }

    Expand-Archive $zipPath -DestinationPath $temp -Force
    $source = Join-Path $temp "mpv"
    if (-not (Test-Path (Join-Path $source "libmpv-2.dll"))) { throw "发行包里缺少 mpv/libmpv-2.dll" }

    New-Item -ItemType Directory -Force $Dest | Out-Null
    Copy-Item (Join-Path $source "*") $Dest -Recurse -Force
    Write-Host "内置 libmpv 已就位：$((Resolve-Path $Dest).Path)（SHA-256 $actual）"
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}