<#
.SYNOPSIS
  把便携版 Sunshine 装到 <程序目录>\Sunshine（优先用本地 zip，不联网也能装）。

.DESCRIPTION
  三种用法，按顺序自动判断：

  1. 已经把 zip 放好：把 Sunshine-Windows-AMD64-lite.zip 丢进 <程序目录>\Sunshine\，
     直接运行本脚本 —— 不会联网，解压即用；
  2. 已经解压好：<程序目录>\Sunshine\Sunshine\sunshine.exe 存在，脚本直接报"已就绪"；
  3. 本地没有 zip：才去 GitHub 下载（带镜像回退与 SHA-256 校验）。

  只认官方 "lite" 便携包，不用安装版：安装版会注册系统服务，
  与主桌面已有的串流端（Apollo / Sunshine）抢服务名和端口。
  装好后 cdesk 的 `install` 会为它单独放行防火墙。

.PARAMETER Zip
  指定本地 zip 的完整路径（不想放在 Sunshine\ 下时用）。

.PARAMETER Force
  即使已经装好也重新解压覆盖。

.NOTES
  用法：
    powershell -ExecutionPolicy Bypass -File .\scripts\install-sunshine.ps1
    powershell -ExecutionPolicy Bypass -File .\scripts\install-sunshine.ps1 -Zip D:\downloads\Sunshine-Windows-AMD64-lite.zip
#>
[CmdletBinding()]
param(
    [string]$Zip = '',
    [switch]$Force
)

$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'

$root = Split-Path $PSScriptRoot -Parent
$target = Join-Path $root 'Sunshine'
$exe = Join-Path $target 'Sunshine\sunshine.exe'
$flatExe = Join-Path $target 'sunshine.exe'

function Step([string]$text) { Write-Host "  $text" }
function Ok([string]$text) { Write-Host '  ' -NoNewline; Write-Host ([char]0x2713) -ForegroundColor Green -NoNewline; Write-Host " $text" }
function Bad([string]$text) { Write-Host '  ' -NoNewline; Write-Host 'x' -ForegroundColor Red -NoNewline; Write-Host " $text" }

# 把解压出来的目录整理成 cdesk 认识的布局
function Install-FromDirectory([string]$sourceDir) {
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    $found = Get-ChildItem -LiteralPath $sourceDir -Recurse -Filter 'sunshine.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $found) { return $false }
    $sourceRoot = $found.Directory.FullName
    $destination = Join-Path $target 'Sunshine'
    if (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination -Recurse -Force }
    Move-Item -LiteralPath $sourceRoot -Destination $destination
    return (Test-Path -LiteralPath (Join-Path $destination 'sunshine.exe'))
}

