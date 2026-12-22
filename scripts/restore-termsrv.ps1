<#
.SYNOPSIS
  修复被替换成旧版本的 termsrv.dll（RDP Wrapper 残留的典型后果）。

.DESCRIPTION
  症状：
    · TermService 能启动，但 RDP 监听器永远建不起来（事件 17 / 0x80070005）
    · 删掉并重建 HKLM\...\WinStations\RDP-Tcp 也没用
    · C:\Windows\System32\termsrv.dll 的文件版本明显旧于当前系统补丁号

  原理：RDP 破解工具会备份并替换 termsrv.dll；清理时如果只把 ServiceDll 指回
  原生路径、却把旧备份的 DLL 拷回去，表面上"没被劫持"，实际跑的是旧组件，
  与当前 RDP 协议栈不匹配，监听器创建就会失败。

  处理：停掉终端服务 → 用 sfc 单独修复 termsrv.dll → 恢复服务 → 验证监听器。

.NOTES
  需要管理员（脚本会自行提权）。用法：
    powershell -ExecutionPolicy Bypass -File .\scripts\restore-termsrv.ps1
    powershell -ExecutionPolicy Bypass -File .\scripts\restore-termsrv.ps1 -CheckOnly
#>
[CmdletBinding()]
param([switch]$CheckOnly)

$ErrorActionPreference = 'Continue'

$root = Split-Path $PSScriptRoot -Parent
$data = Join-Path $root 'data'
$dll = Join-Path $env:SystemRoot 'System32\termsrv.dll'

function Is-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-ExpectedBuild {
    return (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue).UBR
}

function Get-FileBuild([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return 0 }
    $v = (Get-Item -LiteralPath $path).VersionInfo.FileVersion
    if (-not $v) { return 0 }
    $parts = ($v -split '[\. ]')[0..3]
    $last = 0
    if ($parts.Length -ge 4) { [void][int]::TryParse($parts[3], [ref]$last) }
    return $last
}

function Test-Listener {
    $listening = $false
    try { $listening = [bool](Get-NetTCPConnection -LocalPort 3389 -State Listen -ErrorAction SilentlyContinue) } catch { }
    $station = $false
    $qw = & qwinsta 2>$null
    if ($qw -match '(?im)^\s*rdp-tcp') { $station = $true }
    return ($listening -and $station)
}

$fileBuild = Get-FileBuild $dll
$expected = Get-ExpectedBuild
$version = if (Test-Path -LiteralPath $dll) { (Get-Item -LiteralPath $dll).VersionInfo.FileVersion } else { '（文件不存在）' }

Write-Host ''
Write-Host '  cdesk — termsrv.dll 版本检查' -ForegroundColor Cyan
Write-Host ''
Write-Host ("  文件版本      : {0}" -f $version)
Write-Host ("  系统补丁号    : 10.0.19045.{0}" -f $expected)
Write-Host ("  文件是否为旧版: {0}" -f $(if ($fileBuild -lt $expected) { '是（比系统旧）' } else { '否' })) -ForegroundColor $(if ($fileBuild -lt $expected) { 'Yellow' } else { 'Green' })
Write-Host ("  RDP 监听器    : {0}" -f $(if (Test-Listener) { '已就绪' } else { '不可用' }))
Write-Host ''

if ($fileBuild -ge $expected -and (Test-Listener)) {
    Write-Host '  termsrv.dll 与系统一致，监听器正常，无需修复。' -ForegroundColor Green
    Write-Host ''
    exit 0
}
if ($CheckOnly) {
    Write-Host '  当前只做检查（-CheckOnly）。去掉该参数即执行修复。' -ForegroundColor Yellow
    Write-Host ''
    exit 1
}

if (-not (Is-Admin)) {
    Write-Host '  需要管理员权限，正在请求提权…' -ForegroundColor Yellow
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    $process = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -WindowStyle Normal -ArgumentList $arguments
    exit $process.ExitCode
}

New-Item -ItemType Directory -Path $data -Force | Out-Null
$transcript = Join-Path $data ('sfc-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')

Write-Host '  [1/4] 备份当前 termsrv.dll…'
$backup = Join-Path $data ('termsrv.dll.before-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
Copy-Item -LiteralPath $dll -Destination $backup -Force
Write-Host "        已备份到 $backup" -ForegroundColor Green

Write-Host '  [2/4] 停掉终端服务（先禁用启动类型，否则它会被立刻拉起）…'
& sc.exe config termservice start= disabled | Out-Null
& sc.exe stop termservice 2>&1 | Out-Null
$stopped = $false
for ($i = 1; $i -le 60; $i++) {
    Start-Sleep -Seconds 1
    $q = & sc.exe queryex termservice 2>&1 | Out-String
    if ($q -match 'STATE\s*:\s*1\s+STOPPED') { $stopped = $true; break }
}
Write-Host ("        " + $(if ($stopped) { '已停止' } else { '仍在运行，继续尝试修复（可能需要重启才会替换成功）' })) -ForegroundColor $(if ($stopped) { 'Green' } else { 'Yellow' })

Write-Host '  [3/4] 用 sfc 修复 termsrv.dll（可能耗时 1~5 分钟）…'
$sfc = & sfc.exe "/scanfile=$dll" 2>&1
$sfcText = ($sfc | Out-String).Trim()
Add-Content -LiteralPath $transcript -Value $sfcText -Encoding UTF8
Write-Host '        sfc 输出：'
($sfcText -split "`n") | Where-Object { $_.Trim() } | ForEach-Object { Write-Host ('          ' + $_.Trim()) }

Write-Host '  [4/4] 恢复服务并验证…'
& sc.exe config termservice start= demand | Out-Null
& sc.exe start termservice 2>&1 | Out-Null
$ready = $false
for ($i = 1; $i -le 60; $i++) {
    Start-Sleep -Seconds 1
    if (Test-Listener) { $ready = $true; break }
}

$newBuild = Get-FileBuild $dll
$newVersion = (Get-Item -LiteralPath $dll).VersionInfo.FileVersion
Write-Host ''
Write-Host ("  文件版本现在是: {0}" -f $newVersion)
if ($ready) {
    Write-Host '  修复完成：RDP 监听器已就绪。' -ForegroundColor Green
    Write-Host ''
    Write-Host '  下一步：cdesk up' -ForegroundColor Green
    Write-Host ''
    exit 0
}

Write-Host '  termsrv.dll 已处理，但监听器仍未起来。' -ForegroundColor Yellow
Write-Host '  如果文件版本已经变成系统补丁号，请重启一次电脑再看（DLL 可能被占用，需要重启完成替换）。'
Write-Host '  若重启后仍不可用，请运行 sfc /scannow 做一次完整校验（5~15 分钟）。'
Write-Host ("  sfc 输出已存档：$transcript")
Write-Host ''
exit 1