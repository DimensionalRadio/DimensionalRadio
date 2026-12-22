#Requires -Version 7
<#
.SYNOPSIS
    给插件仓库清单 plugins.json 签名，产出 plugins.json.sig。

.DESCRIPTION
    改完 plugins.json 必须重跑一次，不然客户端验签不过会拒绝整份清单。
    私钥默认放 %USERPROFILE%\.dradio-signing\plugin-signing-key.pem，不进仓库。
    第一次用加 -NewKey 生成密钥，把打印出来的公钥填进 PluginManifestSignature.cs。

.PARAMETER RepoDir
    插件仓库根目录（有 plugins.json 的那个）。

.PARAMETER KeyPath
    私钥文件路径。

.PARAMETER NewKey
    生成一对新密钥。私钥已存在时报错，不覆盖。

.EXAMPLE
    ./sign-plugins.ps1 -NewKey
    ./sign-plugins.ps1
#>
param(
    [string]$RepoDir = (Join-Path $PSScriptRoot "..\..\DimensionalRadio-Plugins"),
    [string]$KeyPath = (Join-Path $env:USERPROFILE ".dradio-signing\plugin-signing-key.pem"),
    [string]$File = "",
    [switch]$NewKey
)

$ErrorActionPreference = "Stop"

if ($File) {
    $manifestPath = (Resolve-Path $File).Path
} else {
    $RepoDir = (Resolve-Path $RepoDir).Path
    $manifestPath = Join-Path $RepoDir "plugins.json"
}
$signaturePath = "$manifestPath.sig"

if ($NewKey) {
    if (Test-Path $KeyPath) { throw "私钥已存在：$KeyPath。要换密钥先把它挪走，别直接覆盖。" }

    New-Item (Split-Path $KeyPath) -ItemType Directory -Force | Out-Null
    $fresh = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    [IO.File]::WriteAllText($KeyPath, $fresh.ExportPkcs8PrivateKeyPem())
    Write-Host "私钥已写入：$KeyPath"
    Write-Host "这个文件别提交、别丢；换了密钥只有重发主程序才能认。"
    Write-Host ""
    Write-Host "公钥（填进 PluginManifestSignature.cs 的 PublicKey）："
    Write-Host ([Convert]::ToBase64String($fresh.ExportSubjectPublicKeyInfo()))
    $fresh.Dispose()
    if (-not (Test-Path $manifestPath)) { return }
    Write-Host ""
}

if (-not (Test-Path $KeyPath)) { throw "找不到私钥：$KeyPath，先跑 -NewKey 生成" }
if (-not (Test-Path $manifestPath)) { throw "找不到清单：$manifestPath" }

$key = [System.Security.Cryptography.ECDsa]::Create()
$key.ImportFromPem([IO.File]::ReadAllText($KeyPath))

# 换行统一成 LF 再签：仓库里存的是 LF，Windows 检出来可能是 CRLF，
# 跟客户端一样按归一后的字节算，本地签的和仓库拉到的才对得上。
$text = [IO.File]::ReadAllText($manifestPath)
$bytes = [Text.Encoding]::UTF8.GetBytes($text.Replace("`r`n", "`n"))
$signature = $key.SignData(
    $bytes,
    [System.Security.Cryptography.HashAlgorithmName]::SHA256,
    [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
[IO.File]::WriteAllText($signaturePath, [Convert]::ToBase64String($signature))

# 用公钥回读验一遍，签坏了自己先知道。
$public = [System.Security.Cryptography.ECDsa]::Create()
$public.ImportParameters($key.ExportParameters($false))
$ok = $public.VerifyData($bytes, $signature, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
    [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
if (-not $ok) { throw "回读验签失败，签名没写对" }

Write-Host "已签名：$signaturePath"