function Extract-Zip([string]$zipPath) {
    $work = Join-Path ([IO.Path]::GetTempPath()) ('cdesk-sunshine-' + [guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Path $work -Force | Out-Null
        Expand-Archive -LiteralPath $zipPath -DestinationPath $work -Force
        return (Install-FromDirectory $work)
    }
    finally {
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

Write-Host ''
Write-Host '  cdesk - 安装 Sunshine（便携版）' -ForegroundColor Cyan
Write-Host ''

# ---------------------------------------------------------------- 1. 已经装好？

if ((Test-Path -LiteralPath $exe) -and -not $Force) {
    Ok '已经装好了，无需再动'
    Write-Host "      $exe"
    Write-Host ''
    exit 0
}
if ((Test-Path -LiteralPath $flatExe) -and -not $Force) {
    Ok '已经装好了（平铺布局），无需再动'
    Write-Host "      $flatExe"
    Write-Host ''
    exit 0
}

# ---------------------------------------------------------------- 2. 本地 zip

$localZip = $Zip
if ([string]::IsNullOrEmpty($localZip) -and (Test-Path -LiteralPath $target)) {
    $candidate = Get-ChildItem -LiteralPath $target -Filter '*.zip' -File -ErrorAction SilentlyContinue |
                 Sort-Object Length -Descending | Select-Object -First 1
    if ($candidate) { $localZip = $candidate.FullName }
}

if (-not [string]::IsNullOrEmpty($localZip)) {
    if (-not (Test-Path -LiteralPath $localZip)) {
        Bad "找不到 zip：$localZip"
        exit 1
    }
    $size = [math]::Round((Get-Item -LiteralPath $localZip).Length / 1MB, 1)
    Step ("使用本地包：" + $localZip + "（" + $size + " MB）")
    $sha = (Get-FileHash -LiteralPath $localZip -Algorithm SHA256).Hash
    Step ("SHA-256：" + $sha)

    Step '解压…'
    if (Extract-Zip $localZip) {
        Ok "已安装到 $exe"
        Write-Host ''
        Write-Host '  下一步：cdesk up，然后 cdesk sun start' -ForegroundColor Green
        Write-Host ''
        exit 0
    }
    Bad '这个 zip 里没有 sunshine.exe（是不是下载到了安装版或错误的文件？）'
    exit 1
}

# ---------------------------------------------------------------- 3. 联网下载

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'ARM64' } else { 'AMD64' }
$name = "Sunshine-Windows-$arch-lite.zip"

Step '本地没有 zip，尝试联网下载…'
$release = $null
try {
    $release = Invoke-RestMethod 'https://api.github.com/repos/LizardByte/Sunshine/releases/latest' -Headers @{ 'User-Agent' = 'cdesk' } -TimeoutSec 20
} catch {
    Bad '查询 GitHub 版本信息失败（网络不通）。'
    Write-Host '     请手动下载后放进 Sunshine\ 再运行本脚本：' -ForegroundColor Yellow
    Write-Host "       https://github.com/SunshineStream/Sunshine/releases" -ForegroundColor Yellow
    Write-Host "       文件名选 $name" -ForegroundColor Yellow
    Write-Host ''
    exit 1
}

$asset = $release.assets | Where-Object name -eq $name | Select-Object -First 1
if (-not $asset) { Bad "最新版本 $($release.tag_name) 里没有 $name"; exit 1 }
Step ("最新版本：" + $release.tag_name + "（" + [math]::Round($asset.size/1MB,1) + " MB）")

$url = $asset.browser_download_url
$mirrors = @(
    $url,
    'https://gh-proxy.com/' + $url,
    'https://ghproxy.net/' + $url,
    'https://ghproxy.cc/' + $url
)

New-Item -ItemType Directory -Path $target -Force | Out-Null
$downloaded = $null
foreach ($try in $mirrors) {
    $tmp = Join-Path $target ($name + '.part')
    Step ("下载：" + ($try -replace '^https://','')) 
    try {
        Invoke-WebRequest -Uri $try -OutFile $tmp -UseBasicParsing -TimeoutSec 600
        if ((Test-Path -LiteralPath $tmp) -and (Get-Item -LiteralPath $tmp).Length -gt 1MB) {
            $downloaded = $tmp
            break
        }
    } catch {
        Step ('  这个源不行：' + ($_.Exception.Message -replace "`r|`n", ' '))
    }
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
}

if (-not $downloaded) {
    Bad '所有下载源都失败了。'
    Write-Host '     请手动下载后放进 Sunshine\ 再运行本脚本：' -ForegroundColor Yellow
    Write-Host "       $url" -ForegroundColor Yellow
    Write-Host ''
    exit 1
}

# 校验（GitHub 提供了摘要就一定比对）
if ($asset.digest -match '^sha256:([0-9a-fA-F]{64})$') {
    $expected = $Matches[1].ToUpperInvariant()
    $actual = (Get-FileHash -LiteralPath $downloaded -Algorithm SHA256).Hash
    if ($actual -ne $expected) {
        Bad "校验失败（期望 $expected，实际 $actual），已删除下载内容。"
        Remove-Item -LiteralPath $downloaded -Force -ErrorAction SilentlyContinue
        exit 1
    }
    Ok '下载并校验通过（SHA-256）'
}

# 解压并清理
$finalZip = Join-Path $target $name
Move-Item -LiteralPath $downloaded -Destination $finalZip -Force
Step '解压…'
if (Extract-Zip $finalZip) {
    Ok "已安装到 $exe"
    Write-Host ''
    Write-Host '  下一步：cdesk up，然后 cdesk sun start' -ForegroundColor Green
    Write-Host ''
    exit 0
}

Bad '下载到的包解压后没有 sunshine.exe'
exit 1