#Requires -Version 5.1
<#
.SYNOPSIS
    下载 Corsair 官方 iCUE SDK 发行包，取出 x64 redist 客户端库放进 App 项目的资源目录。
#>
param(
    [string]$Version = "4.0.84",
    [string]$Url = "https://github.com/CorsairOfficial/cue-sdk/releases/download/v4.0.84/iCUESDK_4.0.84.zip",
    [string]$ZipSha256 = "eb4414cf505145f3e507dc839ad587bf7ca684d64be3d9a834f416a136736d5d",
    [string]$DllSha256 = "d72fd819b91fd1d3b0c3db2ea17a47dcfe3b38e26269aa967ecfee10d2e93884",
    [string]$Dest = (Join-Path $PSScriptRoot "..\src\DimensionalRadio.App\Assets\lighting")
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$temp = Join-Path ([IO.Path]::GetTempPath()) ("dradio-icue-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $temp | Out-Null

try {
    $zipPath = Join-Path $temp "iCUESDK_$Version.zip"
    Invoke-WebRequest $Url -OutFile $zipPath
    $actual = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $ZipSha256.ToLowerInvariant()) {
        throw "iCUE SDK 发行包哈希不匹配：期望 $ZipSha256，实际 $actual"
    }

    Expand-Archive $zipPath -DestinationPath $temp -Force
    $dll = Join-Path $temp "iCUESDK\redist\x64\iCUESDK.x64_2019.dll"
    if (-not (Test-Path $dll)) { throw "发行包里缺少 iCUESDK/redist/x64/iCUESDK.x64_2019.dll" }
    $dllHash = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($dllHash -ne $DllSha256.ToLowerInvariant()) {
        throw "iCUESDK.x64_2019.dll 哈希不匹配：期望 $DllSha256，实际 $dllHash"
    }

    New-Item -ItemType Directory -Force $Dest | Out-Null
    Copy-Item $dll (Join-Path $Dest "iCUESDK.x64_2019.dll") -Force
    Write-Host "iCUE SDK 客户端库已就位：$((Resolve-Path $Dest).Path)（$Version，SHA-256 $dllHash）"
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}